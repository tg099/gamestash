using Gamestash.Prefill;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Prefill;

/// <summary>Platforms whose CDN wants signed addresses (Ubisoft): signed in batches right before the download, again when one expired.</summary>
public sealed class SignedDownloadTests : IAsyncLifetime
{
    private const string Host = "dl.example-cdn.test";
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;
    private readonly Signer _signer = new();

    private sealed class Signer : IUrlSigner
    {
        public string Service => "other";
        public List<IReadOnlyList<string>> Calls { get; } = [];
        /// <summary>Refuses the first call like a platform with no account signed in.</summary>
        public bool RefuseFirst { get; set; }

        public Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            lock (Calls)
            {
                if (RefuseFirst)
                {
                    RefuseFirst = false;
                    throw Gamestash.Web.ApiException.Conflict("ubisoft_signin");
                }
                Calls.Add(uris);
            }
            // the first signatures are already expired
            var sig = Calls.Count == 1 ? "old" : "good";
            return Task.FromResult<IReadOnlyDictionary<string, string>>(uris.ToDictionary(u => u, u => $"{u}?sig={sig}"));
        }
    }

    public async Task InitializeAsync()
    {
        Gamestash.Proxy.SliceFetcher.Stall = TimeSpan.FromSeconds(5);
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port, extra: s => s.AddSingleton<IUrlSigner>(_signer));
        _app.Unleash();
        await _app.CacheUnknown(Host);
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    [Fact]
    public async Task Signed_addresses_are_asked_for_in_batches_and_again_when_refused()
    {
        var files = Enumerable.Range(1, 5).Select(i => new PrefillItem(Host, $"/signed/{1000 + i}", 1000 + i)).ToList();
        var id = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "game", "Signed game", PrefillReason.Install, 0, null, [], files), CancellationToken.None);
        var job = await _app.WaitFor(id, j => !JobStates.Open(j.State), 60);

        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(5, job.ItemsDone);
        // one batch covered all five; a refused one was signed again
        Assert.Contains(_signer.Calls, c => c.Count == 5);
        Assert.True(_signer.Calls.Count >= 2);
        Assert.Contains("old", _cdn.Signatures);
        // the cache key has no query: a PC asking with its own signature gets the cached file
        var pc = await _app.Get(Host, "/signed/1001");
        Assert.Equal(FakeCdn.Content(0, 1001), pc.Body);
    }

    [Fact]
    public async Task A_signer_that_fails_doesnt_stop_the_engine()
    {
        _signer.RefuseFirst = true;
        var id = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("other", Host, "game", "Signed game", PrefillReason.Install, 0, null, [], [new PrefillItem(Host, "/signed/2000", 2000)]), CancellationToken.None);
        // retried after the usual pause, by a worker that is still there
        var job = await _app.WaitFor(id, j => !JobStates.Open(j.State), 90);
        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(1, job.ItemsDone);
    }
}
