namespace Gamestash.Steam;

/// <summary>
/// Licenses → packages → apps via PICS, for every connected account; also when Steam reports a license
/// change (a purchase). Product info is fetched only for what is unknown or changed: the line is slow.
/// </summary>
public sealed class LibrarySync(SteamStore store, SteamLibrary library, TimeProvider time, ILogger<LibrarySync> log)
{
    private const int Batch = 100;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Apps that came with licenses new since the last sync (not on the very first sync).</summary>
    public event Action<SteamAccount, IReadOnlyList<uint>>? Purchased;

    public async Task OnSessionAsync(SteamAccount account, ISteamSession session)
    {
        var closedCts = new CancellationTokenSource();
        var ct = closedCts.Token;

        var initialDone = 0;
        var tcs = new TaskCompletionSource<IReadOnlyList<LicenseInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLicenses(IReadOnlyList<LicenseInfo> l)
        {
            if (Volatile.Read(ref initialDone) == 0 && tcs.TrySetResult(l)) return;
            _ = Later(account, session, l, ct);
        }
        session.LicensesChanged += OnLicenses;
        _ = session.Closed.ContinueWith(_ =>
        {
            session.LicensesChanged -= OnLicenses;
            closedCts.Cancel();
        }, TaskScheduler.Default);

        try
        {
            var licenses = session.Licenses;
            if (licenses is null)
            {
                await Task.WhenAny(tcs.Task, session.Closed, Task.Delay(TimeSpan.FromSeconds(60), time));
                licenses = session.Licenses ?? (tcs.Task.IsCompletedSuccessfully ? tcs.Task.Result : null);
            }
            Volatile.Write(ref initialDone, 1);
            if (licenses is null) return;
            await SyncAsync(account, session, licenses, ct);
            await PlayedAsync(account, session, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task Later(SteamAccount account, ISteamSession session, IReadOnlyList<LicenseInfo> licenses, CancellationToken ct)
    {
        try
        {
            await SyncAsync(store.Account(account.Id) ?? account, session, licenses, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Steam library sync failed");
        }
    }

    public async Task SyncAsync(SteamAccount account, ISteamSession session, IReadOnlyList<LicenseInfo> licenses, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var firstSync = account.SyncedAt is null;
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            // once a day everything is checked again, else only what is new
            var full = firstSync || now - account.SyncedAt!.Value > 86400;
            var newPackages = store.ReplaceLicenses(account.Id, licenses);

            var knownPackages = store.PackageChangeNumbers();
            var fetchPackages = licenses.Where(l => full || !knownPackages.ContainsKey(l.PackageId)).ToList();
            var packages = new List<PackageInfo>();
            foreach (var chunk in fetchPackages.Chunk(Batch * 2))
                foreach (var p in await session.PackageInfoAsync(chunk, ct))
                    packages.Add(Pics.ParsePackage(p.Id, p.ChangeNumber, p.Data));
            store.SavePackages(packages);

            var pkgApps = store.Packages().ToDictionary(p => p.PackageId, p => p.AppIds);
            var appIds = licenses.SelectMany(l => pkgApps.GetValueOrDefault(l.PackageId) ?? []).ToHashSet();
            await RefreshAppsAsync(session, appIds, onlyChanged: !full, ct);

            store.SetPersona(account.Id, session.PersonaName);
            store.SetSynced(account.Id);
            library.Rebuild();
            log.LogInformation("Steam library of {Account}: {Licenses} licenses, {Apps} apps", account.AccountName, licenses.Count, appIds.Count);

            if (!firstSync && newPackages.Count > 0)
            {
                var bought = newPackages.SelectMany(p => pkgApps.GetValueOrDefault(p) ?? []).Distinct().ToList();
                if (bought.Count > 0) Purchased?.Invoke(account, bought);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Fetches product info for these apps (all, or only unknown ones) plus what they refer to:
    /// redistributables of shared installs and the games of DLC.
    /// </summary>
    public async Task<IReadOnlyList<AppInfo>> RefreshAppsAsync(ISteamSession session, IEnumerable<uint> appIds, bool onlyChanged, CancellationToken ct)
    {
        var known = store.AppChangeNumbers();
        var want = appIds.Where(a => !onlyChanged || !known.ContainsKey(a)).Distinct().ToList();
        var got = new List<AppInfo>();
        for (var round = 0; round < 2 && want.Count > 0; round++)
        {
            foreach (var chunk in want.Chunk(Batch))
                foreach (var e in await session.AppInfoAsync(chunk, ct))
                    got.Add(Pics.ParseApp(e.Id, e.ChangeNumber, e.Data));
            store.SaveApps(got.Where(a => want.Contains(a.AppId)));
            known = store.AppChangeNumbers();
            want = got.SelectMany(a => a.Depots.Select(d => d.FromApp).OfType<uint>().Append(a.ParentId ?? 0))
                .Where(id => id != 0 && !known.ContainsKey(id)).Distinct().ToList();
        }
        return got;
    }

    public async Task PlayedAsync(SteamAccount account, ISteamSession session, CancellationToken ct)
    {
        try
        {
            store.ReplacePlayed(account.Id, await session.PlayedAsync(ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogInformation("Play times of {Account} not available: {Message}", account.AccountName, e.Message);
        }
    }
}
