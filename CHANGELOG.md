# Changelog

All notable changes to Gamestash. Versions follow [semantic versioning](https://semver.org); release
candidates (`-rc.N`) and every change on `main` are published with the `testing` image tag.

## 0.3.8 (2026-12-28)

### Added
- Two new library filters show games with no cached data and games that Gamestash isn't
  keeping up to date. Both work across all platforms and include game counts.

### Fixed
- Downloads could finish with missing data if a server changed a file between requests.
  Gamestash now checks which parts are still cached and fetches discarded parts again.
- Steam games with automatic updates could stay at 99% after a download. Gamestash now
  checks for missing chunks even when the version hasn't changed and stops retrying if
  the gap doesn't shrink.
- When a game is almost complete, the library shows how much data is missing. This also
  makes small gaps visible when the cached and total sizes round to the same value.

## 0.3.7 (2026-12-21)

### Added
- Gotify now supports all seven Gamestash notification types. In **Settings → Notifications**,
  enable Gotify, enter your server address and app token, and send a test before saving.
  Messages use priority 5. Existing notification settings stay unchanged.

### Fixed
- Testing a notification channel now ignores unfinished edits to other channels.
- The delivery status shows the latest result even when two attempts finish in the same second.

## 0.3.6 (2026-12-21)

### Fixed
- Gamestash retries session checks after temporary connection or server errors and keeps you on
  the page you requested. These errors could previously send you back to the login screen.
- Steam downloads now respect package licenses for depots from other apps. This prevents an
  unlicensed extra, such as the Elite Dangerous VR demo, from blocking the whole download.
- Gamestash uses the manifest version specified by the game and the account that owns the game
  or DLC. Cache cleanup skips depots when games require different versions of the same files.
- If a Steam manifest request fails, the log now includes the game ID and branch alongside the
  depot and manifest IDs.

## 0.3.5 (2026-12-21)

### Fixed
- Startup and `repair-db` can recover complete cache entries from detached SQLite pages when the
  remaining indexes and slice metadata agree. After a failed repair in 0.3.3 or 0.3.4, Gamestash
  retries once if it detects newly supported damage. It saves a snapshot and verifies the repair
  on a separate copy. See [database repair](README.md#database-repair).
- Prevented duplicate Steam downloads when a library check runs while a new purchase is being queued.

## 0.3.4 (2026-12-21)

### Fixed
- Fixed startup when duplicate cache keys prevented SQLite from rebuilding the unique index (#6).
  After a failed 0.3.3 repair, Gamestash retries once if it confirms duplicates. It saves a snapshot,
  tests recovery on a copy and excludes conflicting entries from the active cache. Affected files
  are downloaded again on demand. See [database repair](README.md#database-repair).
- Client downloads now bypass the cache when the running server detects SQLite corruption.
  Startup refuses to create a fresh database if the original is missing and side files remain.
- The release smoke test now checks recovery from duplicate keys and the offline `repair-db` command.

## 0.3.3 (2026-12-20)

### Fixed
- Fixed the misleading setup prompt and blank Storage page when cache statistics fail (#6).
  Available data stays visible. Detected SQLite corruption now triggers a warning and a failing health check.
- Added automatic database checks after an unclean shutdown, detected corruption or an upgrade from
  0.3.2. Gamestash saves a snapshot and tests index repair on a separate copy before changing the
  original. If the repair fails, startup stops and automatic retries are blocked.
  See [database repair](README.md#database-repair) for manual recovery.

## 0.3.2 (2026-12-14)

### Changed
- Replaced automatic Pi-hole v6 API setup with a guided file-based setup (`/etc/dnsmasq.d/05-gamestash.conf`,
  with `misc.etc_dnsmasq_d` instructions, a copy-paste `curl` command, and `conf-file=/etc/pihole/gamestash.conf`
  notes) after Pi-hole FTL 6.7.1 blocked modifying `misc.dnsmasq_lines` via the API and web UI (#5).
- Updated the built-in `cache-domains.json` fallback with additional Blizzard (`blzddistkr1-a.akamaihd.net`),
  Epic (`*.epicgamescdn.com`), and Riot PBE (`pbe.riotcdn.net`, `*.pbe.riotcdn.net`) domains, and lowered
  routine `HttpClient` info logs to warning level.

### Fixed
- **Downloads & Proxy:** `200 OK` responses larger than 1 MiB without `Range` support (such as incompressible
  Steam chunks) are now split into slices and cached cleanly instead of failing as `uncacheable` (#4). Hardened
  upstream header/error timeouts and TCP keep-alive, lifted Kestrel rate/body limits on the cache port, made
  slice commits atomic and `cache_objects.id` non-reusable (`AUTOINCREMENT` + `ETag`/size checks), fixed SNI
  half-close/TLS ClientHello/multi-IP/IPv6 failover handling, and fixed RFC 9110 range/header/`HEAD`
  responses and direct fallback for uncacheable manifests.
- **Prefill & Throttling:** Removed the self-reinforcing `LineSpeed()`/`ceiling` throttle trap that could
  pin full-speed prefills to `32 KiB/s`, tracked DNS RTT baselines per upstream server, stopped missing
  UDP/53 probes or `Quiet` pauses from collapsing the download rate, isolated offline backoff per service,
  excluded prefill traffic from `DiskGate.Busy` and Prometheus PC metrics, and batched large `PrefillStore`
  writes to prevent `SQLITE_BUSY` stalls.
- **Steam, Epic, Battle.net, Ubisoft & Riot:** Added CDN host-pool failover and Steam `GetCDNAuthToken`
  signing (including shared-depot owner AppIds and `ReverseImport`/ranking probes), fixed Steam HTTP-PICS
  (`UseHttp`), depot selection, `SetLoaded`/watcher completion races, and atomic `ReverseImport` multi-slice
  commits; fixed Battle.net 9-byte `EKey` matching and `file-index` lookup, Epic signed `queryParams`/SDL
  fallbacks/token refresh/host failover, Ubisoft signed-URL host routing/404 failover/batch chunking/`Demux`
  close races, and Riot hotfix release sorting and manifest paths.
- **Storage, Import, DNS, Notifications & Home Assistant:** Hardened `IntegrityCheck` and `Tidy` against
  races with live downloads, persisted LanCache import ownership and normalized percent-encoded URLs, made
  `GamestashDns` bypass cache answers on `WriteProblem`, fixed Telegram HTML truncation and 429 `retry_after`
  handling across decoupled notification channels, aligned Technitium HTTPS check certificates and cache port
  URLs, fixed `YearReview` totals beyond 400 groups, and changed Home Assistant `saved_time` `state_class`
  to `measurement`.
- **Web UI & Auth:** Fixed route-guard prefix matching, Steam QR/2FA `waiting` state and expired poll
  handling, embedded DNS setup IP/Technitium sync, serialized game-settings saves, mobile library layout
  lockouts, missing error translations, `GET /api/steam/games/{id}` request filtering, admin-only global
  game-mode clear, `IUserCleanup` for game mode and logins, and null-input validation across API endpoints.

## 0.3.1 (2026-12-12)

### New
- Ignore specific Steam games in game mode so single-player games, background tools or ASF apps don't pause
  downloads: click *Ignore* directly in the *Downloads* status banner or the *Games* playing banner, toggle
  *Ignore in game mode* on any game's detail page, or manage the full list under *Settings → Internet
  connection* (including adding custom Steam App IDs). Ignored games stay hidden from the playing banners
  while running.
- *Automatic game mode* switch per Steam account under *Settings → Steam accounts*, so an account used for
  tools like ASF can be excluded from triggering game mode altogether.

### Changed
- Reworked all 141 themes with engine, contrast and dark-mode improvements, plus a seamless top scroll fade
  and a sticky settings sidebar and title while scrolling.
- The storage speed test now skips tiny depots that skew read-speed measurements.

### Fixed
- AdGuard Home automatic DNS setup failed with `HTTP 415: only content-type application/json is allowed`
  because the JSON request included a `charset=utf-8` parameter. Pi-hole v6 now uses the same strict
  `application/json` helper, and Technitium URL/error handling, OpenWrt `uci` server syntax and the IPv6
  DNS check were hardened as well.
- Repeat Steam `PlayingSessionStateCallback` updates no longer re-enable game mode after it was turned off
  manually.
- A game update that changes again while it is downloading no longer leaves a cancelled download in
  *Done*: the new download takes over what the old one loaded, its start, a pause and its place in the
  queue, so the list shows one entry with the full amount.
- Assorted backend and frontend bug fixes from a full code review (concurrency, parser edge cases, switch
  states and UI polish).

## 0.3.0 (2026-12-06)

Everything from `0.3.0-rc.1`, plus a round of hardening: Gamestash keeps PCs downloading when parts of it
run into trouble, and never forgets a cache that is only out of reach.

### New
- *Set up DNS* (from the home page's checklist and *Settings → Network and DNS*): pick or detect your DNS
  server and follow the steps for it, with Gamestash's address already filled in. Covers Technitium,
  Pi-hole, AdGuard Home, dnsmasq, OpenWrt, Unbound (also pfSense and OPNsense), BIND, PowerDNS Recursor and
  the lancache-dns container.
- Technitium, Pi-hole 6 and AdGuard Home are set up by Gamestash through their API: with Technitium
  including the LanCache app and the fail-safe (Failover app, zone, health check). Gamestash keeps the
  entries current when the domain list or its address changes, and can remove them again.
- Ready-made configurations at `http://<gamestash>:8080/dns/…` (dnsmasq, Pi-hole, OpenWrt script, Unbound,
  RPZ zone, AdGuard filter list, Technitium, lancache-dns), for a cron job or AdGuard's list subscription.
- Gamestash as DNS server, for homes without one of their own: answers the game download names with its
  address and forwards everything else (to the router, for example). Off unless switched on; port
  `GAMESTASH_DNS_PORT` (53). If the cache folder is missing, it sends the game names to the internet.
- DNS check: also asks for IPv6 addresses and flags names where PCs with IPv6 would download past the cache;
  *Test from this PC* checks the DNS of the PC you're sitting at. Technitium-only parts only show for
  Technitium.

### Changed
- Pages fade in gently instead of sliding in from the side.

### More robust
- When the cache can't store a download (disk full or read-only, cache folder not mounted, database not
  writable), PCs now get the file straight from the internet instead of an error. Gamestash tries storing
  again after 30 seconds, says so in the log and sends a notice at most once a day. Prefill pauses meanwhile
  and says why, instead of marking files as failed.
- The completeness check stops without dropping anything when a great many cache files are missing in a
  row, or all of them: that is a disk or LanCache folder that isn't mounted, not lost files. Before, it
  would have emptied the index.
- A background task that fails (update check, DNS sync, a platform's round …) no longer stops the whole
  app; each one carries on with its next round. One platform answering oddly no longer holds up the others.
- Gamestash's own DNS server keeps listening after network errors, and keeps answering with the last known
  settings while the database is busy.
- HTTPS passthrough keeps accepting connections after an error (for example when file handles run out for
  a moment).
- An entry in `GAMESTASH_UPSTREAM_DNS` that isn't an IP address (a typo, a host name) is ignored with a
  warning in the log instead of keeping the cache from starting.
- A damaged copy of the domain list in the data folder, or a setting saved by an older version in another
  shape, no longer breaks anything: the built-in list and the defaults take over. A downloaded domain list
  that lost most platforms is not taken over.
- Steam manifests and the domain list are written to a temporary file and swapped in, so a crash never
  leaves half a file behind. A damaged kept manifest is loaded again.
- The Docker health check no longer writes a test file to the cache folder every 30 seconds, so array disks
  can spin down. It goes by the cache's own writes instead.
- Prefill: an unexpected error with one file no longer leaves it stuck as "on its way"; it is tried again.

### Fixed
- DNS check with Technitium 15: the API token is now also sent as a bearer header.
- Large Steam product infos are fetched through the upstream DNS like everything else.
- The traffic statistics no longer keep every unknown host in memory for good.

## 0.2.0 (2026-12-03)

The first public release. It collects everything from the release candidates `0.2.0-rc.1` to `-rc.19`.
On Unraid, Gamestash is installed from the *Apps* tab (Community Applications).

### New

**Platforms**
- Epic Games: link accounts (everyone in the household can link their own), library, automatic downloads
  and updates, optional parts per game.
- Ubisoft Connect: link accounts (also with two-step verification), library with names and pictures,
  languages and optional content per game. Ubisoft's CDN only hands out files under short-lived signed
  addresses; Gamestash asks for them in batches right before downloading, also for downloads at night.
- Battle.net: every Battle.net game is in the library with its picture, without an account; others can be
  added by product code. Choose languages; Gamestash downloads only the parts of Blizzard's archives that a
  client actually reads.
- Riot: League of Legends, VALORANT, Teamfight Tactics, 2XKO and Legends of Runeterra are in the library
  without an account, with the pictures Riot's client shows. Gamestash loads the newest builds for Windows
  (region EUW) in the chosen languages, only the parts of Riot's bundles a client reads, and keeps them up
  to date.
- Steam programs of the type "application" (for example 3DMark, Wallpaper Engine) appear in the library like
  games, including DLC such as benchmarks that can be deselected one by one.

**Copying games from a PC**
- Copy a single Steam game or a whole Steam library from a PC where it is installed: open Gamestash on
  that PC, choose the `steamapps` folder, and Gamestash shows per game what is missing from the cache and
  copies over only those parts. Nothing on the PC is changed.
- The transfer runs in the background while the rest of the UI stays usable. The PC only sends; the server
  checks each part, stores it and rebuilds Steam's chunks afterwards, also across restarts. Once everything
  is transferred, the PC can be switched off.
- Parts that can't be rebuilt exactly are downloaded from the internet afterwards, so the game ends up
  complete in the cache.
- Works with older LZMA and ZIP depots (Counter-Strike 2 and others).

**Downloads and storage**
- Time windows can be limited to updates or to new games, and to some platforms ("Battle.net only at
  night"). The week bars show the plan for everything.
- Daily limit: at most this many GB from the internet per day; after that Gamestash waits until midnight.
- Priority: newly bought games (on by default), approved requests, downloads started by hand, preloads
  and updates of recently played games can each skip time windows, speed limits and the daily limit.
  Game mode and making room for PCs still apply.
- Epic: languages and optional content (HD textures …) by name, for the games whose language packs are
  known (Cyberpunk 2077 with Phantom Liberty, Marvel Rivals, Fortnite …): German by default, optional
  content off. The definitions come from the public list kept by legendary, fetched whole once a week.
  Default languages for Epic in Settings → Updates.
- Languages can be chosen before a game's size was ever worked out: Riot games show the languages Riot's
  client offers, Battle.net and Ubisoft games the usual ones until their own list is read.
- Riot and Ubisoft have default languages in Settings → Updates like Battle.net; codes match whatever the
  platform's spelling ("deDE", "de_DE", "de-DE").
- Versions read as people know them (Epic's build, Battle.net's version name, short hashes), and the
  parts of a game add up to its size.
- The download queue can be reordered by drag and drop (or arrow keys on the handle).
- The queue sorts itself by play habits: games that will probably be played today come first, going by
  when each was last played, on how many days and on which weekdays (from Steam's "playing now" and
  "last played", and Epic's library). Each download says why ("played yesterday", "often played on
  Tuesdays"). The running download finishes first; downloads dragged by hand stay where they were put
  until *Sort automatically again*. Switch: *Settings → Internet connection → Order*.
- Old versions of games are tidied away automatically, daily and a few minutes after each finished
  download, for Steam, Epic and Battle.net. Whatever a PC downloaded in the last three days stays.
- *Settings → Storage → Tidy up*: switch for the automatic tidy-up, "Tidy up now" and the last result.
- *Settings → Storage → Empty the whole cache*, with the size and the time a new download would take.
- Game cards and pages show running downloads directly ("Downloading · 45 %", "Update waiting", "Paused").
- The UI updates itself when a download finishes, something is deleted or the queue changes.

**Setup and accounts**
- Creating the first account needs a one-time setup code from the container log (or
  `GAMESTASH_SETUP_CODE`), so nobody else on the network can claim the admin account.
- The overview shows a setup checklist (admin account, storage, DNS) with an optional step for switching
  from LanCache, which can be hidden.
- Locked-out admins can reset a password from the server: `dotnet Gamestash.dll list-users` and
  `reset-password <username>` via `docker exec`.
- Notifications and Home Assistant entity names in English or German (`GAMESTASH_LANGUAGE`, or
  *Settings → Notifications*).

**Interface**
- Pages instead of popups: settings have one page per area, and games, storage details and other dialogs
  open as their own pages. Every page starts the same way: its title on the left, with the path to it above
  on the desktop ("Games › 3DMark") and "‹ People" on phones. On the desktop, pages opened from the
  settings appear next to the list of areas, which stays in place.
- Changes to a person are saved as they are made; there is no Save button any more.
- Redesigned game page.
- Reworked wording in both languages, with consistent terms across all screens (see
  [docs/glossary.md](docs/glossary.md)).
- Overview, Games and Downloads use the full window width; lists split into columns on wide screens.
- Accent colour of your choice, and more than 140 themes in 15 categories, each with a light and a dark
  side. All fonts are bundled, nothing is loaded from the internet.
- Can be installed to the home screen on phones and as an app on desktops (web app manifest).

**Operations**
- Stricter health check: `/api/health` checks that the database is readable and the data and cache folders
  are writable, and answers `503` otherwise, so Docker's health check and monitoring tools see real problems.
- A data or cache folder that isn't writable stops the start with one clear log line, including the user
  the container runs as.
- At start, Gamestash logs the settings in effect (cache limit, ports, upstream DNS, metrics, secret key
  source, user).
- Optional Prometheus metrics at `/metrics` (`GAMESTASH_METRICS`, `GAMESTASH_METRICS_TOKEN`), see
  [docs/metrics.md](docs/metrics.md).
- Container images carry OCI labels (source, license, documentation).

**Documentation**
- The Unraid template is in [tg099/unraid-templates](https://github.com/tg099/unraid-templates), the
  repository Community Applications lists.
- New README, guides for [DNS](docs/dns.md), [Unraid](docs/unraid.md) and
  [switching from LanCache](docs/lancache-import.md), a Docker Compose example, contributing and security
  guidelines, issue templates.

### Fixed

**Steam**
- Two Gamestash installations with the same Steam account no longer sign each other out; each signs in
  with its own ID, and the "no connection" note only appears after two minutes and says why.
- Counter-Strike 2 and other games with old, no longer licensed depots can be downloaded again: Gamestash picks
  only depots that one of your licenses contains, as the Steam client does.
- When Steam refuses a depot's file list, Gamestash shows an understandable message instead of an error 500.
- DLC depots whose number equals the DLC's app were wrongly skipped as "not licensed".
- A game whose data Steam refuses no longer holds up the update round for all others.
- After a long downtime, Gamestash fetches version info for all games at once instead of the next day, so
  updates from that time aren't missed.

**Cache status and downloads**
- Games showed "about 1 %" although nothing of them was cached: shared Steam redistributables counted for
  every game. They now count only when something of the game itself is there.
- After deleting, a game kept showing "complete"; checks from before a deletion no longer count.
- After a finished download a game showed the old state for up to ten minutes; it is now counted again
  right away. Epic and Battle.net games that a PC downloads update every two minutes.
- Turning off "Keep up to date" stops the game's running download; deleting a game cancels its queued
  download instead of downloading it again.
- Changing languages or DLC while a game downloads continues with the new selection.
- Game mode no longer stays on after a restart in the middle of a game.
- Copying from a PC: interrupted parts are retried with growing pauses instead of being lost, a server
  restart mid-transfer resumes with a new session, and the page stays responsive during large transfers.
- Epic: games whose publisher has several of them (Fortnite, Cyberpunk 2077 …) showed their id instead of
  name and picture, and their DLC as separate games.
- Epic: finding out the size and downloading failed with "platform unreachable": the signed manifest
  address was changed on the way and Epic's CDN refused it.
- Choosing languages on Epic, Battle.net, Riot and Ubisoft games: the list vanished after every click and
  after a restart until the size was checked again, and the size stayed the old one. The list now stays,
  the size is worked out again by itself, and languages show by name instead of codes like "de_DE".
- Requests for several byte ranges at once (Riot's patcher sends them) are answered with one part per
  range, as the CDNs do, instead of the whole file.
- Passthrough of uncached requests handles aborted connections, and the LanCache import copes with
  files that change or are replaced during the import.

**Interface**
- Several input fields reset themselves while typing (including the download limit), caused by a reload
  loop that also flooded the server with requests.
- Number fields accept both comma and period. The storage limit was pre-filled with a thousands separator
  ("1.900"), so saving without a change would have set it to 1.9 GB.
- Text no longer jumps while pages load or live values change; rows with live numbers keep their height.
- The "unsaved changes" bar no longer covers the end of a list.
- Deleted users' Steam connections are stopped, and the user dialog no longer shows old unsaved input.
- Saving Steam defaults no longer hangs while all games kept up to date are checked again.
- The game mode switch in the sidebar is no longer cut off.

### Security
- The first account can only be created with the setup code (see above).
- Sign-in attempts are limited per account as well as per address, so a spoofed `X-Forwarded-For` from
  inside the LAN doesn't lift the limit.

## 0.1.0 (2026-11-30)

First version.

- Transparent cache for every platform on the LanCache domain list, with HTTPS passthrough, live view and
  statistics.
- Fail-safe through Technitium's Failover app (`/lancache-heartbeat`).
- Users with sign-in, admin and member roles, German and English UI, light and dark mode.
- Zero-copy import of an existing LanCache cache.
- Steam: linked accounts, library with cache status, languages, update detection, automatic downloads on
  a schedule, latency-based throttling, game mode, requests with quotas, fastest download server.
- Storage management: delete per game and depot, size limit, cleanup suggestions, integrity and read speed
  checks, device names.
- Notifications (ntfy, Discord, Telegram), Home Assistant over MQTT, DNS check through the Technitium API,
  year in review.
- Update check against GitHub releases.
- Docker image for `amd64` and `arm64`, Unraid template.
