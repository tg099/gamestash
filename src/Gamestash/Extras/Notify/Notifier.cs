using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Texts;

namespace Gamestash.Extras.Notify;

/// <summary>
/// Sends notices to ntfy, Discord and Telegram. Callers hand a notice over and return at once: it goes
/// through the <see cref="NoticeGate"/> (no spam), into a small queue, and a background loop delivers it
/// to every switched-on channel, retrying when a service is briefly unreachable. Nothing here throws back.
/// </summary>
public sealed class Notifier : BackgroundService, INotifier
{
    public const string ClientName = "extras.notify";
    private const string CooldownKey = "extras.notify.cooldown";

    /// <summary>Waits between attempts; a 429 answer's Retry-After wins when it is longer.</summary>
    internal TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90)];

    private readonly Settings _settings;
    private readonly IHttpClientFactory _http;
    private readonly TimeProvider _time;
    private readonly ILogger<Notifier> _log;
    private readonly Channel<Notice> _queue;
    private readonly NoticeGate _gate;
    private readonly ConcurrentDictionary<string, ChannelStatus> _status = new();
    private volatile NotifySettings _current;
    private long _suppressed;
    private int _pending;
    private readonly ServerLanguage? _language;

    public sealed record ChannelStatus(long? LastSentAt, long? LastErrorAt, string? LastError);

    public Notifier(Settings settings, IHttpClientFactory http, TimeProvider time, ILogger<Notifier> log, ServerLanguage? language = null)
    {
        _settings = settings;
        _language = language;
        _http = http;
        _time = time;
        _log = log;
        // a full queue drops its oldest notice: that one is no longer pending either
        _queue = Channel.CreateBounded<Notice>(new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        }, _ => Interlocked.Decrement(ref _pending));
        _current = settings.Get<NotifySettings>(NotifySettings.Key) ?? NotifySettings.Default;
        _gate = new NoticeGate(settings.Get<Dictionary<NoticeKind, DateTimeOffset>>(CooldownKey), time.GetUtcNow());
    }

    public NotifySettings Current => _current;

    public IReadOnlyDictionary<string, ChannelStatus> Status => _status;

    /// <summary>Notices the gate held back since the start (duplicates, cooldown, rate limit).</summary>
    public long Suppressed => Interlocked.Read(ref _suppressed);

    /// <summary>Notices accepted but not yet delivered (for tests and shutdown).</summary>
    internal int Pending => Volatile.Read(ref _pending);

    public void Save(NotifySettings s)
    {
        _settings.Set(NotifySettings.Key, s);
        _current = s;
    }

    /// <summary>The texts in the instance's language (German without one, as in tests).</summary>
    public ServerTexts Texts => _language?.Texts ?? ServerTexts.German;

    public void Notify(NoticeKind kind, Func<ServerTexts, ServerText> text)
    {
        ServerText t;
        try
        {
            t = text(Texts);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Notice {Kind} not worded", kind);
            return;
        }
        Notify(kind, t.Title, t.Message);
    }

    public void Notify(NoticeKind kind, string title, string message)
    {
        try
        {
            var s = _current;
            if (!s.Wants(kind) || !s.ActiveChannels().Any()) return;
            var verdict = _gate.Admit(kind, title, message, _time.GetUtcNow());
            if (verdict != NoticeGate.Verdict.Send)
            {
                Interlocked.Increment(ref _suppressed);
                _log.LogDebug("Notice {Kind} held back ({Verdict})", kind, verdict);
                return;
            }
            if (NoticeGate.Cooldown.ContainsKey(kind)) _settings.Set(CooldownKey, _gate.LastOfKind());
            Interlocked.Increment(ref _pending);
            if (!_queue.Writer.TryWrite(new Notice(kind, title, message))) Interlocked.Decrement(ref _pending);
        }
        catch (Exception e)
        {
            // a notice must never break what the caller was doing
            _log.LogWarning(e, "Notice {Kind} not queued", kind);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var notice in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var s = _current;
                // each channel on its own: a slow or retrying one doesn't hold up the others
                await Task.WhenAll(s.ActiveChannels().Select(ch => DeliverAsync(ch, s, notice, stoppingToken)));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Notice {Kind} not delivered", notice.Kind);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    private async Task DeliverAsync(string channel, NotifySettings s, Notice n, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var r = await SendAsync(channel, s, n, ct);
            if (r.Ok) return;
            if (!r.Retry || attempt >= RetryDelays.Length)
            {
                _log.LogInformation("Notice to {Channel} failed: {Detail}", channel, r.Detail);
                return;
            }
            var wait = RetryDelays[attempt];
            if (r.RetryAfter is { } ra && ra > wait) wait = ra < TimeSpan.FromMinutes(10) ? ra : TimeSpan.FromMinutes(10);
            await Task.Delay(wait, _time, ct);
        }
    }

    public sealed record SendResult(bool Ok, int Status, string? Detail, bool Retry, TimeSpan? RetryAfter);

    /// <summary>One attempt on one channel; also what "Test senden" uses.</summary>
    public async Task<SendResult> SendAsync(string channel, NotifySettings s, Notice n, CancellationToken ct)
    {
        SendResult result;
        try
        {
            using var req = NoticeMessages.Build(channel, s, n);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var res = await _http.CreateClient(ClientName).SendAsync(req, cts.Token);
            if (res.IsSuccessStatusCode)
            {
                result = new SendResult(true, (int)res.StatusCode, null, false, null);
            }
            else
            {
                var body = await res.Content.ReadAsStringAsync(cts.Token);
                var code = (int)res.StatusCode;
                var retry = res.StatusCode == HttpStatusCode.TooManyRequests || code >= 500;
                var after = res.Headers.RetryAfter is { } rh
                    ? rh.Delta ?? (rh.Date is { } d && d > _time.GetUtcNow() ? d - _time.GetUtcNow() : null)
                    : null;
                result = new SendResult(false, code, $"HTTP {code}{(NoticeMessages.Reason(body) is { } why ? ": " + why : "")}", retry, after);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            // the message never contains the URL, so tokens in Telegram and Discord URLs stay out of the log
            result = new SendResult(false, 0, e is TaskCanceledException or OperationCanceledException ? "timeout" : e.Message, true, null);
        }
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        _status.AddOrUpdate(channel,
            _ => result.Ok ? new ChannelStatus(now, null, null) : new ChannelStatus(null, now, result.Detail),
            (_, old) => result.Ok ? old with { LastSentAt = now } : old with { LastErrorAt = now, LastError = result.Detail });
        return result;
    }
}
