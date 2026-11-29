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

Gamestash takes over what LanCache has already downloaded, in place: every file of LanCache's cache is exactly
one 1 MiB piece in Gamestash's cache, so Gamestash only records where each one lies. Nothing is copied (there's
no room for a copy of 1.5 TB anyway) and nothing is downloaded again.

1. **Stop the LanCache container** (Docker tab → LanCache → Stop). Otherwise nginx keeps writing and deleting
   in the folder while Gamestash reads it. Don't remove it yet.
2. In Gamestash's template, set **LanCache cache** to LanCache's cache folder, the one that holds the
   two-character folders (`00` … `ff`) or a `cache` folder with them, for example `/mnt/cache/lancache/cache`.
   Use the direct pool path (`/mnt/cache/…`), not `/mnt/user/…`. The mode is **read-write**: once the
   takeover is done, Gamestash deletes old files there when the cache needs room. Apply; the container restarts.
3. *Account → LanCache übernehmen → Prüfen*: Gamestash reads every file and shows what it can take over per
   platform, and what it skips and why (unfinished downloads, damaged files). Nothing is changed. A warning
   about recently changed files means LanCache is still running.
4. *Übernehmen*: Gamestash indexes the files. It can be cancelled and continues where it stopped. PCs loading
   from the cache meanwhile come first.
5. Point the LanCache app at Gamestash (step 3) and remove the LanCache container.

Afterwards the folder belongs to Gamestash: **there is no way back to LanCache**, and LanCache must never run
on that folder again. Don't change the path in the template after the takeover either; Gamestash finds the
files only there. If the files belong to another user (LanCache ran with a different PUID), the check says so;
`chown -R nobody:users /mnt/cache/lancache/cache` in the Unraid terminal fixes it.
