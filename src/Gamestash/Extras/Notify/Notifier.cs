using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Texts;

namespace Gamestash.Extras.Notify;

/// <summary>
/// Sends notices to ntfy, Gotify, Discord and Telegram. Callers hand a notice over and return at once: it goes
/// through the <see cref="NoticeGate"/> (no spam), into a small queue, and a background loop delivers it
/// to every switched-on channel, retrying when a service is briefly unreachable. Nothing here throws back.
/// </summary>
public sealed class Notifier : BackgroundService, INotifier
{
    public const string ClientName = "extras.notify";
    internal const string GotifyClientName = "extras.notify.gotify";
    private const string CooldownKey = "extras.notify.cooldown";

    /// <summary>Waits between attempts; a 429 answer's Retry-After wins when it is longer.</summary>
    internal TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(90)];

    private readonly Settings _settings;
    private readonly IHttpClientFactory _http;
    private readonly TimeProvider _time;
    private readonly ILogger<Notifier> _log;
    private readonly Dictionary<string, Channel<Notice>> _queues;
    private readonly NoticeGate _gate;
    private readonly ConcurrentDictionary<string, ChannelStatus> _status = new();
    private volatile NotifySettings _current;
    private long _suppressed;
    private int _pending;
    private readonly ServerLanguage? _language;

    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(10);

    public sealed record ChannelStatus(long? LastSentAt, long? LastErrorAt, string? LastError, bool LastAttemptFailed);

    public Notifier(Settings settings, IHttpClientFactory http, TimeProvider time, ILogger<Notifier> log, ServerLanguage? language = null)
    {
        _settings = settings;
        _language = language;
        _http = http;
        _time = time;
        _log = log;
        // each channel has its own bounded queue so a rate-limited or slow channel never delays the others;
        // a full queue drops its oldest notice: that one is no longer pending either
        _queues = Channels.All.ToDictionary(
            ch => ch,
            _ => Channel.CreateBounded<Notice>(new BoundedChannelOptions(100)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            }, _ => Interlocked.Decrement(ref _pending)));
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
            var active = s.ActiveChannels().ToArray();
            if (!s.Wants(kind) || active.Length == 0) return;
            var verdict = _gate.Admit(kind, title, message, _time.GetUtcNow());
            if (verdict != NoticeGate.Verdict.Send)
            {
                Interlocked.Increment(ref _suppressed);
                _log.LogDebug("Notice {Kind} held back ({Verdict})", kind, verdict);
                return;
            }
            if (NoticeGate.Cooldown.ContainsKey(kind)) _settings.Set(CooldownKey, _gate.LastOfKind());
            var notice = new Notice(kind, title, message);
            foreach (var ch in active)
            {
                Interlocked.Increment(ref _pending);
                if (!_queues[ch].Writer.TryWrite(notice)) Interlocked.Decrement(ref _pending);
            }
        }
        catch (Exception e)
        {
            // a notice must never break what the caller was doing
            _log.LogWarning(e, "Notice {Kind} not queued", kind);
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_queues.Select(kv => RunChannelAsync(kv.Key, kv.Value.Reader, stoppingToken)));

    private async Task RunChannelAsync(string channel, ChannelReader<Notice> reader, CancellationToken stoppingToken)
    {
        await foreach (var notice in reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var s = _current;
                if (s.ActiveChannels().Contains(channel))
                    await DeliverAsync(channel, s, notice, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Notice {Kind} to {Channel} not delivered", notice.Kind, channel);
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
            if (r.RetryAfter is { } ra && ra > wait) wait = ra < MaxRetryAfter ? ra : MaxRetryAfter;
            await Task.Delay(wait, _time, ct);
            // Don't retry with a disabled channel or a superseded Gotify token.
            var current = _current;
            if (!current.Wants(n.Kind) || !current.ActiveChannels().Contains(channel)
                || (channel == Channels.Gotify && current.Gotify != s.Gotify)) return;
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
            var client = _http.CreateClient(channel == Channels.Gotify ? GotifyClientName : ClientName);
            using var res = await client.SendAsync(req, cts.Token);
            if (res.IsSuccessStatusCode)
            {
                result = channel == Channels.Gotify && !NoticeMessages.GotifyAccepted(await res.Content.ReadAsStringAsync(cts.Token))
                    ? new SendResult(false, (int)res.StatusCode, "extras_gotify_response", false, null)
                    : new SendResult(true, (int)res.StatusCode, null, false, null);
            }
            else
            {
                var body = await res.Content.ReadAsStringAsync(cts.Token);
                var reason = NoticeMessages.Reason(body, channel == Channels.Gotify ? s.Gotify.Token : null);
                var code = (int)res.StatusCode;
                var retry = res.StatusCode == HttpStatusCode.TooManyRequests || code >= 500;
                var after = ParseRetryAfter(res, body);
                result = new SendResult(false, code, $"HTTP {code}{(reason is null ? "" : ": " + reason)}", retry, after);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            // the message never contains the URL, so tokens in Telegram and Discord URLs stay out of the log
            result = new SendResult(false, 0, e is TaskCanceledException or OperationCanceledException ? "timeout" : e.Message, true, null);
        }
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        // Two attempts can finish in the same second. Keep their order explicit for the UI.
        ChannelStatus Updated(ChannelStatus? old) => result.Ok
            ? new(now, old?.LastErrorAt, old?.LastError, false)
            : new(old?.LastSentAt, now, result.Detail, true);
        _status.AddOrUpdate(channel, _ => Updated(null), (_, old) => Updated(old));
        return result;
    }

    private TimeSpan? ParseRetryAfter(HttpResponseMessage res, string body)
    {
        TimeSpan? after = res.Headers.RetryAfter is { } rh
            ? rh.Delta ?? (rh.Date is { } d && d > _time.GetUtcNow() ? d - _time.GetUtcNow() : null)
            : null;

        if (after is null && res.StatusCode == HttpStatusCode.TooManyRequests)
            after = ParseRetryAfterBody(body) ?? ParseRetryAfterHeaderSeconds(res);

        if (after is not { } v || v <= TimeSpan.Zero) return null;
        return v < MaxRetryAfter ? v : MaxRetryAfter;
    }

    internal static TimeSpan? ParseRetryAfterBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("parameters", out var p)
                && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("retry_after", out var tg))
            {
                return SecondsToTimeSpan(tg);
            }
            if (doc.RootElement.TryGetProperty("retry_after", out var dc))
            {
                return SecondsToTimeSpan(dc);
            }
        }
        catch (JsonException)
        {
            // not JSON: ignore
        }
        return null;
    }

    private static TimeSpan? ParseRetryAfterHeaderSeconds(HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("Retry-After", out var vals)) return null;
        foreach (var raw in vals)
        {
            if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
                && double.IsFinite(sec) && sec > 0)
            {
                return sec >= MaxRetryAfter.TotalSeconds ? MaxRetryAfter : TimeSpan.FromSeconds(sec);
            }
        }
        return null;
    }

    private static TimeSpan? SecondsToTimeSpan(JsonElement val)
    {
        if (val.ValueKind != JsonValueKind.Number || !val.TryGetDouble(out var sec) || !double.IsFinite(sec) || sec <= 0)
            return null;
        return sec >= MaxRetryAfter.TotalSeconds ? MaxRetryAfter : TimeSpan.FromSeconds(sec);
    }
}
