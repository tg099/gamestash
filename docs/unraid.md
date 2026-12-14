# Gamestash on Unraid

Gamestash replaces the LanCache container. Your DNS (for example Technitium with its LanCache app) keeps
doing the DNS part: it answers the game download domains with Gamestash's address.

```
PC ──DNS──► Technitium + LanCache app ── "steam, epic, … = Gamestash" ──► PC ──HTTP──► Gamestash ──► internet
                                                                                          └─► NVMe cache
```

## 1. Container

*Apps* tab → search for **Gamestash** → *Install*.

Not in the Apps tab yet? *Settings → Docker* (Advanced View) → *Template repositories* → add
`https://github.com/tg099/unraid-templates` → *Apply*, then *Docker → Add Container → Template: Gamestash*.
The template itself is
[templates/gamestash.xml in tg099/unraid-templates](https://github.com/tg099/unraid-templates/blob/main/templates/gamestash.xml).

| Field | Value |
|---|---|
| Network Type | `br0` (or another custom network with its own IP). Gamestash answers on ports 80 and 443, like LanCache did. |
| Fixed IP address | A free address, for example `192.168.1.20`. If you replace LanCache, use LanCache's address and the DNS needs no change. |
| Cache | `/mnt/cache/gamestash`: directly on a pool, ideally NVMe. **Not** `/mnt/user/…`: Unraid's user share layer (FUSE) costs a lot of throughput. |
| Data | `/mnt/user/appdata/gamestash` |
| Upstream DNS | `1.1.1.1,9.9.9.9` or your router. **Never** the DNS that points the game domains at Gamestash: requests would loop back. |
| Time zone | Your time zone, for example `Europe/Berlin`. The download schedule uses it. |
| Cache size (GB) | Empty uses the whole disk minus 5 %. Can also be set later in the UI. |

Advanced fields (*Show more settings*): the LanCache folder for an import, the update check, a fixed
encryption key for linked accounts, the language of notifications, a preset setup code, and Prometheus
metrics. Each has a description in the template; the
[README](../README.md#configuration) lists them all.

Apply, then look at the container's log (the *Logs* icon on the *Docker* tab): as long as there is no
account, Gamestash prints a one-time setup code there. Open `http://192.168.1.20:8080`, enter the code and
create the admin account.

The container runs as `nobody:users` (99:100), Unraid's default, so files in appdata stay editable from
shares. If it stops at once with a log line saying a folder is not writable, fix the folder's owner in the
Unraid terminal: `chown -R nobody:users /mnt/cache/gamestash /mnt/user/appdata/gamestash`.

## 2. DNS

Point your DNS at Gamestash and try it on one PC first. In the web UI, *Settings → Network and DNS → Set up
DNS* detects your DNS server and shows the steps; with Technitium or AdGuard Home (also as
containers on Unraid) Gamestash writes the entries itself, and for Pi-hole and others it serves ready-made
configs. Without a DNS server of your own, Gamestash can
answer DNS itself on its `br0` address. [DNS setup](dns.md) covers every setup by hand.

If the DNS server runs on the same Unraid server in `host` or `bridge` mode and has to reach Gamestash (for
the fail-safe below), or Gamestash has to reach it (for the automatic setup), switch on *Settings → Docker → Host access to custom networks* (Docker must be stopped
to change it).

## 3. Fail-safe

While the DNS points at Gamestash, a stopped container (an update, a reboot, a missing pool) would stop
every game download in the home. With Technitium's Failover app, PCs download directly from the internet
within about 30 seconds instead. Setup: [DNS setup → Fail-safe](dns.md#fail-safe-with-technitiums-failover-app).

## 4. Switching over from LanCache

Gamestash can import LanCache's cache folder in place, without copying or downloading anything again:
[Switching from LanCache](lancache-import.md). In the template, that's the **LanCache cache** field
(advanced).

## Updates

The *Docker* tab shows when a new image is available; *Apply Update* pulls it and restarts the container.
Admins also see a note in the Gamestash UI when a new version is out. The `latest` tag follows stable
releases; change the repository to `ghcr.io/tg099/gamestash:testing` to get every change as soon as it is
made, release candidates included.

## Backup

Back up `/mnt/user/appdata/gamestash` (the Appdata Backup plugin does this). It holds the database and
`secret.key`; without the key, linked Steam and Epic accounts have to be signed in again. The cache folder
doesn't need a backup.
