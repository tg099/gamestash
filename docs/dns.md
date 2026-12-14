# DNS setup

Like LanCache, Gamestash relies on DNS: the game download domains have to resolve to Gamestash's IP
address, everything else resolves as usual.

```
PC ──DNS──► DNS server ── "steam, epic, … = Gamestash" ──► PC ──HTTP──► Gamestash ──► internet
                                                                             └─► cache disk
```

The examples use `192.168.1.20` for Gamestash. Replace it with your container's address.

The web UI walks you through all of this: *Settings → Network and DNS → Set up DNS*. It detects your
DNS server, fills in Gamestash's address everywhere and can set up Technitium and AdGuard Home by
itself.

## Which setup

| Your DNS | How | Gamestash sets it up | Fail-safe |
|---|---|---|---|
| [Technitium DNS](#technitium) | LanCache app | yes, through its API | yes, with the Failover app |
| [Pi-hole](#pi-hole) | `/etc/dnsmasq.d/` | file to fetch | no |
| [AdGuard Home](#adguard-home) | `$dnsrewrite` rules | yes, through its API | no |
| [dnsmasq, OpenWrt](#dnsmasq-and-openwrt) | `address=` and `local=` | file or script to fetch | no |
| [Unbound, pfSense, OPNsense](#unbound-pfsense-opnsense) | redirect zones | file to fetch | no |
| [BIND, PowerDNS Recursor](#bind-and-powerdns) | RPZ zone | file to fetch | no |
| [lancache-dns container](#lancache-dns) | its own list | settings | no |
| [No DNS server of your own](#gamestash-as-dns-server) | Gamestash answers DNS | switch in the web UI | partly |

"Fail-safe" means: if Gamestash stops, the PCs download straight from the internet instead of not at
all. Without it, a stopped container stops every game download in your home until you start it again.

If you are switching from LanCache, keep your DNS setup and only change the cache address from LanCache's IP
to Gamestash's. Simplest of all: give Gamestash the IP LanCache had.

Whatever you use, the PCs have to ask that DNS server, usually because your router hands it out by DHCP.
A PC with its own DNS settings bypasses the cache.

## The files Gamestash serves

Gamestash renders the domain list for every DNS server and serves it on the web UI's port, without
sign-in (it only holds domain names and Gamestash's address):

| File | For |
|---|---|
| `http://192.168.1.20:8080/dns/dnsmasq.conf` | dnsmasq |
| `http://192.168.1.20:8080/dns/pihole.conf` | Pi-hole (same lines) |
| `http://192.168.1.20:8080/dns/openwrt.sh` | OpenWrt, a script that adds the entries through `uci` |
| `http://192.168.1.20:8080/dns/unbound.conf` | Unbound |
| `http://192.168.1.20:8080/dns/gamestash.rpz` | BIND, PowerDNS Recursor |
| `http://192.168.1.20:8080/dns/adguard.txt` | AdGuard Home, as a filter list |
| `http://192.168.1.20:8080/dns/technitium.json` | the LanCache app's settings |
| `http://192.168.1.20:8080/dns/lancache-dns.env` | the lancache-dns container |

The address in them is the one entered under *Set up DNS*. The domain list is
[uklans/cache-domains](https://github.com/uklans/cache-domains), which Gamestash refreshes once a week.
Every name on it is redirected together with its subdomains. For AAAA (IPv6) queries, all formats answer
with nothing, see [IPv6](#ipv6).

## Try it on one PC first

Before the whole home goes through Gamestash, point a single PC at it. On that PC, add a line to the hosts
file (`C:\Windows\System32\drivers\etc\hosts` on Windows, `/etc/hosts` on Linux):

```
192.168.1.20  lancache.steamcontent.com
```

Steam looks up that name to find a cache on the network and then sends its downloads there. Restart Steam,
start a download and watch the *Downloads* page in Gamestash. Remove the line afterwards.

## Technitium

**Automatically:** in *Set up DNS*, pick Technitium, enter its address (`http://<technitium>:5380`) and an
API token (Technitium: user menu → *Create API Token*), leave *Fail-safe* on and press *Set up*. Gamestash
installs the LanCache and Failover apps if they're missing and sets up everything below. Settings of yours
in the LanCache app (per-platform addresses, disabled platforms) stay as they are. Gamestash checks every
hour whether Gamestash's address changed and writes it again then.

**By hand:**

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

### Fail-safe with Technitium's Failover app

Technitium's Failover app checks Gamestash every few seconds. When Gamestash doesn't answer, the LanCache
app falls back to normal DNS and the PCs download straight from the internet.

1. *Apps → App Store*: install **Failover**.
2. *Apps → Failover → Config*: add a health check to the `healthChecks` list:
   ```json
   {
     "name": "gamestash",
     "type": "http",
     "interval": 15,
     "retries": 2,
     "timeout": 5,
     "url": "http://192.168.1.20/lancache-heartbeat"
   }
   ```
   `/lancache-heartbeat` answers `204` while Gamestash runs and its cache folder is there, `503` otherwise.
3. *Zones → Add Zone*: a primary zone only for this, for example `gamestash.internal`.
4. In that zone, *Add Record*: name `cache`, type **APP**, app **Failover**, class path **Failover.Address**,
   data:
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

## Pi-hole

Works on Pi-hole 5 and 6 through a dnsmasq config file. Since Pi-hole FTL 6.7.1, `misc.dnsmasq_lines` can
no longer be changed through the API or the web UI, so Gamestash does not set Pi-hole up automatically.

1. **Pi-hole 6 only:** allow loading files from `/etc/dnsmasq.d`:
   - Web UI: *Settings → All settings*, switch to *Expert* at the top right, enable `misc.etc_dnsmasq_d`
     under *Miscellaneous* and save.
   - Or CLI: `pihole-FTL --config misc.etc_dnsmasq_d true`
   - Or Docker/Unraid environment variable: `FTLCONF_misc_etc_dnsmasq_d=true`

   *(Pi-hole 5 already reads `/etc/dnsmasq.d` by default.)*
2. Save `pihole.conf` as `/etc/dnsmasq.d/05-gamestash.conf`, make sure the `pihole` user can read it
   (`chmod 644 /etc/dnsmasq.d/05-gamestash.conf`), and restart the DNS resolver in Pi-hole under
   *Settings → System → Restart DNS resolver*.
3. To fetch it from the shell or keep it current (for example weekly by cron):

   ```sh
   curl -fsSo /etc/dnsmasq.d/05-gamestash.conf http://192.168.1.20:8080/dns/pihole.conf && chmod 644 /etc/dnsmasq.d/05-gamestash.conf && systemctl restart pihole-FTL
   ```

   - **Pi-hole 5:** use `pihole restartdns` instead of `systemctl restart pihole-FTL`.
   - **Note:** `pihole reloaddns` in Pi-hole 6 does not re-read `*.conf` files; restart `pihole-FTL`, the
     container, or use *Restart DNS resolver* in the web UI.

**Docker and Unraid persistence:** mount `/etc/dnsmasq.d` as a volume (for example
`/mnt/user/appdata/pihole/dnsmasq.d:/etc/dnsmasq.d`) so `05-gamestash.conf` survives container updates, and
restart the container (`docker restart pihole`) or use *Restart DNS resolver* in the web UI after updating
the file. Alternatively, if you only mount `/etc/pihole`, save `pihole.conf` to `/etc/pihole/gamestash.conf`
(with `chmod 644`) and add a single `conf-file=/etc/pihole/gamestash.conf` entry once to `misc.dnsmasq_lines`
in `/etc/pihole/pihole.toml` (or via `FTLCONF_misc_dnsmasq_lines=conf-file=/etc/pihole/gamestash.conf`).

## AdGuard Home

**Automatically:** in *Set up DNS*, pick AdGuard Home, enter its address (`http://<adguard>:3000` or
whatever port its web UI uses), user and password, and press *Set up*. Gamestash writes its rules into
*Filters → Custom filtering rules* between `! gamestash begin` and `! gamestash end` and switches
filtering on if it was off (the rewrites are filtering rules).

**By hand:** *Filters → DNS blocklists → Add blocklist → Add a custom list* with the address
`http://192.168.1.20:8080/dns/adguard.txt`. AdGuard Home fetches the list itself and keeps it up to date.
Or paste the content of that file under *Filters → Custom filtering rules*.

## dnsmasq and OpenWrt

**dnsmasq:** save `dnsmasq.conf` as `/etc/dnsmasq.d/gamestash.conf` (the main config needs
`conf-dir=/etc/dnsmasq.d`) and restart dnsmasq. To keep it current, for example weekly by cron:

```sh
curl -fsSo /etc/dnsmasq.d/gamestash.conf http://192.168.1.20:8080/dns/dnsmasq.conf && systemctl restart dnsmasq
```

**OpenWrt:** run on the router over SSH:

```sh
wget -qO- http://192.168.1.20:8080/dns/openwrt.sh | sh
```

The script adds the entries to dnsmasq through `uci` (so they survive reboots), notes them in
`/etc/gamestash-dns.list` and restarts dnsmasq. Running it again replaces only its own entries.

## Unbound, pfSense, OPNsense

**Unbound:** save `unbound.conf` as `/etc/unbound/unbound.conf.d/gamestash.conf` (or `include:` it) and
reload Unbound. To keep it current:

```sh
curl -fsSo /etc/unbound/unbound.conf.d/gamestash.conf http://192.168.1.20:8080/dns/unbound.conf && unbound-control reload
```

**pfSense:** paste the content under *Services → DNS Resolver → Custom options*.
**OPNsense:** copy the file to `/usr/local/etc/unbound.opnsense.d/gamestash.conf` and restart Unbound under
*Services → Unbound DNS*.

## BIND and PowerDNS

Gamestash serves a response policy zone. Save it as `/etc/bind/gamestash.rpz` and add it to `named.conf`:

```
options {
  response-policy { zone "gamestash.rpz"; };
};
zone "gamestash.rpz" {
  type primary;
  file "/etc/bind/gamestash.rpz";
  allow-query { none; };
};
```

Then `rndc reload`. To keep it current:

```sh
curl -fsSo /etc/bind/gamestash.rpz http://192.168.1.20:8080/dns/gamestash.rpz && rndc reload gamestash.rpz
```

**PowerDNS Recursor:** `rpzFile("/etc/powerdns/gamestash.rpz")` in the Lua configuration.

## lancache-dns

The `lancachenet/lancache-dns` container fetches the domain list itself. Set `USE_GENERIC_CACHE=true` and
`LANCACHE_IP=192.168.1.20` on it and restart it.

## Gamestash as DNS server

For homes without a DNS server of their own, for example only an ISP router like a Fritzbox. Gamestash
then answers DNS on port 53 itself: the game download names with its own address, everything else it
forwards.

1. In *Set up DNS*, pick *No DNS server of my own* and switch on *Gamestash as DNS server*.
2. *Forward to*: best your router (for example `192.168.178.1`), so names of devices in your home network
   keep working. Empty means the upstream DNS (`GAMESTASH_UPSTREAM_DNS`).
3. In your router, enter Gamestash's address as the DNS server for the home network. Fritzbox: *Home
   Network → Network → Network Settings → IPv4 Settings → Local DNS server*.
4. If the router also hands out itself as DNS server over IPv6, some PCs keep asking it. Check the DNS
   settings in the router's IPv6 section.
5. PCs pick up the new DNS server with their next address from the router: reconnect them or run
   `ipconfig /renew`.

Keep in mind: while the container doesn't run, the PCs using it have no DNS at all, not only no cache. If
only the cache folder is missing (disk not mounted), Gamestash sends the game names to the internet by
itself. If the router forwards its own queries to Gamestash while Gamestash forwards to the router,
Gamestash refuses them and says so on the page: in the router, Gamestash belongs in the home network's DNS
setting, not in the internet connection's.

The port can be changed with `GAMESTASH_DNS_PORT` (default 53, `0` never listens). On Unraid with its own
address on `br0`, nothing else uses port 53 on that address.

## IPv6

If the DNS server answers the game names with Gamestash's IPv4 address but hands out the providers' real
IPv6 addresses for AAAA queries, PCs with IPv6 download straight from the internet and the cache stays
empty. dnsmasq (and with it Pi-hole) does exactly that with `address=/name/ip` alone: it forwards AAAA
queries for that name. A `local=/name/` line next to it stops that, which is why Gamestash's files have
one for every name. Unbound's redirect zones, RPZ and AdGuard's `$dnsrewrite` answer AAAA with nothing on
their own.

The DNS check in Gamestash asks for AAAA too and marks such names with *IPv6*.

## Check it from Gamestash

*Settings → Network and DNS* asks your DNS server directly for typical download domains of every
platform, over IPv4 and IPv6, and shows per platform whether the answer is Gamestash's address. With
Technitium, enter the name of the fail-safe record (`cache.gamestash.internal`) to have it checked too, and
with an API token it also reads the LanCache app's settings.

*Test from this PC* checks the PC you are sitting at: the browser loads
`http://lancache.steamcontent.com/…` the way Steam looks up that name. If the request reaches Gamestash,
the DNS on that PC is right. A browser with "Secure DNS" (DNS over HTTPS) switched on bypasses the home
network's DNS; the result then only applies to the browser, not to Steam.

## Troubleshooting

- **Requests fail with `508 Loop Detected`.** `GAMESTASH_UPSTREAM_DNS` points at the DNS that sends game
  domains to Gamestash. Gamestash must look up the real servers through a different DNS server, for example
  `1.1.1.1,9.9.9.9` or your router (if your router doesn't forward to the DNS that redirects).
- **The automatic setup can't reach the DNS server.** Gamestash connects from the container to the
  address you entered. On Unraid with `br0`, the container can't reach the Unraid host itself (see the
  next point); a DNS server running as a container on `br0` with its own address works.
- **The Docker host itself can't reach Gamestash.** That's a property of macvlan networks (`br0` on
  Unraid), not a fault. It matters when Technitium runs on the same machine in `host` or `bridge` mode. On
  Unraid, switch on *Settings → Docker → Host access to custom networks*; elsewhere, give the DNS server its
  own address on the same macvlan network or add a macvlan interface on the host.
- **The failover thinks Gamestash is down.** The DNS server has to reach port 80 of Gamestash. Try
  `curl -i http://192.168.1.20/lancache-heartbeat` from the machine running Technitium.
- **Gamestash's DNS says port 53 is taken.** Another DNS server listens on the same address, which happens
  when the container shares the host's network. Give Gamestash its own address (`br0`) or set
  `GAMESTASH_DNS_PORT`.
