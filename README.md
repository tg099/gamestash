# Gamestash

Gamestash is a self-hosted game download cache for your home network: every game, update and patch that one
PC downloads is kept on your server, and the next PC gets it at LAN speed instead of over your internet connection.

It is a drop-in replacement for [LanCache](https://lancache.net) that adds a web interface, game libraries
from Steam, Epic, Ubisoft Connect, Battle.net and Riot, games that are downloaded and kept up to date before
anyone asks, and tools to manage what is on the disk.

[Deutsch](README.de.md) · [Unraid guide](docs/unraid.md) · [DNS setup](docs/dns.md) ·
[Switching from LanCache](docs/lancache-import.md) · [Changelog](CHANGELOG.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/en/overview-dark.png">
  <img alt="The overview page of Gamestash" src="docs/screenshots/en/overview-light.png">
</picture>

## Why Gamestash

LanCache does one thing well: it caches what PCs download. Everything else is up to you. Gamestash keeps
that core, compatible with the same DNS setup and the same cache layout, and builds on it:

- **It knows your games.** Link your Steam, Epic and Ubisoft Connect accounts, pick Battle.net and Riot
  games, and Gamestash shows each game with how much of it is cached, which version, and what an update would
  cost.
- **It downloads ahead.** New purchases, pre-orders and updates are downloaded at night, on a schedule you
  set, so they are already on the server when someone wants to play.
- **It stays out of the way.** Downloads back off when someone else needs the connection, and pause entirely
  while you play (game mode, switchable from the app, from Home Assistant or detected from Steam).
- **It cleans up after itself.** Old versions of games are removed on their own, and there is a size limit,
  a per-game view of the disk and checks that the index and the disk agree.
- **You can switch without starting over.** An existing LanCache cache is imported in place, without
  copying or downloading anything again. Games already installed on a PC can be copied into the cache from
  that PC instead of from the internet.

## Features

**Cache**
- Transparent HTTP cache for every platform on the community [cache-domains](https://github.com/uklans/cache-domains)
  list: Steam, Epic Games, Battle.net, EA/Origin, Ubisoft, Riot, Xbox and Windows Update, Nintendo,
  PlayStation, Rockstar, Wargaming and more. The list is refreshed weekly.
- HTTPS connections on those domains are passed through untouched (SNI), like LanCache's sniproxy.
- Live view of what each PC is downloading, from the cache and from the internet, with device names.
- Hosts that are not on the list are shown, and can be cached on request.
- Statistics: data served from the cache, waiting time saved, a year in review.

**Libraries and automatic downloads**
- Steam: link accounts by QR code or password with Steam Guard (only a sign-in token is stored, encrypted).
  Full library with cache status per game, languages, operating systems, DLC and beta branches.
- Epic Games: link accounts, library, languages (where the language packs are known) and optional parts per
  game.
- Ubisoft Connect: link accounts (with two-step verification), library, languages and optional content per
  game; DLC content only when an account owns it.
- Battle.net: no account needed; every Battle.net game is in the library, others can be added by product
  code. Only the parts of Blizzard's archives that a client actually reads are downloaded.
- Riot: no account needed; League of Legends, VALORANT, Teamfight Tactics, 2XKO and Legends of Runeterra
  for Windows (region EUW) in the chosen languages, kept on the newest version.
- Keep games up to date: every update automatically, only for recently played games, after asking you, or
  never.
- Newly bought games can be downloaded right away, pre-ordered ones before release.
- Household members can request games; an admin approves them, or requests are approved automatically
  within a per-person storage quota.
- Steam download servers are measured daily and the fastest one is used.

**Downloads**
- One queue for all platforms, sorted by play habits: games that will probably be played today (played
  recently, often, or usually on this weekday) come first. Downloads can still be dragged to a fixed place.
- A weekly schedule with time slots: full speed, limited to a set speed, or no downloads; a slot can apply
  to updates or new games only, and to some platforms. An optional daily limit in GB.
- Priority for newly bought games, approved requests, downloads started by hand, preloads or updates of
  recently played games: they skip the schedule and the limits.
- "PCs come first": Gamestash's own downloads wait while a PC downloads from the internet.
- Sharing the connection: Gamestash watches the connection's response time and slows down when someone
  else needs bandwidth.
- Game mode pauses Gamestash's own downloads while anyone plays, switched in the app, by Home Assistant, or automatically
  while a linked Steam account is in a game.
- Copy games from a PC where they are installed: the browser reads the `steamapps` folder and sends
  only the parts that are missing; the server rebuilds Steam's chunks from them.

**Storage**
- Size limit; when it is reached, whatever has gone unused the longest makes room.
- Per-platform and per-game view, delete single games or Steam depots, cleanup suggestions.
- Old versions are tidied away daily and after each update. Whatever a PC downloaded in the last three days stays.
- Integrity check (index against disk) and a read speed check of the cache disk.
- Zero-copy import of an existing LanCache cache.

**Around it**
- Notifications through ntfy, Gotify, Discord and Telegram (finished downloads, cached updates, a full cache,
  requests, completed imports, new Gamestash versions, problems). For Gotify, create an app under
  **Apps** and enter its token and your server address without `/message` in **Settings → Notifications**.
- Home Assistant over MQTT with auto-discovery: cache size, today's traffic, speeds, active downloads,
  update available, and a game mode switch.
- DNS setup for Technitium, Pi-hole, AdGuard Home, dnsmasq, OpenWrt, Unbound (pfSense, OPNsense), BIND,
  PowerDNS and lancache-dns: ready-made entries to copy or fetch, and for Technitium and AdGuard Home
  Gamestash writes them itself and keeps them current. Without a DNS server of your own,
  Gamestash answers DNS itself.
- DNS check: asks your DNS server for every platform's domains over IPv4 and IPv6 and tells you what is
  not pointing at Gamestash, checks the fail-safe record, reads the Technitium LanCache app's settings, and
  tests the PC you are sitting at.
- Optional Prometheus metrics endpoint.
- Multiple users with admin and member roles, start passwords, and sessions that end after 30 days unused.
- German and English interface, light and dark mode, accent colours and more than 140 themes.
- Works on phones and can be installed to the home screen.
- Tells admins when a new version is out.

## Screenshots

| Games | Settings |
|---|---|
| ![Steam library with cache status per game](docs/screenshots/en/games-light.png) | ![Download schedule and connection sharing](docs/screenshots/en/settings-light.png) |

<p align="center"><img alt="Gamestash on a phone" src="docs/screenshots/en/phone-light.png" width="300"></p>

## Requirements

- A Linux machine that runs containers and is always on: an Unraid server, a NAS, a mini PC.
  Images are built for `amd64` and `arm64`.
- A disk for the cache. An SSD or NVMe drive is strongly recommended: a cached game has to come off the
  disk faster than your LAN can carry it.
- Its own IP address on your LAN, because Gamestash answers on ports 80 and 443 (like LanCache).
- A DNS server that sends game download domains to that address: Technitium, Pi-hole, AdGuard Home,
  dnsmasq, Unbound, BIND or anything else that can redirect domains. Without one, Gamestash can answer DNS
  itself. See [DNS setup](docs/dns.md).

## Quick start

### Unraid

*Apps* tab → search for **Gamestash** → *Install*, then follow the
[Unraid guide](docs/unraid.md). In short: network `br0` with a fixed IP, the cache folder directly on a
pool (`/mnt/cache/gamestash`, not `/mnt/user/…`), app data in `/mnt/user/appdata/gamestash`.

### Docker Compose

Copy [`docker-compose.example.yml`](docker-compose.example.yml) to `docker-compose.yml`, change the lines
marked `change`, then:

```sh
docker compose up -d
```

The example gives the container its own address on the LAN through a `macvlan` network. If the machine
does nothing else on ports 80 and 443, `network_mode: host` works too; the example shows both.

### docker run

```sh
docker network create -d macvlan -o parent=eth0 \
  --subnet 192.168.1.0/24 --gateway 192.168.1.1 lan

docker run -d --name gamestash --restart unless-stopped \
  --network lan --ip 192.168.1.20 \
  -e TZ=Europe/Berlin \
  -e GAMESTASH_UPSTREAM_DNS=1.1.1.1,9.9.9.9 \
  -v /srv/gamestash/cache:/cache \
  -v /srv/gamestash/data:/data \
  ghcr.io/tg099/gamestash:latest
```

The container runs as user `99` and group `100` (Unraid's `nobody:users`). Outside Unraid, either give
the two folders to that user (`sudo chown -R 99:100 /srv/gamestash`) or run the container as their owner
with `--user 1000:1000`.

### First start

1. Look at the container log. As long as there is no account, Gamestash prints a one-time setup code:

   ```
   No account yet. Open the web UI on port 8080 and create the first account with this setup code: 9XHR-P3SB
   ```

   The code is new on every start and only lives in memory. To choose it yourself, set
   `GAMESTASH_SETUP_CODE`.
2. Open `http://<gamestash-ip>:8080`, enter the setup code and create the first account. It becomes the
   admin and can add everyone else in the household.
3. Point your DNS at Gamestash (see below). The overview shows a checklist with the remaining steps,
   including the optional switch from LanCache.

## DNS setup

Your DNS server has to answer the game download domains (Steam's `lancache.steamcontent.com`, Epic's,
Blizzard's CDNs …) with Gamestash's IP, exactly as it would for LanCache. If you already run LanCache,
change its target address to Gamestash and you're done.

*Settings → Network and DNS → Set up DNS* in Gamestash detects your DNS server and shows the steps for it:

- **Technitium, AdGuard Home:** Gamestash writes the entries through their API and keeps them
  current. With Technitium it also sets up a fail-safe with the Failover app, so the home falls back to
  downloading directly from the internet within about 30 seconds when Gamestash is down.
- **Pi-hole, dnsmasq, OpenWrt, Unbound, pfSense, OPNsense, BIND, PowerDNS, lancache-dns:** ready-made entries to
  copy, also served at `http://<gamestash>:8080/dns/…` for a cron job or AdGuard's filter lists.
- **No DNS server of your own** (only an ISP router): Gamestash answers DNS on port 53 itself and forwards
  everything that isn't a game download.

[docs/dns.md](docs/dns.md) describes every setup by hand, and why IPv6 needs care.

Try it on a single PC first by adding `<gamestash-ip> lancache.steamcontent.com` to its hosts file.

## Configuration

Most settings live in the web UI. The container is configured with environment variables:

| Variable | Default | Meaning |
|---|---|---|
| `GAMESTASH_UPSTREAM_DNS` | `1.1.1.1,9.9.9.9` | DNS servers Gamestash uses to find the real download servers. **Never** your LanCache DNS, or requests would loop back to Gamestash. IP addresses (optionally with `:port`), separated with commas; anything else is ignored with a warning in the log. |
| `TZ` | `UTC` | Time zone for the download schedule, e.g. `Europe/Berlin` or `America/New_York`. |
| `GAMESTASH_CACHE_MAX_GB` | whole disk minus 5 % | Size limit of the cache in GB. A limit set in the UI (*Settings → Storage*) takes precedence. |
| `GAMESTASH_CACHE_DIR` | `/cache` | Where the cached data is stored inside the container. |
| `GAMESTASH_DATA_DIR` | `/data` | Database, settings, encryption key, manifests. |
| `GAMESTASH_IMPORT_DIR` | *(unset)* | Folder where an old LanCache cache is mounted, to import it. See [Switching from LanCache](docs/lancache-import.md). |
| `GAMESTASH_SECRET_KEY` | *(unset)* | Key that encrypts the Steam and Epic sign-in tokens. Any string, or 32 bytes in base64. If unset, a random key is created as `secret.key` in the data folder. |
| `GAMESTASH_WEB_PORT` | `8080` | Port of the web UI and the API. |
| `GAMESTASH_CACHE_PORT` | `80` | Port of the cache. Clients always connect on 80, so only change this behind a port mapping. `0` turns the cache off. |
| `GAMESTASH_HTTPS_PORT` | `443` | HTTPS passthrough. `0` turns it off (launchers that use HTTPS on cached domains will then fail). |
| `GAMESTASH_DNS_PORT` | `53` | Port of Gamestash's own DNS server, which only listens while it is switched on in the web UI. `0` never listens. |
| `GAMESTASH_UPDATE_CHECK` | `true` | Ask GitHub twice a day whether a new version is out and show it to admins. `false` turns it off. |
| `GAMESTASH_METRICS` | `false` | `true` serves Prometheus metrics at `/metrics` on the web port. See [docs/metrics.md](docs/metrics.md). |
| `GAMESTASH_METRICS_TOKEN` | *(unset)* | If set, scrapers have to send `Authorization: Bearer <token>`. |
| `GAMESTASH_LANGUAGE` | *(unset)* | `de` or `en`: the language of notifications and Home Assistant entity names. Admins can also set it under *Settings → Notifications*, which takes precedence. Unset: the first admin's UI language; if that is "System", German for German-speaking time zones (`TZ`), English otherwise. |
| `GAMESTASH_SETUP_CODE` | *(unset)* | Presets the one-time setup code for the first account. Unset: a random code is printed in the container log on every start until an account exists. |

Set by the image, normally left alone: `GAMESTASH_WEB_DIR` (the built web UI), `GAMESTASH_VERSION`
(shown in the UI) and `GAMESTASH_UPDATE_REPO` (the GitHub repository checked for releases,
`tg099/gamestash`). Standard ASP.NET Core settings work as well, for example
`Logging__LogLevel__Default=Debug` for more detailed logs.

At start, Gamestash logs one line with the settings in effect (cache limit, ports, upstream DNS, metrics,
where the secret key comes from, the user it runs as), which is the first thing to look at when something
behaves unexpectedly.

### Ports

| Port | Purpose |
|---|---|
| `53/udp`, `53/tcp` | Only while *Gamestash as DNS server* is switched on in the web UI. |
| `80/tcp` | The cache. Your DNS sends game downloads here. Also answers `/lancache-heartbeat` (`204` while the cache is usable, `503` if the cache folder is missing) for the DNS fail-safe. |
| `443/tcp` | HTTPS passthrough for the same domains. Nothing is decrypted or cached. |
| `8080/tcp` | Web UI, API, `/api/health` and, if enabled, `/metrics`. |

### Volumes

| Path | Contents | Size |
|---|---|---|
| `/cache` | The cached data, in 1 MiB slices. | as large as you like; this is the cache |
| `/data` | `gamestash.db` (SQLite), `secret.key`, downloaded manifests, the cache-domains list. | small, typically well under 1 GB |
| `/lancache` | Optional: an old LanCache cache to import. After the import it belongs to Gamestash. | |

## Updating

Releases are published as images on the GitHub container registry:

| Tag | What |
|---|---|
| `latest` | the newest stable release |
| `0.2`, `0.2.0` | a release line or an exact version |
| `testing` | the newest build: every change on `main`, release candidates and releases |

On Unraid, use *Check for Updates* on the Docker tab. With Compose: `docker compose pull && docker compose up -d`.
The database is migrated automatically at start. Going back to an older version after a migration is not
supported, so back up `/data` before you update.

## Backup

Back up the **data folder**. It is small and holds everything that can't be recreated:

- `gamestash.db` with its `-wal` and `-shm` files: users, settings, linked accounts, the queue and the
  index of the cache. Stop the container first, or copy all three files together.
- `secret.key`: without it, linked Steam and Epic accounts have to be signed in again. Keep it with the
  database, but somewhere private. (Or set `GAMESTASH_SECRET_KEY` and keep that value safe instead.)

The cache folder doesn't need a backup: everything in it can be downloaded again. If an older database is
restored next to a newer cache, run *Settings → Storage → Checks → Integrity* to bring the index and the disk
back in line.

## Database repair

After an unclean shutdown, detected corruption or an upgrade from 0.3.2, Gamestash checks SQLite
before serving requests. A large database can take several minutes. Check the container log for progress.
If a running server reports database corruption, new client downloads bypass the cache. Stop the
container, [back up the data folder](#backup) and start it again.

**If repair failed in 0.3.3 or 0.3.4**, stop the container and back up `/data` before updating.
Keep the existing `/data` and `/cache` mounts and leave `gamestash.db.repair-failed` in place.
Gamestash retries once for newly supported damage. Version 0.3.4 added duplicate key repair.
Starting with 0.3.5, Gamestash can also recover complete cache records from detached SQLite
pages when the remaining indexes and slice metadata agree.

Gamestash saves a private snapshot in `/data/gamestash-before-repair-*.db` and tests the repair
on a separate copy. Allow space for both copies and SQLite working files. The snapshot **contains
the original damage**. Keep it private. When multiple entries claim the same cache key, Gamestash
removes all conflicting entries and their slice mappings from the active database. The files stay
on disk. The affected downloads are fetched again on demand. For detached pages Gamestash compacts
the trial copy and verifies it before installing it in an exclusive SQLite transaction. It checks
integrity and foreign keys again on the restored database. This cannot verify files on the cache disk.

If repair fails or is interrupted, startup stops. Check disk health, space and permissions before
retrying manually. In the Unraid terminal or Docker host shell, replace `gamestash` with the container
name and use the same image version you installed. The commands assume the standard `/data` mount.

```sh
docker stop gamestash
docker run --rm --volumes-from gamestash "$(docker inspect --format '{{.Image}}' gamestash)" repair-db
```

On success, run `docker start gamestash`. If damage persists, restore a known-good data backup while
the container is stopped. Keep the database and WAL files from the same backup together.
The storage page's cache integrity check cannot repair SQLite tables.

## Monitoring

- `GET /api/health` on port 8080 answers `200` with `{"status":"ok", …}` while the database is readable,
  the data folder is writable and the cache folder is there and takes data, and `503` with
  `"status":"error"` and the failing check (`database`, `data_dir`, `cache_dir`) otherwise. A test file goes
  into the cache folder only while storing downloads fails, so array disks can still spin down. The image's
  Docker `HEALTHCHECK` uses it; Uptime Kuma and similar tools can too.
- `GET /lancache-heartbeat` on port 80 is meant for the DNS fail-safe (see above).
- Prometheus metrics are documented in [docs/metrics.md](docs/metrics.md).
- Home Assistant: *Settings → Home Assistant* connects to your MQTT broker and sets up the sensors and the
  game mode switch through discovery.

## FAQ and troubleshooting

**Downloads don't go through Gamestash.**
Run *Settings → Network and DNS → Check now*. It asks your DNS server for each platform's domains and
says which ones don't point at Gamestash, also over IPv6. *Test from this PC* checks the PC you are at. A PC that uses a different DNS server (a hard-coded `8.8.8.8`,
encrypted DNS configured in the operating system) bypasses the cache.

**Steam downloads everything from the internet anyway.**
Steam looks for a cache under `lancache.steamcontent.com`. That name has to resolve to Gamestash. Restart
Steam after changing DNS.

**The container stops right after starting, with "Folder … is not writable".**
Gamestash runs as `99:100` and needs to create files in `/data` and `/cache`. Fix the owner of the host
folders (`chown -R 99:100 …`) or run the container as the folder's owner (`--user`).

**Downloads loop or fail with 508 Loop Detected.**
`GAMESTASH_UPSTREAM_DNS` points at your LanCache DNS. It must be a DNS server that returns the real
addresses, for example `1.1.1.1` or your router.

**The cache is slow on Unraid.**
Map the cache to a pool path such as `/mnt/cache/gamestash`, not `/mnt/user/…`. Unraid's user share layer
costs a lot of throughput. *Settings → Storage → Checks → Read speed* measures whether the disk keeps up.

**Can I run Gamestash next to LanCache?**
Not on the same IP and ports. Gamestash replaces LanCache; you can import its cache. See
[Switching from LanCache](docs/lancache-import.md).

**I forgot my password.**
Another admin can give you a new start password under *Settings → People*. If nobody else can, reset it
from the server (replace `gamestash` with your container's name):

```sh
docker exec gamestash dotnet Gamestash.dll list-users
docker exec gamestash dotnet Gamestash.dll reset-password <username>
```

`reset-password` prints a new start password, which has to be changed at the next sign-in, and signs the
account out on all devices.

**Does Gamestash need my Steam password?**
Only once, if you sign in with a password instead of the QR code. The sign-in runs between Gamestash and
Steam; Gamestash keeps the sign-in token Steam issues, encrypted, never the password.

**What happens when Gamestash is down?**
Without the fail-safe, game downloads in your home fail until it is back. With the Technitium Failover app
set up as in [docs/dns.md](docs/dns.md), PCs download directly from the internet after about 30 seconds.

## Security

Gamestash is built for a home network. Please read [SECURITY.md](SECURITY.md); the short version:

- **Never expose ports 80 and 443 to the internet.** Like LanCache, the cache forwards requests for any
  host name it is asked for. On the internet that would be an open proxy.
- Keep the web UI on your LAN too. For access from outside, use a VPN (WireGuard, Tailscale) or a reverse
  proxy with HTTPS. Gamestash trusts `X-Forwarded-For` and `X-Forwarded-Proto` from private addresses and
  then sets secure cookies.
- The first account can only be created with the setup code from the container log, so nobody else on
  the network can claim the admin account before you do.
- Passwords are stored as PBKDF2-SHA512 hashes, Steam and Epic tokens are encrypted with the secret key,
  sign-in attempts are rate limited, and API keys (for Home Assistant) can only switch game mode.
- The container runs as an unprivileged user; the only extra capability is binding ports below 1024.

## How it works

```
PC ──DNS──► your DNS (LanCache list) ── "steam, epic, … = Gamestash" ──► PC
PC ──HTTP:80──► Gamestash ──► cache hit: from disk at LAN speed
                          └─► cache miss: from the real server (via the upstream DNS), stored on the way
PC ──HTTPS:443──► Gamestash ──► passed through untouched
```

- One .NET process does everything: the cache on port 80, the HTTPS passthrough on 443, the web UI and API
  on 8080, and the background work (its own downloads, update checks, tidying up). The index lives in SQLite, the
  data in 1 MiB slice files, written to a temporary folder first so a crash never leaves a half-written
  slice behind.
- Cache keys are built the way LanCache builds them, so a LanCache cache can be indexed in place.
- For its own downloads, Gamestash uses each platform's own protocol (SteamKit2 for Steam, Epic's and Blizzard's manifests) to
  know which files make up a game and version, then requests them through its own cache, exactly as a PC
  would.
- The web UI is a static SvelteKit app served by the same process; live data comes over server-sent events.

## Contributing

Bug reports, ideas and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for the
development setup, project layout and conventions, and use the issue templates for bugs and feature
requests.

## License

Gamestash is source-available under the [PolyForm Strict License 1.0.0](LICENSE) with additional
permissions. In short:

- You may use it free of charge for yourself and run it for friends and family, as long as you don't
  charge for it.
- No commercial use, no selling it or access to it, no redistribution, and no modified versions or forks
  of your own.
- You may change the code only to propose the change here as a pull request.

The [LICENSE](LICENSE) file is the binding text.

Gamestash isn't affiliated with Valve, Epic Games, Blizzard or any other platform it caches, nor with the
LanCache project.
