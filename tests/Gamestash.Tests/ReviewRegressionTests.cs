using System.Buffers.Binary;
using System.Net;
using System.Text;
using Gamestash.Auth;
using Gamestash.Blizzard;
using Gamestash.Data;
using Gamestash.Epic;
using Gamestash.Extras.Dns;
using Gamestash.Extras.HomeAssistant;
using Gamestash.Extras.Notify;
using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Riot;
using Gamestash.Steam;
using Gamestash.Tests.Extras;
using Gamestash.Ubisoft;
using Gamestash.Updates;
using Gamestash.Users;
using Gamestash.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests;

public sealed class ReviewRegressionTests : IDisposable
{
    private readonly TempData _data = new();

    public void Dispose() => _data.Dispose();

    [Theory]
    [InlineData("-1.0.0")]
    [InlineData("1.-2.0")]
    [InlineData("1.0.-3")]
    [InlineData("+1.0.0")]
    [InlineData("1.0.0-rc.-1")]
    public void SemVer_rejects_signed_numbers(string text)
    {
        if (text.Contains("-rc.-1"))
        {
            // pre-release label "-1" is treated as text, not negative numeric, so it must not crash
            Assert.True(SemVer.TryParse(text, out _));
        }
        else
        {
            Assert.False(SemVer.TryParse(text, out _));
        }
    }

    [Fact]
    public void Sessions_reports_sliding_extension_only_past_half_life()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var users = new UserStore(_data.Db, clock);
        var sessions = new Sessions(_data.Db, clock);
        var u = users.Create("alice", "Alice", Passwords.Hash("geheim123"), isAdmin: true, mustChangePassword: false);

        var token = sessions.Create(u.Id);
        Assert.NotNull(sessions.Resolve(token, out var ext1));
        Assert.False(ext1);

