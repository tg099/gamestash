# DNS setup

Gamestash doesn't answer DNS queries itself. Like LanCache, it relies on your DNS server to answer the game
download domains with Gamestash's IP address. Everything else resolves as usual.

```
PC ──DNS──► your DNS server ── "steam, epic, … = Gamestash" ──► PC ──HTTP──► Gamestash ──► internet
                                                                                  └─► cache disk
```

The examples use `192.168.1.20` for Gamestash. Replace it with your container's address.

## Which DNS server

Any DNS server that answers the domains on the [uklans/cache-domains](https://github.com/uklans/cache-domains)
list with Gamestash's address works, for example:

- **Technitium DNS** with the [LanCache app](https://github.com/ruifung/LANCache-TDNSApp). This is what
  Gamestash is tested with, and the only setup that supports the fail-safe below and the full DNS check
  in Gamestash (which can read the app's settings through Technitium's API).
- The `lancachenet/lancache-dns` container.
- Pi-hole, AdGuard Home, dnsmasq or Unbound with the configuration scripts from the cache-domains
  repository.

If you are switching from LanCache, keep your DNS setup and only change the cache address from LanCache's
IP to Gamestash's. Simplest of all: give Gamestash the IP LanCache had.

The PCs have to use that DNS server, usually because your router hands it out by DHCP. A PC with its own
DNS settings bypasses the cache.

## Try it on one PC first

Before the whole home goes through Gamestash, point a single PC at it. On that PC, add a line to the hosts
file (`C:\Windows\System32\drivers\etc\hosts` on Windows, `/etc/hosts` on Linux):

```
192.168.1.20  lancache.steamcontent.com
```

Steam looks up that name to find a cache on the network and then sends its downloads there. Restart Steam,
start a download and watch the *Downloads* page in Gamestash. Remove the line afterwards.

## Technitium with the LanCache app

1. In Technitium, *Apps → App Store*: install **LanCache**.
2. *Apps → LanCache → Config*: switch it on and set Gamestash as the cache address:
   ```json
   "lanCacheEnabled": true,
   "globalCacheAddresses": ["192.168.1.20"],
   "cacheAddresses": {},
   ```
   The rest of the config can stay as the app ships it. With the fail-safe below, the address becomes a
   name instead.
3. Check it: `nslookup lancache.steamcontent.com <technitium-ip>` returns `192.168.1.20`.

## Fail-safe with Technitium's Failover app

While the DNS points at Gamestash, a stopped or broken container stops **every** game download in your
home. Technitium's Failover app prevents that: it checks Gamestash every few seconds, and when Gamestash
doesn't answer, the LanCache app falls back to normal DNS and the PCs download straight from the internet.

1. *Apps → App Store*: install **Failover**.
2. *Apps → Failover → Config*: add a health check to the `healthChecks` list:
   ```json
   {
     "name": "gamestash",
     "type": "http",
     "interval": 15,
     "retries": 2,
     "timeout": 5,
     "url": "http://192.168.1.20/lancache-heartbeat",
     "emailAlert": "default",
     "webHook": "default"
   }
   ```
   `/lancache-heartbeat` answers `204` while Gamestash runs and its cache folder is there, `503` otherwise.
3. *Zones → Add Zone*: a primary zone only for this, for example `gamestash.internal`.
4. In that zone, *Add Record*: name `cache`, type **APP**, app **Failover**, class path **Address**, data:
   ```json
   {
     "primary": ["192.168.1.20"],
     "healthCheck": "gamestash",
     "allowTxtStatus": true
   }
   ```
   No `secondary` and no `serverDown`: when Gamestash is down, the record has no answer, and that is the
   signal for the LanCache app.
5. *Apps → LanCache → Config*: the cache address becomes that name, and the fallback is switched on:
   ```json
   "lanCacheEnabled": true,
   "globalCacheAddresses": ["cache.gamestash.internal"],
   "cacheAddresses": {},
   "fallbackOnCnameTargetNoAnswer": true,
   ```

Check it:

- `nslookup lancache.steamcontent.com <technitium-ip>` returns Gamestash's IP.
- Stop the container. Within about 30 seconds the same query returns Valve's real addresses. Start it again
  and it switches back.
- `nslookup -type=TXT cache.gamestash.internal <technitium-ip>` shows the health status.

## Check it from Gamestash

*Settings → Network and DNS* in Gamestash asks your DNS server directly for typical download domains of
every platform and shows, per platform, whether the answer is Gamestash's address. Enter the name of the
fail-safe record (`cache.gamestash.internal`) to have it checked too. With a Technitium API token (in Technitium:
user menu → *Create API Token*) it also reads the LanCache app's settings and points out
problems there. The token is stored on the server and never shown again in full.

## Troubleshooting

- **Requests fail with `508 Loop Detected`.** `GAMESTASH_UPSTREAM_DNS` points at the DNS that sends game
  domains to Gamestash. Gamestash must look up the real servers through a different DNS server, for example
  `1.1.1.1,9.9.9.9` or your router (if your router doesn't forward to Technitium).
- **The failover thinks Gamestash is down.** The DNS server has to reach port 80 of Gamestash. Try
  `curl -i http://192.168.1.20/lancache-heartbeat` from the machine running Technitium.
- **The Docker host itself can't reach Gamestash.** That's a property of macvlan networks (`br0` on
  Unraid), not a fault. It matters when Technitium runs on the same machine in `host` or `bridge` mode. On
  Unraid, switch on *Settings → Docker → Host access to custom networks*; elsewhere, give Technitium its
  own address on the same macvlan network or add a macvlan interface on the host.
