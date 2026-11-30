# Gamestash

Ein Spiele-Cache für dein Heimnetz. Gamestash läuft hinter einem LanCache-DNS (zum Beispiel der
LanCache-Erweiterung für Technitium DNS) und speichert jedes Spiel, das im Haus geladen wird. Der nächste PC
bekommt es dann mit LAN-Tempo statt über eine langsame Leitung.

> **Stand:** frühe Entwicklung. Es funktionieren: der Cache für alle Plattformen der LanCache-Liste,
> das Durchreichen von HTTPS, die Live-Ansicht, die Statistik, Anmeldung und Benutzer, eine
> Ausfallsicherung über Technitium, die Übernahme eines LanCache-Caches ohne Kopie, die Bibliotheken von
> Steam, Epic und Battle.net mit Vorladen und Updates, die Speicherverwaltung, Benachrichtigungen und
> Home Assistant.

[English](README.md)

## Geplant

1. **Grundgerüst**: Docker-Image, Benutzer und Anmeldung, Weboberfläche ✅
2. **Cache-Proxy** für alle Plattformen, die LanCache kennt, HTTPS wird durchgereicht, Live-Dashboard, Ausfallsicherung über Technitium-Failover ✅
3. **Import ohne Kopie** eines bestehenden LanCache-Caches ✅
4. **Steam-Store**: Sprachen, Update-Erkennung, Zeitfenster, Drosselung nach Ping, Vorladen ✅; ein Spiel oder die ganze Steam-Bibliothek von einem PC übernehmen, auf dem sie installiert ist (neu, zuerst mit einem kleinen Spiel ausprobieren) ✅
5. **Verwaltung**: pro Spiel löschen, alte Versionen räumt Gamestash selbst weg (täglich und nach jedem Update; was ein PC in den letzten drei Tagen geladen hat, bleibt), Speicherlimit, Kontingent pro Nutzer ✅
6. **Epic und Battle.net** ✅ (Epic: verknüpfte Konten, optionale Teile; Battle.net: Spiele von Hand gewählt, Sprachen, nur die Archiv-Ausschnitte, die ein Client liest), danach weitere
7. Benachrichtigungen, Home Assistant über MQTT, DNS-Prüfung über die Technitium-API, Jahresrückblick ✅

## Starten

Gamestash braucht wie LanCache eine eigene IP-Adresse im Heimnetz, weil es auf Port 80 und 443 antwortet.
Für Unraid gibt es die Vorlage [`unraid/gamestash.xml`](unraid/gamestash.xml): Netzwerk `br0`, eine feste
IP und den Cache-Ordner direkt auf dem NVMe-Pool (`/mnt/cache/gamestash`, nicht `/mnt/user/…`).

```sh
docker run -d --name gamestash --network br0 --ip 192.168.1.20 \
  -v /mnt/cache/gamestash:/cache -v /mnt/user/appdata/gamestash:/data \
  -e GAMESTASH_UPSTREAM_DNS=1.1.1.1,9.9.9.9 ghcr.io/tg099/gamestash:latest
```

Danach zeigt dein LanCache-DNS auf diese IP (im Technitium: die LanCache-Erweiterung, mit der Ausfallsicherung
aus [docs/unraid.md](docs/unraid.md)). Unter
`http://<ip>:8080` legst du das erste Admin-Konto an.

| Variable | Standard | Bedeutung |
|---|---|---|
| `GAMESTASH_CACHE_DIR` | `/cache` | Wo die Spiele liegen |
| `GAMESTASH_CACHE_MAX_GB` | ganze Platte − 5 % | Größenlimit; die am längsten ungenutzten Downloads machen Platz |
| `GAMESTASH_UPSTREAM_DNS` | `1.1.1.1,9.9.9.9` | DNS für die echten Server; nie der LanCache-DNS |
| `GAMESTASH_DATA_DIR` | `/data` | Datenbank und Einstellungen |
| `GAMESTASH_WEB_PORT` | `8080` | Port der Weboberfläche |
| `GAMESTASH_CACHE_PORT` | `80` | Port des Caches |
| `GAMESTASH_HTTPS_PORT` | `443` | HTTPS durchreichen (`0` schaltet es ab) |
| `GAMESTASH_UPDATE_CHECK` | `true` | Zweimal am Tag bei GitHub nach einer neuen Version fragen |

## Entwicklung

Braucht das .NET 10 SDK und Node.js 22 oder neuer.

```sh
cd web && npm install && npm run build && cd ..
GAMESTASH_WEB_DIR=web/build GAMESTASH_CACHE_DIR=data/cache GAMESTASH_CACHE_PORT=8081 GAMESTASH_HTTPS_PORT=8443 \
  dotnet run --project src/Gamestash                             # UI :8080, cache :8081
dotnet test                                                      # Server-Tests
cd web && npm run dev                                            # Oberfläche mit Hot Reload auf :5173, API über :8080
```

## Lizenz

[PolyForm Strict License 1.0.0](LICENSE) mit zusätzlichen Erlaubnissen. Kurz gesagt:

- Du darfst Gamestash kostenlos für dich nutzen und kostenlos für Freunde und Familie bereitstellen.
- Keine kommerzielle Nutzung, kein Verkauf (auch nicht des Zugangs), keine Weitergabe und keine eigenen, geänderten Versionen oder Forks.
- Änderungen sind nur erlaubt, um sie hier als Pull Request vorzuschlagen.
