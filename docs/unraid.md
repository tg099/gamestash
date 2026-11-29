# Gamestash on Unraid with Technitium DNS

Gamestash replaces the LanCache Monolithic container. The LanCache app in Technitium
([ruifung/LANCache-TDNSApp](https://github.com/ruifung/LANCache-TDNSApp)) keeps doing the DNS part: it answers
the game download domains with Gamestash's address.

```
PC ──DNS──► Technitium + LanCache app ──"steam, epic, … = Gamestash"──► PC ──HTTP──► Gamestash ──► internet
                                                                                       └─► NVMe cache
```

## 1. Container

Apps tab → Gamestash, or add [`unraid/gamestash.xml`](../unraid/gamestash.xml) as a template.

| Field | Value |
|---|---|
| Network | `br0` (Gamestash needs its own IP: it answers on ports 80 and 443 like LanCache did) |
| Fixed IP | a free address, e.g. `192.168.1.20` |
| Cache | `/mnt/cache/gamestash`: directly on the NVMe pool. **Not** `/mnt/user/…`: Unraid's FUSE layer costs a lot of throughput |
| Data | `/mnt/user/appdata/gamestash` |
| Upstream DNS | `1.1.1.1,9.9.9.9` or your router. **Never** Technitium itself: it would answer with Gamestash's own address |

Open `http://192.168.1.20:8080` and create the admin account.

## 2. Try it on one PC first

Before the whole home goes through Gamestash, point a single PC at it. On that PC, add to the hosts file
(`C:\Windows\System32\drivers\etc\hosts`):

```
192.168.1.20  lancache.steamcontent.com
```

Steam sees the cache under that name and sends its downloads to Gamestash. Start a download and watch the
*Downloads* page. Remove the line afterwards.

## 3. Fail-safe: Technitium's Failover app

While the DNS points at Gamestash, a stopped or broken container would stop **every** game download in the
home. Technitium's Failover app prevents that: it checks Gamestash every few seconds, and when it doesn't
answer, the LanCache app falls back to normal DNS and the PCs download straight from the internet.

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
3. *Zones → Add Zone*: a primary zone only for this, e.g. `gamestash.internal`.
4. In that zone, *Add Record*: name `cache`, type **APP**, app **Failover**, class path **Address**, data:
   ```json
   {
     "primary": ["192.168.1.20"],
     "healthCheck": "gamestash",
     "allowTxtStatus": true
   }
   ```
   No `secondary`, no `serverDown`: when Gamestash is down the record has no answer, and that's the signal.
5. *Apps → LanCache → Config*: the cache target becomes that name, and the fallback is switched on:
   ```json
   "lanCacheEnabled": true,
   "globalCacheAddresses": ["cache.gamestash.internal"],
   "cacheAddresses": {},
   "fallbackOnCnameTargetNoAnswer": true,
   ```

Check it: `nslookup lancache.steamcontent.com <technitium-ip>` returns Gamestash's IP. Stop the container;
within about 30 seconds the same query returns Valve's real addresses. Start it again and it switches back.
`nslookup -type=TXT cache.gamestash.internal <technitium-ip>` shows the health status.

## 4. Switching over from LanCache

Gamestash can't read LanCache's cache yet (that's the next step). Until then, keep LanCache running and test
with one PC (step 2). When the import is ready: stop LanCache, give Gamestash the cache folder, import, then
point the LanCache app at Gamestash (step 3).
