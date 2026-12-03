# Contributing to Gamestash

Thanks for helping. Bug reports, ideas and pull requests are all welcome.

Before you start on something larger, open an issue (or comment on an existing one) so we can agree on the
approach. Gamestash's [license](LICENSE) allows changes to the code only to propose them here; by opening a
pull request you grant the permissions described in the license's "Contributions" section.

## Reporting bugs

Use the *Bug report* issue template. The most useful things to include:

- the Gamestash version (*Settings → About Gamestash*, or the first log line),
- how it runs (Unraid, Docker Compose, other) and which DNS setup,
- the two log lines Gamestash prints at start (settings in effect) and anything around the problem.

Check logs for anything private before posting: IP addresses, host names, account names.
Security issues don't belong in public issues; see [SECURITY.md](SECURITY.md).

## Development setup

You need:

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Node.js 22 or newer with npm
- Docker only if you want to build the image (CI builds it for releases)

```sh
git clone https://github.com/tg099/gamestash.git
cd gamestash
cd web && npm install && cd ..
```

Run the server and the UI in two terminals:

```sh
# 1) server: web UI/API on :8080, cache on :8081, HTTPS passthrough on :8443, data in ./data
GAMESTASH_DATA_DIR=data GAMESTASH_CACHE_DIR=data/cache GAMESTASH_WEB_DIR=web/build \
GAMESTASH_CACHE_PORT=8081 GAMESTASH_HTTPS_PORT=8443 \
  dotnet run --project src/Gamestash

# 2) UI with hot reload on :5173; /api is proxied to :8080
cd web && npm run dev
```

Open http://localhost:5173 and create an account. The `data/` folder is ignored by git.

To send cache traffic through your development server, point a client at port 8081, for example
`curl -H 'Host: lancache.steamcontent.com' http://localhost:8081/...`, or map a test PC's hosts file to a
machine that forwards port 80.

### Tests and checks

```sh
dotnet test                      # server tests (xUnit, in-process server with a temporary data folder)
cd web && npm run check          # Svelte and TypeScript checks
cd web && npm run build          # the static build the server serves
```

CI runs exactly these on every push and pull request. Some tests talk to the real Steam and Battle.net
services; they are skipped unless you set `GAMESTASH_STEAM_LIVE=1` or `GAMESTASH_PLATFORM_LIVE=1`.

### Building the image

```sh
docker build -t gamestash:dev --build-arg VERSION=0.0.0-dev .
```

The build is multi-stage: the web UI is built once, the server is cross-compiled for the target platform,
and the runtime image is `mcr.microsoft.com/dotnet/aspnet:10.0`, running as `99:100`.

## Project layout

```
src/Gamestash/            the server (.NET 10, minimal APIs, SQLite through Dapper)
  Program.cs              wiring: ports, features, middleware, static web UI
  GamestashConfig.cs      environment variables (GAMESTASH_*)
  Contracts.cs            interfaces between features, with do-nothing defaults
  Data/                   database access and migrations
  Auth/, Users/           sign-in, sessions, users
  Proxy/                  the cache: HTTP proxy on :80, slice store, HTTPS passthrough, domain list
  Import/                 taking over a LanCache cache
  Steam/, Epic/, Blizzard/, Platforms/
                          platform accounts, libraries, versions, taking over games from a PC
  Prefill/                download queue, time windows, throttling, game mode
  Manage/                 storage, tidy-up, checks, devices
  Extras/                 notifications, Home Assistant, DNS check, year in review
  Health/, Metrics/       /api/health, start-up checks, Prometheus endpoint
  Updates/                the "new version available" check
tests/Gamestash.Tests/    server tests, one folder per feature
web/                      the UI (SvelteKit, static adapter, Svelte 5)
  src/routes/             pages: the app shell, sign-in, setup, password change
  src/lib/ui/             components, one folder per feature
  src/lib/ui/lang/        texts: de.ts, en.ts and features/<feature>.{de,en}.ts
  src/lib/themes/         themes
docs/                     guides, screenshots
unraid/                   icon for the Unraid template (template: tg099/unraid-templates)
```

Each feature registers itself with an `Add<Feature>()` and a `Map<Feature>()` extension, owns its tables
(its own list of migrations, ids prefixed with the feature name; never edit a released one, add a new
one) and talks to other features only through `Contracts.cs`.

## Conventions

- **Code comments are in English.** Explain why, not what. Keep them short.
- **Every UI text exists in German and English.** Texts live in `web/src/lib/ui/lang/`: `de.ts`/`en.ts`
  for shared texts and `features/<feature>.de.ts`/`.en.ts` per feature. Both files of a pair have identical
  keys; the English file is typed against the German one, so `npm run check` fails on a missing key. Keys
  are prefixed with the feature (`steam.…`, `prefill.…`). Errors from the API are codes (`{"error":"…"}`)
  that the UI translates (`err.<code>`).
- **Plain language in the UI.** Short sentences, no jargon where an everyday word works, no intro text above
  content. Say what happens, not how it is implemented.
- **C#**: nullable reference types on, warnings are errors, file-scoped namespaces, primary constructors
  where they fit. JSON is `snake_case`.
- **Svelte/TypeScript**: Svelte 5 runes, tabs for indentation, imports through `#lib/…`.
- **Behaviour changes come with tests** where the server is concerned.
- **Never block a PC's download.** Anything that runs in the background (checks, preloading, tidy-up) has
  to yield to clients loading from the cache.

## Pull requests

- One topic per pull request, with a short description of what changes for users.
- `dotnet test`, `npm run check` and `npm run build` pass.
- New UI texts in both languages, new settings documented in the README.
- UI changes: a screenshot or two in the pull request.

## Screenshots for the README

`docs/screenshots/take.mjs` takes the README screenshots from a running development setup. It signs in by
adding a temporary session for the first admin to the local database, opens each page in Chromium, and
removes the session at the end. Every API answer is rewritten on the way: names of people, linked
accounts and devices become neutral ones ("Alex" …), secrets are masked, and the cache path becomes
`/cache`. Requests other than `GET` are blocked, so the run changes nothing.

```sh
# once: Playwright and its Chromium (not saved to package.json)
cd web && npm install --no-save playwright && npx playwright install chromium && cd ..

# with the dev server and the UI running (see above)
node docs/screenshots/take.mjs
```

It writes `docs/screenshots/<lang>/<shot>-<light|dark>.png` for English and German. Options are
environment variables, documented at the top of the script, for example `GS_ONLY=overview,phone`,
`GS_LANGS=en`, `GS_URL=http://localhost:8080` or `GS_CHROMIUM=/path/to/chrome`. The pictures show
whatever the local instance has, so run it against an instance with a filled cache and library. Look at
every picture before committing it.
