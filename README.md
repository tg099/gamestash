# Gamestash

A game download cache for your home network. Gamestash sits behind a LanCache DNS (for example the
LanCache app for Technitium DNS) and keeps every game that is downloaded in your home. The next PC gets it
at LAN speed instead of over a slow internet line.

> **Status:** early development. This version contains the foundation: sign-in, users, the web UI in
> German and English (light and dark) and the update notice. The cache itself comes next.

[Deutsch](README.de.md)

## Planned

1. **Foundation**: Docker image, users and sign-in, web UI ✅
2. **Cache proxy** for every platform LanCache supports, HTTPS passed through, live dashboard, fail-safe DNS switch
3. **Zero-copy import** of an existing LanCache cache
4. **Steam store**: languages, update detection, time windows, latency-based throttling, preloading, the "suitcase" mode
5. **Management**: delete per game, version clean-up, storage limits, per-user quotas
6. **Epic and Battle.net**, then more
7. Notifications, Home Assistant via MQTT, DNS check via the Technitium API, year in review

## Running

```sh
docker run -d --name gamestash -p 8080:8080 -v /mnt/user/appdata/gamestash:/data ghcr.io/tg099/gamestash:latest
```

Open `http://<server>:8080` and create the first admin account. On Unraid, use the template in
[`unraid/gamestash.xml`](unraid/gamestash.xml).

| Variable | Default | Meaning |
|---|---|---|
| `GAMESTASH_DATA_DIR` | `/data` | Database and settings |
| `GAMESTASH_WEB_PORT` | `8080` | Port of the web UI |
| `GAMESTASH_UPDATE_CHECK` | `true` | Ask GitHub twice a day whether a new version is out |

## Development

Needs the .NET 10 SDK and Node.js 22 or newer.

```sh
cd web && npm install && npm run build && cd ..
GAMESTASH_WEB_DIR=web/build dotnet run --project src/Gamestash   # http://localhost:8080
dotnet test                                                      # server tests
cd web && npm run dev                                            # UI with hot reload on :5173, API proxied to :8080
```