        clock.Now = clock.Now.AddDays(16);
        Assert.NotNull(sessions.Resolve(token, out var ext2));
        Assert.True(ext2);
    }

    [Fact]
    public void SniProxy_reads_ClientHello_split_across_multiple_TLS_records()
    {
        // Build a minimal valid ClientHello with SNI "cdn.example.test"
        var hostBytes = Encoding.ASCII.GetBytes("cdn.example.test");
        var sniList = new MemoryStream();
        sniList.WriteByte(0); // host_name
        WriteU16(sniList, (ushort)hostBytes.Length);
        sniList.Write(hostBytes);

        var sniExt = new MemoryStream();
        WriteU16(sniExt, 0); // server_name extension
        WriteU16(sniExt, (ushort)(2 + sniList.Length));
        WriteU16(sniExt, (ushort)sniList.Length);
        sniList.WriteTo(sniExt);

        var body = new MemoryStream();
        WriteU16(body, 0x0303); // TLS 1.2
        body.Write(new byte[32]); // random
        body.WriteByte(0); // session id len
        WriteU16(body, 2); // cipher suites len
        WriteU16(body, 0x1301);
        body.WriteByte(1); // compression methods len
        body.WriteByte(0);
        WriteU16(body, (ushort)sniExt.Length);
        sniExt.WriteTo(body);

        var hs = new byte[4 + body.Length];
        hs[0] = 0x01; // ClientHello
        hs[1] = (byte)(body.Length >> 16);
        hs[2] = (byte)(body.Length >> 8);
        hs[3] = (byte)body.Length;
        body.ToArray().CopyTo(hs, 4);

        // Split handshake across two TLS records (first 20 bytes, then the rest)
        var split = 20;
        var wire = new MemoryStream();
        wire.Write([0x16, 0x03, 0x01]);
        WriteU16(wire, (ushort)split);
        wire.Write(hs, 0, split);

        // Only the first record: NeedMore
        Assert.Equal(SniProxy.HelloParse.NeedMore, SniProxy.TryReadServerName(wire.ToArray(), out var partial));
        Assert.Null(partial);

        // Append second record: Found
        wire.Write([0x16, 0x03, 0x01]);
        WriteU16(wire, (ushort)(hs.Length - split));
        wire.Write(hs, split, hs.Length - split);
        Assert.Equal(SniProxy.HelloParse.Found, SniProxy.TryReadServerName(wire.ToArray(), out var found));
        Assert.Equal("cdn.example.test", found);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0)]
    [InlineData(-5)]
    public void PrefillSettings_rejects_invalid_daily_limit(double dailyGb)
    {
        var s = PrefillSettings.Default with { DailyGb = dailyGb };
        var ex = Assert.Throws<ApiException>(() => s.Validated());
        Assert.Equal("prefill_daily_invalid", ex.Code);
    }

    [Fact]
    public void PrefillStore_Top_demotes_running_job_and_rejects_closed_jobs()
    {
        var store = new PrefillStore(_data.Db, TimeProvider.System, new Changes());
        var a = store.Insert(new PrefillJob("steam", "h", "1", "A", PrefillReason.Install, 10, null, [], [new PrefillItem("h", "/a", 100)]));
        var b = store.Insert(new PrefillJob("steam", "h", "2", "B", PrefillReason.Install, 0, null, [], [new PrefillItem("h", "/b", 100)]));
        store.Started(a);
        Assert.Equal(JobStates.Running, store.Get(a)!.State);

        Assert.True(store.Top(b));
        Assert.Equal(JobStates.Waiting, store.Get(a)!.State);
        Assert.Equal([b, a], store.Open().Select(j => j.Id));

        store.Cancel(a);
        Assert.False(store.Top(a));
    }

    [Fact]
    public void ManifestStore_rejects_overflowing_count()
    {
        var data = new byte[21];
        "GSMC1"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(17), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => ManifestStore.Read(data));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData((long)uint.MaxValue + 1)]
    public void Steam_AppId_rejects_out_of_range_ids(long raw)
    {
        var ex = Assert.Throws<ApiException>(() => SteamEndpoints.AppId(raw));
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public void Binary_manifest_parsers_throw_InvalidDataException_on_corrupted_input()
    {
        // Epic binary header pointing outside the array
        var epic = new byte[44];
        BinaryPrimitives.WriteUInt32LittleEndian(epic, 0x44BEC00Cu);
        BinaryPrimitives.WriteUInt32LittleEndian(epic.AsSpan(4), 9999u);
        Assert.Throws<InvalidDataException>(() => EpicManifest.Parse(epic));

        // Blizzard BLTE header size larger than buffer
        var blte = new byte[16];
        "BLTE"u8.CopyTo(blte);
        BinaryPrimitives.WriteUInt32BigEndian(blte.AsSpan(4), 9999u);
        Assert.Throws<InvalidDataException>(() => Blte.Decode(blte));

        // Blizzard DownloadManifest truncated entries
        var dl = new byte[12];
        dl[0] = (byte)'D';
        dl[1] = (byte)'L';
        dl[2] = 1;
        dl[3] = 16;
        BinaryPrimitives.WriteUInt32BigEndian(dl.AsSpan(5), 500u);
        Assert.Throws<InvalidDataException>(() => DownloadManifest.Parse(dl));

        // Riot RMAN with corrupted zstd payload
        var rman = new byte[36];
        "RMAN"u8.CopyTo(rman);
        rman[4] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(rman.AsSpan(8), 28u);
        BinaryPrimitives.WriteUInt32LittleEndian(rman.AsSpan(12), 8u);
        BinaryPrimitives.WriteUInt32LittleEndian(rman.AsSpan(24), 64u);
        Assert.Throws<InvalidDataException>(() => RmanManifest.Parse(rman));

        // Ubisoft empty slice hash
        var ubi = new UbisoftManifest { Version = 3, GameVersion = "1", Languages = [], Chunks = [] };
        Assert.Throws<InvalidDataException>(() => ubi.SlicePath([]));
    }

    [Fact]
    public async Task DnsResponder_drops_response_packets_and_catches_mapped_ipv4_forwarder_loop()
    {
        var responder = new DnsResponder(new NullForwarder());
        var names = new DnsNames(new Dictionary<string, string[]> { ["steam"] = ["lancache.steamcontent.com"] });
        var setup = new DnsResponder.Setup(names, IPAddress.Parse("192.168.1.20"), Healthy: true,
            [new IPEndPoint(IPAddress.Parse("::ffff:192.168.1.1"), 53)]);

        // Packet with QR=1 (already a response): must be dropped silently (answer == null)
        var respPacket = new byte[12];
        respPacket[2] = 0x80;
        var (ans, outcome, _) = await responder.HandleAsync(respPacket, IPAddress.Parse("192.168.1.50"), tcp: false, setup, default);
        Assert.Null(ans);
        Assert.Equal(DnsResponder.Outcome.Invalid, outcome);

        // Normal query for non-cached domain coming from the forwarder's IPv4 address: refused as loop
        var query = BuildQuery("example.com");
        var (loopAns, loopOutcome, _) = await responder.HandleAsync(query, IPAddress.Parse("192.168.1.1"), tcp: false, setup, default);
        Assert.NotNull(loopAns);
        Assert.Equal(DnsResponder.Outcome.Refused, loopOutcome);
    }

    [Fact]
    public void HaEndpoints_accepts_ipv6_hosts_and_rejects_malformed_brackets()
    {
        var baseSettings = new HaSettings();
        var s1 = HaEndpoints.Apply(baseSettings, new HaEndpoints.In(true, "::1", 1883, false, null, null, null));
        Assert.Equal("::1", s1.Host);

        var s2 = HaEndpoints.Apply(baseSettings, new HaEndpoints.In(true, "[fd00::10]", 1883, false, null, null, null));
        Assert.Equal("[fd00::10]", s2.Host);

        Assert.Throws<ApiException>(() => HaEndpoints.Apply(baseSettings, new HaEndpoints.In(true, "[not-an-ip]", 1883, false, null, null, null)));
    }

    [Fact]
    public async Task HaBridge_ignores_empty_or_malformed_game_mode_commands()
    {
        var signals = new RecordingSignals();
        using var bridge = new HaBridge(_data.Settings, new FakeReadings(), signals, () => new FakeMqtt(), _data.Config, TimeProvider.System, NullLogger<HaBridge>.Instance);
        var s = new HaSettings(true, "mqtt.local", 1883, false, null, null, "homeassistant");

        await bridge.OnMessageAsync(s, HaDiscovery.GameModeCommand, "");
        await bridge.OnMessageAsync(s, HaDiscovery.GameModeCommand, "invalid");
        Assert.Empty(signals.Reports);

        await bridge.OnMessageAsync(s, HaDiscovery.GameModeCommand, "OFF");
        Assert.Equal(("mqtt", false, "Home Assistant"), Assert.Single(signals.Reports));
    }

    [Fact]
    public void NoticeGate_handles_backward_clock_step_without_starving_tokens()
    {
        var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var gate = new NoticeGate(now: t0);
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.Problem, "A", "1", t0));
        // Clock jumps back 2 hours (NTP correction): tokens must not become negative
        var earlier = t0.AddHours(-2);
        Assert.Equal(NoticeGate.Verdict.Send, gate.Admit(NoticeKind.Problem, "B", "2", earlier));
    }

    private static void WriteU16(Stream s, ushort v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static byte[] BuildQuery(string host)
    {
        var ms = new MemoryStream();
        ms.Write([0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        foreach (var label in host.Split('.'))
        {
            ms.WriteByte((byte)label.Length);
            ms.Write(Encoding.ASCII.GetBytes(label));
        }
        ms.Write([0x00, 0x00, 0x01, 0x00, 0x01]);
        return ms.ToArray();
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NullForwarder : IDnsForwarder
    {
        public Task<byte[]?> ForwardAsync(ReadOnlyMemory<byte> query, bool tcp, IReadOnlyList<IPEndPoint> servers, CancellationToken ct) =>
            Task.FromResult<byte[]?>(null);
    }
}
