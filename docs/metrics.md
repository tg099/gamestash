# Prometheus metrics

Gamestash can expose its numbers at `GET /metrics` on the web port (8080) in the Prometheus text format:
cache size, bytes served from the cache and from the internet, current speeds, the download queue, game
mode, linked accounts and the results of the last checks. Use it with Prometheus, VictoriaMetrics, Grafana
Agent/Alloy, Telegraf or anything else that reads that format.

## Switching it on

Metrics are **off by default**: they show what your home network downloads and when. Set these on the
container:

| Variable | Default | Meaning |
|---|---|---|
| `GAMESTASH_METRICS` | `false` | `true` serves `/metrics` on the web port |
| `GAMESTASH_METRICS_TOKEN` | *(empty)* | If set, scrapers have to send `Authorization: Bearer <token>` |

```sh
docker run … \
  -e GAMESTASH_METRICS=true \
  -e GAMESTASH_METRICS_TOKEN=$(openssl rand -hex 24) \
  ghcr.io/tg099/gamestash:latest
```

While metrics are off, `/metrics` answers `404` with a short hint. A missing or wrong token gets `401`.
Without a token anyone who can reach port 8080 can read the metrics; set one if that port is reachable
from outside your LAN or from guest devices.

Check it by hand:

```sh
curl -H "Authorization: Bearer $TOKEN" http://192.168.1.20:8080/metrics
```

## Scrape config

```yaml
scrape_configs:
  - job_name: gamestash
    scrape_interval: 30s
    authorization:
      credentials: "<your GAMESTASH_METRICS_TOKEN>"   # or credentials_file: /etc/prometheus/gamestash.token
    static_configs:
      - targets: ["192.168.1.20:8080"]
```

Behind a reverse proxy with HTTPS, add `scheme: https` and use the proxy's host name as the target.

Scrapes are cheap: live values come from memory, and numbers that need a pass over the cache index (stored
bytes and files per platform, speed check results) are refreshed at most once a minute. Any interval from
10 s up is fine.

## Metrics

All names start with `gamestash_`. Bytes are bytes, speeds are bytes per second, times are unix seconds.

### Instance

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_build_info` | gauge | `version` | Always 1; the version is in the label |
| `gamestash_start_time_seconds` | gauge | | When Gamestash started |
| `gamestash_update_available` | gauge | | 1 if a newer release is out (only with the update check on) |

### Cache and disk

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_cache_used_bytes` | gauge | | Bytes stored in the cache |
| `gamestash_cache_limit_bytes` | gauge | | How much the cache may hold (UI setting, `GAMESTASH_CACHE_MAX_GB`, or disk minus 5 %) |
| `gamestash_disk_size_bytes` | gauge | | Size of the file system the cache is on |
| `gamestash_disk_free_bytes` | gauge | | Free space on that file system |
| `gamestash_cache_service_bytes` | gauge | `service` | Bytes stored per platform (`steam`, `epicgames`, `blizzard`, …), refreshed every minute |
| `gamestash_cache_objects` | gauge | `service` | Files stored per platform, refreshed every minute |
| `gamestash_cache_slices` | gauge | `service` | 1 MiB slices stored per platform, refreshed every minute |

### Traffic

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_served_bytes_total` | counter | `service`, `source` | Bytes sent to PCs; `source` is `cache` (hit) or `internet` (miss). Downloads Gamestash makes on its own (prefill) are not counted here |
| `gamestash_client_bytes_per_second` | gauge | `source` | What PCs are receiving right now, from the cache and from the internet |
| `gamestash_internet_bytes_per_second` | gauge | | Download from the internet right now, prefill included |
| `gamestash_internet_line_bytes_per_second` | gauge | | Learned speed of your internet line (0 until measured) |
| `gamestash_active_downloads` | gauge | | Downloads by PCs running right now (one per PC, platform and depot) |

### Downloads (prefill) and game mode

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_prefill_jobs` | gauge | `state` | Open jobs: `waiting`, `running`, `paused` |
| `gamestash_prefill_remaining_bytes` | gauge | | Bytes the open, not paused jobs still need from the internet |
| `gamestash_prefill_status` | gauge | `status` | `running`, `starting`, `idle` or `paused`; the current one is 1 |
| `gamestash_prefill_paused` | gauge | `reason` | Why the engine waits: `game_mode`, `window` (time window), `live` (a PC is downloading), `offline`; the current one is 1 |
| `gamestash_prefill_bytes_per_second` | gauge | | Download speed of the engine right now |
| `gamestash_prefill_connections` | gauge | | Parallel connections of the engine right now |
| `gamestash_game_mode` | gauge | | 1 while game mode pauses downloads from the internet |
| `gamestash_game_mode_sources` | gauge | | How many sources hold game mode on (people, Steam, Home Assistant) |

