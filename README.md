# Gamestash

A game download cache for your home network. Gamestash sits behind a LanCache DNS (for example the
LanCache app for Technitium DNS) and keeps every game that is downloaded in your home. The next PC gets it
at LAN speed instead of over a slow internet line.

> **Status:** early development. Working: the cache for every platform on the LanCache list, HTTPS
> passthrough, live view, statistics, sign-in and users, a fail-safe through Technitium, taking over a
> LanCache cache without copying, Steam, Epic and Battle.net libraries with preloading and updates, storage
> management, notifications and Home Assistant.

[Deutsch](README.de.md)

## Planned

1. **Foundation**: Docker image, users and sign-in, web UI ✅
2. **Cache proxy** for every platform LanCache supports, HTTPS passed through, live dashboard, fail-safe via Technitium Failover ✅
3. **Zero-copy import** of an existing LanCache cache ✅
4. **Steam store**: languages, update detection, time windows, latency-based throttling, preloading ✅; taking a game, or a whole Steam library, over from a PC where it is installed (new, try it with a small game first) ✅
5. **Management**: delete per game, old versions tidied away on their own (daily and after every update; whatever a PC loaded in the last three days stays), storage limits, per-user quotas ✅
6. **Epic and Battle.net** ✅ (Epic: linked accounts, optional parts; Battle.net: games picked by hand, languages, only the archive ranges a client reads), then more
7. Notifications, Home Assistant via MQTT, DNS check via the Technitium API, year in review ✅

## Running

Gamestash needs its own IP address on your LAN (like LanCache), because it answers on ports 80 and 443.
On Unraid, use the template in [`unraid/gamestash.xml`](unraid/gamestash.xml): network `br0`, a fixed IP,
the cache folder directly on the NVMe pool (`/mnt/cache/gamestash`, not `/mnt/user/…`).

```sh
docker run -d --name gamestash --network br0 --ip 192.168.1.20 \
  -v /mnt/cache/gamestash:/cache -v /mnt/user/appdata/gamestash:/data \
  -e GAMESTASH_UPSTREAM_DNS=1.1.1.1,9.9.9.9 ghcr.io/tg099/gamestash:latest
```

Then point your LanCache DNS at that IP (in Technitium: the LanCache app, with the fail-safe described in
[docs/unraid.md](docs/unraid.md)) and open `http://<ip>:8080` to
create the first admin account.

| Variable | Default | Meaning |
|---|---|---|
| `GAMESTASH_CACHE_DIR` | `/cache` | Where the games are stored |
| `GAMESTASH_CACHE_MAX_GB` | whole disk − 5 % | Size limit; the least recently used downloads make room |
| `GAMESTASH_UPSTREAM_DNS` | `1.1.1.1,9.9.9.9` | DNS for the real servers; never the LanCache DNS |
| `GAMESTASH_DATA_DIR` | `/data` | Database and settings |
| `GAMESTASH_WEB_PORT` | `8080` | Port of the web UI |
| `GAMESTASH_CACHE_PORT` | `80` | Port of the cache |
| `GAMESTASH_HTTPS_PORT` | `443` | HTTPS passthrough (`0` switches it off) |
| `GAMESTASH_UPDATE_CHECK` | `true` | Ask GitHub twice a day whether a new version is out |

## Development

Needs the .NET 10 SDK and Node.js 22 or newer.

```sh
cd web && npm install && npm run build && cd ..
GAMESTASH_WEB_DIR=web/build GAMESTASH_CACHE_DIR=data/cache GAMESTASH_CACHE_PORT=8081 GAMESTASH_HTTPS_PORT=8443 \
  dotnet run --project src/Gamestash                             # UI :8080, cache :8081
dotnet test                                                      # server tests
cd web && npm run dev                                            # UI with hot reload on :5173, API proxied to :8080
```

## License

[PolyForm Strict License 1.0.0](LICENSE) with additional permissions. In short:

- You may use Gamestash for free for yourself and host it for friends and family, free of charge.
- No commercial use, no selling it or access to it, no redistribution and no changed versions or forks of your own.
- Changes are only allowed to propose them here as a pull request.
