# Security

## Reporting a vulnerability

Please **don't open a public issue** for security problems. Report them privately through GitHub:
*Security* tab of this repository → *Report a vulnerability*
([direct link](https://github.com/tg099/gamestash/security/advisories/new)).

Include what you found, how to reproduce it, the version (*Settings → About Gamestash*) and what an
attacker would need (for example: access to the LAN, a regular account, an admin account). You'll get an
answer within a week. Once a fix is released, the advisory is published, with credit if you want it.

## Supported versions

Fixes go into the newest release. Please check that a problem still exists there before reporting it.

## Scope

Gamestash is meant to run **inside a home network**, reachable only by devices you trust to some degree.
Reports are welcome about, for example:

- getting into the web UI or the API without valid credentials, or doing as a regular user what only an
  admin may do,
- reading or changing another user's data,
- getting at stored secrets: Steam and Epic sign-in tokens, notification tokens, the Technitium API token,
  the MQTT password, API keys,
- cross-site request forgery, cross-site scripting or similar through the web UI,
- making the cache serve manipulated content to other clients (cache poisoning),
- reading or writing files outside the data and cache folders,
- anything that lets a container escape its user or capabilities.

Out of scope, because they are how the design works:

- **Ports 80 and 443 forward requests for any host name.** Like LanCache, the cache is a proxy that the DNS
  sends traffic to, and HTTPS on port 443 is passed through by the name in the TLS handshake. Exposed to
  the internet, that is an open proxy, which is why it must never be.
- Anyone on the LAN can download through the cache and can see that a cache exists.
- Whoever can read the container log (or set `GAMESTASH_SETUP_CODE`) can create the first account, which
  becomes the administrator. Before that account exists, the web UI only offers that one step.
- The web UI speaks plain HTTP. Use a reverse proxy with HTTPS or a VPN if you need encryption.
- Attacks that need control over the DNS server or the network between Gamestash and the platforms' servers
  (game platforms deliver most content over plain HTTP and check it themselves).
- Denial of service from inside the LAN by flooding the server.

## Running it safely

- Give Gamestash an address on your LAN only. **Don't forward ports 80, 443 or 8080 from your router.**
- For access from outside, use a VPN (WireGuard, Tailscale) or a reverse proxy with HTTPS and its own
  authentication in front of port 8080. Gamestash trusts `X-Forwarded-For` and `X-Forwarded-Proto` only from
  private addresses and then marks its cookies secure.
- Create the admin account right after the first start with the setup code from the container log, and
  give other people member accounts. A locked-out admin can get a new start password with
  `docker exec gamestash dotnet Gamestash.dll reset-password <username>`.
- If you enable Prometheus metrics (`GAMESTASH_METRICS`), set `GAMESTASH_METRICS_TOKEN` unless port 8080 is
  reachable only by your monitoring.
- Keep `secret.key` (or `GAMESTASH_SECRET_KEY`) as private as the database: together they unlock the linked
  Steam and Epic accounts.

## How Gamestash protects what it stores

- User passwords: PBKDF2-SHA512 with 210,000 iterations and a random salt. New users and password resets get
  a start password that has to be changed at first sign-in.
- Sessions: random tokens in an `HttpOnly`, `SameSite=Lax` cookie; only a SHA-256 hash is stored. They end
  after 30 days without use, and changing a password ends all other sessions.
- Sign-in attempts are limited: 10 failures per address and 50 per account within 15 minutes.
- Changing requests need a custom header that browsers can't send cross-site without a CORS preflight,
  which the server never grants.
- Steam and Epic sign-in tokens are encrypted with AES-256-GCM. Steam passwords are never stored.
- Secrets in settings (notification tokens, the Technitium token, the MQTT password) are shown only masked
  in the UI after saving.
- API keys (for Home Assistant) can only read and switch game mode.
- The container runs as an unprivileged user (`99:100`). The only added capability is binding ports below
  1024, granted to the runtime binary.
