# Gamestash

Ein Spiele-Cache für dein Heimnetz. Gamestash läuft hinter einem LanCache-DNS (zum Beispiel der
LanCache-Erweiterung für Technitium DNS) und speichert jedes Spiel, das im Haus geladen wird. Der nächste PC
bekommt es dann mit LAN-Tempo statt über eine langsame Leitung.

> **Stand:** frühe Entwicklung. Diese Version enthält das Grundgerüst: Anmeldung, Benutzer, die
> Weboberfläche auf Deutsch und Englisch (hell und dunkel) und den Hinweis auf neue Versionen. Der Cache
> selbst kommt als Nächstes.

[English](README.md)

## Geplant

1. **Grundgerüst**: Docker-Image, Benutzer und Anmeldung, Weboberfläche ✅
2. **Cache-Proxy** für alle Plattformen, die LanCache kennt, HTTPS wird durchgereicht, Live-Dashboard, Ausfallsicherung für den DNS
3. **Import ohne Kopie** eines bestehenden LanCache-Caches
4. **Steam-Store**: Sprachen, Update-Erkennung, Zeitfenster, Drosselung nach Ping, Vorladen, Koffer-Modus
5. **Verwaltung**: pro Spiel löschen, alte Versionen aufräumen, Speicherlimit, Kontingent pro Nutzer
6. **Epic und Battle.net**, danach weitere
7. Benachrichtigungen, Home Assistant über MQTT, DNS-Prüfung über die Technitium-API, Jahresrückblick

## Starten

```sh
docker run -d --name gamestash -p 8080:8080 -v /mnt/user/appdata/gamestash:/data ghcr.io/tg099/gamestash:latest
```

Öffne `http://<server>:8080` und lege das erste Admin-Konto an. Für Unraid gibt es die Vorlage
[`unraid/gamestash.xml`](unraid/gamestash.xml).

| Variable | Standard | Bedeutung |
|---|---|---|
| `GAMESTASH_DATA_DIR` | `/data` | Datenbank und Einstellungen |
| `GAMESTASH_WEB_PORT` | `8080` | Port der Weboberfläche |
| `GAMESTASH_UPDATE_CHECK` | `true` | Zweimal am Tag bei GitHub nach einer neuen Version fragen |

## Entwicklung

Braucht das .NET 10 SDK und Node.js 22 oder neuer.

```sh
cd web && npm install && npm run build && cd ..
GAMESTASH_WEB_DIR=web/build dotnet run --project src/Gamestash   # http://localhost:8080
dotnet test                                                      # Server-Tests
cd web && npm run dev                                            # Oberfläche mit Hot Reload auf :5173, API über :8080
```