### Accounts and integrations

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_steam_accounts` | gauge | `state` | Linked Steam accounts: `connected`, `connecting`, `offline`, `sign_in_again` |
| `gamestash_epic_accounts` | gauge | `state` | Linked Epic accounts: `ok`, `sign_in_again` |
| `gamestash_homeassistant_connected` | gauge | | 1 while connected to the MQTT broker for Home Assistant |

### Checks (Storage page)

These appear once the check has run at least once.

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `gamestash_integrity_last_run_timestamp_seconds` | gauge | | When the last integrity check finished |
| `gamestash_integrity_checked_slices` | gauge | | Slices it looked at |
| `gamestash_integrity_problems` | gauge | `kind` | What it found: `missing` and `wrong_size` (slices), `orphan` and `temp` (files) |
| `gamestash_speedcheck_last_run_timestamp_seconds` | gauge | | When a disk speed check last measured a group |
| `gamestash_speedcheck_groups` | gauge | | Groups (depots, hosts) with a result |
| `gamestash_speedcheck_slow_groups` | gauge | | Groups that came off the disk slower than the LAN needs (2.5 Gbit/s) |
| `gamestash_speedcheck_slowest_bytes_per_second` | gauge | | Read speed of the slowest group |

## Example queries

```promql
# hit rate over the last day, all platforms
sum(increase(gamestash_served_bytes_total{source="cache"}[1d]))
  / sum(increase(gamestash_served_bytes_total[1d]))

# bytes the cache saved your internet line, per platform, last 7 days
sum by (service) (increase(gamestash_served_bytes_total{source="cache"}[7d]))

# what PCs get right now, in Mbit/s
sum by (source) (gamestash_client_bytes_per_second) * 8 / 1e6

# how full the cache is (0–1)
gamestash_cache_used_bytes / gamestash_cache_limit_bytes

# version running
gamestash_build_info
```

## Alert ideas

```yaml
groups:
  - name: gamestash
    rules:
      - alert: GamestashDown
        expr: up{job="gamestash"} == 0
        for: 5m
      - alert: GamestashDiskAlmostFull
        expr: gamestash_disk_free_bytes / gamestash_disk_size_bytes < 0.05
        for: 30m
      - alert: GamestashSteamSignInNeeded
        expr: gamestash_steam_accounts{state="sign_in_again"} > 0
        for: 1h
      - alert: GamestashIntegrityProblems
        expr: sum(gamestash_integrity_problems{kind=~"missing|wrong_size"}) > 0
```

## Grafana hints

- **Stat** panels: `gamestash_cache_used_bytes` (unit *bytes (SI)*), the hit rate query above (unit
  *percent (0.0–1.0)*), `gamestash_game_mode` with value mappings 0 → *off*, 1 → *on*.
- **Time series**: `sum by (source) (rate(gamestash_served_bytes_total[$__rate_interval]))` with unit
  *bytes/sec (SI)*, stacked; `cache` vs `internet` shows at a glance how much the cache carries.
- **Bar gauge**: `gamestash_cache_service_bytes` by `service` shows which platform takes the space.
- **State timeline**: `gamestash_prefill_status == 1` with legend `{{status}}` shows when downloads ran
  and when they waited.

## Health endpoint

Unrelated to Prometheus but useful for monitoring: `GET /api/health` (no sign-in) answers

```json
{"status":"ok","version":"1.0.0","source":"https://github.com/tg099/gamestash",
 "checks":{"database":"ok","data_dir":"ok","cache_dir":"ok"}}
```

and `503` with `"status":"error"` when the database can't be read or the data or cache folder is missing
or not writable (`"missing"`, `"not_writable"`), for example when the cache disk is unmounted. Whether the
cache folder takes data is judged by the cache's own writes: a test file is written there only while storing
downloads fails, so the check doesn't keep an array disk awake. The Docker `HEALTHCHECK` uses it, so the
container then shows as *unhealthy*. Uptime Kuma and similar tools can poll
it as an HTTP(s) monitor.
