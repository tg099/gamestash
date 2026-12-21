# Gamestash

Gamestash ist ein selbst gehosteter Spiele-Cache fürs Heimnetz: Jedes Spiel, jedes Update und jeder Patch,
den ein PC lädt, bleibt auf deinem Server, und der nächste PC bekommt es mit LAN-Tempo statt über die
Internetleitung.

Es ersetzt [LanCache](https://lancache.net) direkt und bringt dazu eine Weboberfläche, die
Spielebibliotheken von Steam, Epic, Ubisoft Connect, Battle.net und Riot, Spiele, die geladen und aktuell
gehalten werden, bevor jemand danach fragt, und Werkzeuge, um den Speicher zu verwalten.

[English](README.md) · [Unraid-Anleitung](docs/unraid.md) · [DNS einrichten](docs/dns.md) ·
[Umstieg von LanCache](docs/lancache-import.md) · [Änderungen](CHANGELOG.md)
(die Anleitungen sind auf Englisch)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/de/overview-dark.png">
  <img alt="Die Übersicht von Gamestash" src="docs/screenshots/de/overview-light.png">
</picture>

## Warum Gamestash

LanCache macht eine Sache gut: Es speichert, was PCs herunterladen. Alles andere bleibt dir überlassen.
Gamestash behält diesen Kern, mit derselben DNS-Einrichtung und demselben Cache-Aufbau, und baut darauf auf:

- **Es kennt deine Spiele.** Steam-, Epic- und Ubisoft-Connect-Konten verknüpfen, Battle.net- und
  Riot-Spiele auswählen, und Gamestash zeigt zu jedem Spiel, wie viel davon im Cache liegt, welche Version
  und was ein Update kosten würde.
- **Es lädt, bevor jemand fragt.** Neu gekaufte und vorbestellte Spiele und Updates werden nachts geladen,
  nach einem Zeitplan, den du festlegst. Wenn jemand spielen will, liegen sie schon auf dem Server.
- **Es hält sich zurück.** Downloads bremsen, wenn jemand anderes die Leitung braucht, und pausieren ganz,
  während gespielt wird (Spielmodus: in der App, über Home Assistant oder automatisch über Steam).
- **Es räumt hinter sich auf.** Alte Spielversionen verschwinden von selbst, dazu kommen eine
  maximale Größe für den Cache, eine Ansicht pro Spiel und Prüfungen, ob Index und Platte übereinstimmen.
- **Der Umstieg fängt nicht bei null an.** Ein vorhandener LanCache-Cache wird an Ort und Stelle
  übernommen, ohne Kopie und ohne neuen Download. Spiele, die auf einem PC installiert sind, lassen sich von
  dort in den Cache kopieren, statt sie aus dem Internet zu laden.

## Funktionen

**Cache**
- Transparenter HTTP-Cache für jede Plattform auf der Liste [cache-domains](https://github.com/uklans/cache-domains):
  Steam, Epic Games, Battle.net, EA/Origin, Ubisoft, Riot, Xbox und Windows Update, Nintendo, PlayStation,
  Rockstar, Wargaming und mehr. Die Liste wird wöchentlich aktualisiert.
- HTTPS-Verbindungen zu diesen Domains werden unverändert durchgereicht (SNI), wie bei LanCaches sniproxy.
- Live-Ansicht, was jeder PC gerade lädt, aus dem Cache und aus dem Internet, mit Gerätenamen.
- Hosts, die nicht auf der Liste stehen, werden angezeigt und lassen sich auf Wunsch im Cache speichern.
- Statistik: was aus dem Cache kam, gesparte Wartezeit, ein Jahresrückblick.

**Bibliotheken und automatische Downloads**
- Steam: Konten per QR-Code oder Passwort mit Steam Guard verknüpfen (gespeichert wird nur ein
  verschlüsselter Anmeldeschlüssel). Ganze Bibliothek mit Cache-Stand pro Spiel, Sprachen,
  Betriebssystemen, DLC und Beta-Zweigen.
- Epic Games: Konten verknüpfen, Bibliothek, Sprachen (wo die Sprachpakete bekannt sind) und optionale
  Teile pro Spiel.
- Ubisoft Connect: Konten verknüpfen (auch mit Bestätigung in zwei Schritten), Bibliothek, Sprachen und
  optionale Inhalte pro Spiel; DLC-Inhalte nur, wenn ein Konto sie besitzt.
- Battle.net: kein Konto nötig; alle Battle.net-Spiele stehen in der Bibliothek, weitere per Produktcode.
  Geladen werden nur die Teile von Blizzards Archiven, die ein Client wirklich liest.
- Riot: kein Konto nötig; League of Legends, VALORANT, Teamfight Tactics, 2XKO und Legends of Runeterra
  für Windows (Region EUW) in den gewählten Sprachen, immer auf dem neuesten Stand.
- Spiele aktuell halten: jedes Update automatisch, nur für kürzlich gespielte Spiele, nach Nachfrage oder
  nie.
- Neu gekaufte Spiele lassen sich sofort laden, vorbestellte schon vor dem Erscheinen.
- Alle im Haushalt können Spiele anfragen; ein Admin gibt sie frei, oder Anfragen werden automatisch
  freigegeben, solange der Platz pro Person reicht.
- Die Steam-Downloadserver werden täglich gemessen, der schnellste wird benutzt.

**Downloads**
- Eine Warteschlange für alle Plattformen, sortiert nach Spielgewohnheiten: Was heute wahrscheinlich gespielt
  wird (zuletzt, oft oder meist an diesem Wochentag), kommt zuerst. Per Ziehen lässt sich ein Download festlegen.
- Ein Zeitplan mit Zeitfenstern pro Wochentag: volle Geschwindigkeit, auf einen Wert begrenzt oder keine
  Downloads.
  Ein Zeitfenster kann nur für Updates oder neue Spiele und nur für einzelne Plattformen gelten. Dazu auf
  Wunsch ein Tageslimit in GB.
- Vorrang für neu gekaufte Spiele, freigegebene Anfragen, von Hand gestartete Downloads, Vorab-Downloads
  oder Updates kürzlich gespielter Spiele: Sie umgehen Zeitplan und Limits.
- „PCs haben Vorrang“: Die eigenen Downloads von Gamestash warten, solange ein PC aus dem Internet lädt.
- Leitung teilen: Gamestash beobachtet die Antwortzeit der Leitung und bremst, wenn jemand anderes
  Bandbreite braucht.
- Der Spielmodus pausiert die eigenen Downloads von Gamestash, solange jemand spielt: per Schalter in der App, über Home Assistant
  oder automatisch, während ein verknüpftes Steam-Konto im Spiel ist.
- Spiele von einem PC kopieren, auf dem sie installiert sind: Der Browser liest den Ordner `steamapps` und
  schickt nur, was fehlt; der Server baut daraus Steams Datenblöcke.

**Speicher**
- Maximale Größe; ist sie erreicht, macht Platz, was am längsten ungenutzt ist.
- Ansicht pro Plattform und pro Spiel, einzelne Spiele oder Steam-Depots löschen, Aufräumvorschläge.
- Alte Versionen werden täglich und nach jedem Update weggeräumt. Was ein PC in den letzten drei Tagen
  geladen hat, bleibt.
- Prüfung auf Vollständigkeit (Index gegen Platte) und Messung der Lesegeschwindigkeit der Cache-Platte.
- Übernahme eines vorhandenen LanCache-Caches ohne Kopie.

**Drumherum**
- Benachrichtigungen über ntfy, Gotify, Discord und Telegram (fertige Downloads, Updates im Cache, voller Cache,
  Anfragen, abgeschlossene Importe, neue Gamestash-Versionen, Probleme). Lege in Gotify unter **Apps**
  eine Anwendung an. Gib unter **Einstellungen → Benachrichtigungen** ihr Token und die Serveradresse
  ohne `/message` ein.
- Home Assistant über MQTT mit Auto-Discovery: Cache-Größe, Verkehr von heute, Geschwindigkeiten, laufende
  Downloads, verfügbares Update und ein Schalter für den Spielmodus.
- DNS einrichten für Technitium, Pi-hole, AdGuard Home, dnsmasq, OpenWrt, Unbound (pfSense, OPNsense), BIND,
  PowerDNS und lancache-dns: fertige Einträge zum Kopieren oder Abholen, bei Technitium und AdGuard Home
  trägt Gamestash sie selbst ein und hält sie aktuell. Ohne eigenen DNS-Server beantwortet
  Gamestash DNS selbst.
- DNS-Prüfung: fragt deinen DNS-Server nach den Domains jeder Plattform, über IPv4 und IPv6, zeigt, was nicht
  auf Gamestash zeigt, prüft den Ausfall-Eintrag, liest die Einstellungen der LanCache-App in Technitium und
  testet den PC, an dem du sitzt.
- Optionaler Prometheus-Endpunkt für Metriken.
- Mehrere Benutzer mit den Rollen Admin und Mitglied, Startpasswörtern und Sitzungen, die nach 30 Tagen ohne
  Nutzung enden.
- Oberfläche auf Deutsch und Englisch, hell und dunkel, Akzentfarben und über 140 Themes.
- Läuft auf dem Handy und lässt sich auf dem Home-Bildschirm installieren.
- Sagt Admins Bescheid, wenn eine neue Version erschienen ist.

## Bilder

| Spiele | Einstellungen |
|---|---|
| ![Steam-Bibliothek mit Cache-Stand pro Spiel](docs/screenshots/de/games-light.png) | ![Einstellungen für die Internetleitung: Zeitplan und Leitung teilen](docs/screenshots/de/settings-light.png) |

<p align="center"><img alt="Gamestash auf dem Handy" src="docs/screenshots/de/phone-light.png" width="300"></p>

## Voraussetzungen

- Ein Linux-Rechner, der Container ausführt und immer läuft: ein Unraid-Server, ein NAS, ein Mini-PC.
  Images gibt es für `amd64` und `arm64`.
- Eine Platte für den Cache. Eine SSD oder NVMe ist sehr zu empfehlen: Ein gecachtes Spiel muss schneller
  von der Platte kommen, als das LAN es transportieren kann.
- Eine eigene IP-Adresse im LAN, denn Gamestash antwortet auf den Ports 80 und 443 (wie LanCache).
- Ein DNS-Server, der die Download-Domains der Spiele an diese Adresse schickt: Technitium, Pi-hole,
  AdGuard Home, dnsmasq, Unbound, BIND oder alles andere, das Domains umleiten kann. Ohne eigenen DNS-Server
  beantwortet Gamestash DNS selbst. Siehe [DNS einrichten](docs/dns.md).

## Schnellstart

### Unraid

Im Tab *Apps* nach **Gamestash** suchen → *Install*, dann der
[Unraid-Anleitung](docs/unraid.md) folgen. Kurz: Netzwerk `br0` mit fester IP, den Cache-Ordner direkt auf
einen Pool legen (`/mnt/cache/gamestash`, nicht `/mnt/user/…`), App-Daten nach `/mnt/user/appdata/gamestash`.

### Docker Compose

[`docker-compose.example.yml`](docker-compose.example.yml) nach `docker-compose.yml` kopieren, die mit
`change` markierten Zeilen anpassen, dann:

```sh
docker compose up -d
```

Das Beispiel gibt dem Container über ein `macvlan`-Netz eine eigene Adresse im LAN. Wenn auf dem Rechner
sonst nichts die Ports 80 und 443 belegt, geht auch `network_mode: host`; das Beispiel zeigt beides.

### docker run

```sh
docker network create -d macvlan -o parent=eth0 \
  --subnet 192.168.1.0/24 --gateway 192.168.1.1 lan

docker run -d --name gamestash --restart unless-stopped \
  --network lan --ip 192.168.1.20 \
  -e TZ=Europe/Berlin \
  -e GAMESTASH_UPSTREAM_DNS=1.1.1.1,9.9.9.9 \
  -v /srv/gamestash/cache:/cache \
  -v /srv/gamestash/data:/data \
  ghcr.io/tg099/gamestash:latest
```

Der Container läuft als Benutzer `99` und Gruppe `100` (Unraids `nobody:users`). Außerhalb von Unraid
entweder die beiden Ordner diesem Benutzer geben (`sudo chown -R 99:100 /srv/gamestash`) oder den Container
als Besitzer der Ordner starten, mit `--user 1000:1000`.

### Erster Start

1. Ins Log des Containers schauen. Solange es kein Konto gibt, schreibt Gamestash dort einen einmaligen
   Einrichtungscode hinein:

   ```
   No account yet. Open the web UI on port 8080 and create the first account with this setup code: 9XHR-P3SB
   ```

   Der Code ist bei jedem Start neu und liegt nur im Arbeitsspeicher. Wer ihn selbst festlegen will, setzt
   `GAMESTASH_SETUP_CODE`.
2. `http://<gamestash-ip>:8080` öffnen, den Code eingeben und das erste Konto anlegen. Es wird Admin und
   kann alle anderen im Haushalt hinzufügen.
3. Den DNS auf Gamestash zeigen lassen (siehe unten). Die Übersicht zeigt eine Liste mit den restlichen
   Schritten, darunter den optionalen Umstieg von LanCache.

## DNS einrichten

Dein DNS-Server muss die Download-Domains der Spiele (Steams `lancache.steamcontent.com`, die von Epic,
Blizzards CDNs …) mit der IP von Gamestash beantworten, genau wie für LanCache. Läuft LanCache schon, reicht
es, dessen Zieladresse auf Gamestash zu ändern.

*Einstellungen → Netzwerk und DNS → DNS einrichten* erkennt deinen DNS-Server und zeigt die Schritte dafür:

- **Technitium, AdGuard Home:** Gamestash trägt die Einträge über deren API ein und hält sie
  aktuell. Bei Technitium richtet es auch die Ausfallsicherung mit der Failover-App ein, damit das Haus nach
  etwa 30 Sekunden direkt aus dem Internet lädt, wenn Gamestash ausfällt.
- **Pi-hole, dnsmasq, OpenWrt, Unbound, pfSense, OPNsense, BIND, PowerDNS, lancache-dns:** fertige Einträge zum
  Kopieren, auch unter `http://<gamestash>:8080/dns/…` für einen Cron-Job oder AdGuards Filterlisten.
- **Kein eigener DNS-Server** (nur der Router vom Anbieter): Gamestash beantwortet DNS auf Port 53 selbst und
  leitet alles weiter, was kein Spiele-Download ist.

[docs/dns.md](docs/dns.md) beschreibt jede Variante von Hand und warum IPv6 Aufmerksamkeit braucht.

Erst an einem PC ausprobieren: in dessen hosts-Datei `<gamestash-ip> lancache.steamcontent.com` eintragen.

## Konfiguration

Das meiste stellst du in der Weboberfläche ein. Der Container wird über Umgebungsvariablen eingerichtet:

| Variable | Standard | Bedeutung |
|---|---|---|
| `GAMESTASH_UPSTREAM_DNS` | `1.1.1.1,9.9.9.9` | DNS-Server, über die Gamestash die echten Downloadserver findet. **Nie** dein LanCache-DNS, sonst landen die Anfragen wieder bei Gamestash. IP-Adressen (wahlweise mit `:Port`), mit Komma getrennt; alles andere wird mit einer Warnung im Log übergangen. |
| `TZ` | `UTC` | Zeitzone für den Zeitplan der Downloads, z. B. `Europe/Berlin`. |
| `GAMESTASH_CACHE_MAX_GB` | ganze Platte minus 5 % | Maximale Größe des Caches in GB. Ein Wert in der Oberfläche (*Einstellungen → Speicher*) hat Vorrang. |
| `GAMESTASH_CACHE_DIR` | `/cache` | Wo die gecachten Daten im Container liegen. |
| `GAMESTASH_DATA_DIR` | `/data` | Datenbank, Einstellungen, Schlüssel, Manifeste. |
| `GAMESTASH_IMPORT_DIR` | *(leer)* | Ordner, in dem ein alter LanCache-Cache eingebunden ist, um ihn zu übernehmen. Siehe [Umstieg von LanCache](docs/lancache-import.md). |
| `GAMESTASH_SECRET_KEY` | *(leer)* | Schlüssel für die Anmeldeschlüssel von Steam und Epic. Beliebiger Text oder 32 Byte in Base64. Leer: Ein zufälliger Schlüssel wird als `secret.key` im Datenordner angelegt. |
| `GAMESTASH_WEB_PORT` | `8080` | Port der Weboberfläche und der API. |
| `GAMESTASH_CACHE_PORT` | `80` | Port des Caches. Clients verbinden sich immer auf 80, also nur hinter einer Portweiterleitung ändern. `0` schaltet den Cache ab. |
| `GAMESTASH_HTTPS_PORT` | `443` | HTTPS-Durchreichung. `0` schaltet sie ab (Launcher, die auf gecachten Domains HTTPS nutzen, scheitern dann). |
| `GAMESTASH_DNS_PORT` | `53` | Port des eigenen DNS-Servers von Gamestash. Er lauscht nur, solange er in der Weboberfläche eingeschaltet ist. `0` lauscht nie. |
| `GAMESTASH_UPDATE_CHECK` | `true` | Zweimal am Tag bei GitHub fragen, ob eine neue Version da ist, und es Admins anzeigen. `false` schaltet das ab. |
| `GAMESTASH_METRICS` | `false` | `true` liefert Prometheus-Metriken unter `/metrics` auf dem Web-Port. Siehe [docs/metrics.md](docs/metrics.md). |
| `GAMESTASH_METRICS_TOKEN` | *(leer)* | Wenn gesetzt, müssen Abfragen `Authorization: Bearer <token>` mitschicken. |
| `GAMESTASH_LANGUAGE` | *(leer)* | `de` oder `en`: Sprache der Benachrichtigungen und der Namen in Home Assistant. Admins können sie auch unter *Einstellungen → Benachrichtigungen* wählen, das hat Vorrang. Leer: die Sprache der Oberfläche des ersten Admins; steht die auf „Wie System“, Deutsch bei deutschsprachigen Zeitzonen (`TZ`), sonst Englisch. |
| `GAMESTASH_SETUP_CODE` | *(leer)* | Legt den einmaligen Einrichtungscode für das erste Konto fest. Leer: Bei jedem Start steht ein zufälliger Code im Log des Containers, bis es ein Konto gibt. |

Vom Image gesetzt und normalerweise nicht anzufassen: `GAMESTASH_WEB_DIR` (die gebaute Oberfläche),
`GAMESTASH_VERSION` (in der Oberfläche angezeigt) und `GAMESTASH_UPDATE_REPO` (das GitHub-Repository für die
Versionsprüfung, `tg099/gamestash`). Die üblichen ASP.NET-Core-Einstellungen gehen auch, zum Beispiel
`Logging__LogLevel__Default=Debug` für ausführlichere Logs.

Beim Start schreibt Gamestash eine Zeile mit den wirksamen Einstellungen ins Log (Cache-Grenze, Ports,
Upstream-DNS, Metriken, Herkunft des Schlüssels, Benutzer). Dort zuerst nachsehen, wenn sich etwas
unerwartet verhält.

### Ports

| Port | Wofür |
|---|---|
| `53/udp`, `53/tcp` | Nur solange *Gamestash als DNS-Server* in der Weboberfläche eingeschaltet ist. |
| `80/tcp` | Der Cache. Dein DNS schickt die Spiele-Downloads hierher. Beantwortet auch `/lancache-heartbeat` (`204`, solange der Cache benutzbar ist, `503`, wenn der Cache-Ordner fehlt) für die Ausfallsicherung. |
| `443/tcp` | HTTPS-Durchreichung für dieselben Domains. Nichts wird entschlüsselt oder gespeichert. |
| `8080/tcp` | Weboberfläche, API, `/api/health` und, falls eingeschaltet, `/metrics`. |

### Ordner

| Pfad | Inhalt | Größe |
|---|---|---|
| `/cache` | Die gecachten Daten in Stücken zu 1 MiB. | so groß du willst; das ist der Cache |
| `/data` | `gamestash.db` (SQLite), `secret.key`, geladene Manifeste, die cache-domains-Liste. | klein, meist deutlich unter 1 GB |
| `/lancache` | Optional: ein alter LanCache-Cache zum Übernehmen. Nach der Übernahme gehört er Gamestash. | |

## Aktualisieren

Versionen erscheinen als Images in der GitHub Container Registry:

| Tag | Was |
|---|---|
| `latest` | die neueste stabile Version |
| `0.2`, `0.2.0` | eine Versionsreihe oder eine genaue Version |
| `testing` | der neueste Stand: jede Änderung auf `main`, Vorabversionen und Versionen |

Auf Unraid im Docker-Tab *Nach Updates suchen*. Mit Compose: `docker compose pull && docker compose up -d`.
Die Datenbank wird beim Start automatisch umgestellt. Danach zu einer älteren Version zurückzugehen, wird
nicht unterstützt, also vor dem Update `/data` sichern.

## Sicherung

Den **Datenordner** sichern. Er ist klein und enthält alles, was sich nicht neu laden lässt:

- `gamestash.db` mit den Dateien `-wal` und `-shm`: Benutzer, Einstellungen, verknüpfte Konten, die
  Warteschlange und den Index des Caches. Vorher den Container stoppen oder alle drei Dateien zusammen
  kopieren.
- `secret.key`: Ohne ihn müssen verknüpfte Steam- und Epic-Konten neu angemeldet werden. Bei der Datenbank
  aufbewahren, aber geschützt. (Oder `GAMESTASH_SECRET_KEY` setzen und diesen Wert sicher verwahren.)

Der Cache-Ordner braucht keine Sicherung: Alles darin lässt sich wieder herunterladen. Wird eine ältere
Datenbank neben einem neueren Cache zurückgespielt, bringt *Einstellungen → Speicher → Prüfungen → Vollständigkeit*
Index und Platte wieder in Einklang.

## Datenbankreparatur

Nach einem unsauberen Stopp, einem erkannten Datenbankschaden oder dem Update von 0.3.2 prüft
Gamestash die Datenbank vor dem Start. Bei großen Datenbanken kann das mehrere Minuten dauern.
Den Fortschritt siehst du im Containerprotokoll. Meldet der laufende Server einen Datenbankschaden,
lädt er neue Client-Anfragen am Cache vorbei. Stoppe den Container, [sichere den Datenordner](#sicherung)
und starte ihn wieder.

**Falls die Reparatur mit 0.3.3 oder 0.3.4 abgebrochen ist**, stoppe den Container und sichere
`/data` vor dem Update. Behalte die Zuordnung von `/data` und `/cache` bei und lass die Datei
`gamestash.db.repair-failed` liegen. Für neu unterstützte Schäden versucht Gamestash die Reparatur
einmal automatisch. Seit 0.3.4 erkennt es doppelte Cache-Schlüssel. Seit 0.3.5 kann es zusätzlich
vollständige Einträge auf abgetrennten Datenbankseiten wiederherstellen, wenn
die übrigen Indizes und die gespeicherten Angaben zu den Dateiblöcken übereinstimmen.

Gamestash legt unter `/data/gamestash-before-repair-*.db` eine Sicherung an und testet die Reparatur
an einer separaten Kopie. Plane Platz für beide Kopien und temporäre SQLite-Dateien ein. Die Sicherung
**enthält den ursprünglichen Schaden**. Bewahre sie geschützt auf. Haben mehrere Einträge denselben
Cache-Schlüssel, entfernt Gamestash alle betroffenen Einträge und deren Dateizuordnungen aus der aktiven
Datenbank. Die Dateien bleiben auf der Platte. Gamestash lädt die betroffenen Inhalte bei Bedarf neu.
Bei abgetrennten Seiten verdichtet und prüft Gamestash die Testkopie, bevor es sie in einer exklusiven
SQLite-Transaktion übernimmt. Anschließend prüft es Integrität und Fremdschlüssel erneut. Die Dateien
auf dem Cache-Laufwerk werden dabei nicht geprüft.

Scheitert die Reparatur oder wird sie unterbrochen, bricht der Start ab. Prüfe Datenträger, freien Platz
und Schreibrechte vor einem manuellen Versuch. Ersetze im Unraid-Terminal oder auf dem Docker-Host
`gamestash` durch deinen Containernamen und verwende die installierte Image-Version. Die Befehle setzen
den Standardpfad `/data` voraus.

```sh
docker stop gamestash
docker run --rm --volumes-from gamestash "$(docker inspect --format '{{.Image}}' gamestash)" repair-db
```

Starte den Container nach erfolgreicher Reparatur mit `docker start gamestash`. Bleibt der Schaden
bestehen, stelle bei gestopptem Container eine intakte Sicherung des Datenordners wieder her. Datenbank
und WAL-Dateien müssen aus derselben Sicherung stammen. Die Vollständigkeitsprüfung im Speicherbereich
kann keine SQLite-Tabellen reparieren.

## Überwachung

- `GET /api/health` auf Port 8080 antwortet `200` mit `{"status":"ok", …}`, solange die Datenbank lesbar,
  der Datenordner beschreibbar und der Cache-Ordner da und beschreibbar ist, sonst `503` mit
  `"status":"error"` und der fehlgeschlagenen Prüfung (`database`, `data_dir`, `cache_dir`). Eine Testdatei
  landet nur dann im Cache-Ordner, wenn das Speichern von Downloads fehlschlägt, so können Array-Platten
  weiter in den Ruhezustand gehen. Der Docker-`HEALTHCHECK` des Images nutzt das, Uptime Kuma und ähnliche
  Werkzeuge können es auch.
- `GET /lancache-heartbeat` auf Port 80 ist für die Ausfallsicherung im DNS gedacht (siehe oben).
- Prometheus-Metriken sind in [docs/metrics.md](docs/metrics.md) beschrieben.
- Home Assistant: *Einstellungen → Home Assistant* verbindet sich mit deinem MQTT-Broker und legt Sensoren
  und den Spielmodus-Schalter per Discovery an.

## Häufige Fragen und Probleme

**Downloads laufen nicht über Gamestash.**
*Einstellungen → Netzwerk und DNS → Jetzt prüfen*. Gamestash fragt deinen DNS-Server nach den Domains jeder
Plattform und sagt, welche nicht auf Gamestash zeigen, auch über IPv6. *Von diesem PC aus testen* prüft den PC,
an dem du sitzt. Ein PC mit eigenem DNS-Server (fest eingetragenes
`8.8.8.8`, verschlüsseltes DNS im Betriebssystem) geht am Cache vorbei.

**Steam lädt trotzdem alles aus dem Internet.**
Steam sucht einen Cache unter `lancache.steamcontent.com`. Dieser Name muss auf Gamestash zeigen. Nach einer
DNS-Änderung Steam neu starten.

**Der Container beendet sich direkt nach dem Start mit „Folder … is not writable“.**
Gamestash läuft als `99:100` und muss in `/data` und `/cache` Dateien anlegen. Den Besitzer der Ordner auf
dem Host korrigieren (`chown -R 99:100 …`) oder den Container als Besitzer der Ordner starten (`--user`).

**Downloads drehen sich im Kreis oder scheitern mit 508 Loop Detected.**
`GAMESTASH_UPSTREAM_DNS` zeigt auf deinen LanCache-DNS. Es muss ein DNS-Server sein, der die echten Adressen
liefert, zum Beispiel `1.1.1.1` oder dein Router.

**Der Cache ist auf Unraid langsam.**
Den Cache auf einen Pool-Pfad wie `/mnt/cache/gamestash` legen, nicht `/mnt/user/…`. Unraids
Freigaben-Schicht kostet viel Durchsatz. *Einstellungen → Speicher → Prüfungen → Lesegeschwindigkeit* misst, ob
die Platte mithält.

**Kann Gamestash neben LanCache laufen?**
Nicht auf derselben IP und denselben Ports. Gamestash ersetzt LanCache; dessen Cache kannst du übernehmen.
Siehe [Umstieg von LanCache](docs/lancache-import.md).

**Ich habe mein Passwort vergessen.**
Ein anderer Admin kann dir unter *Einstellungen → Personen* ein neues Startpasswort geben. Geht das nicht,
setzt du es auf dem Server zurück (`gamestash` durch den Namen deines Containers ersetzen):

```sh
docker exec gamestash dotnet Gamestash.dll list-users
docker exec gamestash dotnet Gamestash.dll reset-password <benutzername>
```

`reset-password` gibt ein neues Startpasswort aus, das bei der nächsten Anmeldung geändert werden muss, und
meldet das Konto auf allen Geräten ab.

**Braucht Gamestash mein Steam-Passwort?**
Nur einmal, wenn du dich mit Passwort statt QR-Code anmeldest. Die Anmeldung läuft direkt zwischen Gamestash
und Steam; Gamestash behält verschlüsselt den Anmeldeschlüssel, den Steam ausstellt, nie das Passwort.

**Was passiert, wenn Gamestash ausfällt?**
Ohne Ausfallsicherung scheitern Spiele-Downloads im Haus, bis es wieder läuft. Mit Technitiums Failover-App
wie in [docs/dns.md](docs/dns.md) laden die PCs nach etwa 30 Sekunden direkt aus dem Internet.

## Sicherheit

Gamestash ist fürs Heimnetz gebaut. Bitte [SECURITY.md](SECURITY.md) lesen; kurz gesagt:

- **Ports 80 und 443 nie ins Internet freigeben.** Wie LanCache leitet der Cache Anfragen für jeden
  Hostnamen weiter. Im Internet wäre das ein offener Proxy.
- Die Weboberfläche ebenfalls im LAN lassen. Für den Zugriff von außen ein VPN (WireGuard, Tailscale) oder
  einen Reverse Proxy mit HTTPS nutzen. Gamestash vertraut `X-Forwarded-For` und `X-Forwarded-Proto` von
  privaten Adressen und setzt dann sichere Cookies.
- Das erste Konto lässt sich nur mit dem Einrichtungscode aus dem Log des Containers anlegen. So kann
  niemand sonst im Netz das Admin-Konto vor dir beanspruchen.
- Passwörter werden als PBKDF2-SHA512-Hash gespeichert, Steam- und Epic-Schlüssel mit dem geheimen Schlüssel
  verschlüsselt, Anmeldeversuche begrenzt, und API-Schlüssel (für Home Assistant) können nur den Spielmodus
  schalten.
- Der Container läuft als unprivilegierter Benutzer; die einzige zusätzliche Fähigkeit ist das Binden von
  Ports unter 1024.

## So funktioniert es

```
PC ──DNS──► dein DNS (LanCache-Liste) ── „steam, epic, … = Gamestash“ ──► PC
PC ──HTTP:80──► Gamestash ──► im Cache: von der Platte mit LAN-Tempo
                          └─► nicht im Cache: vom echten Server (über den Upstream-DNS), unterwegs gespeichert
PC ──HTTPS:443──► Gamestash ──► unverändert durchgereicht
```

- Ein .NET-Prozess macht alles: den Cache auf Port 80, die HTTPS-Durchreichung auf 443, Oberfläche und API
  auf 8080 und die Hintergrundarbeit (eigene Downloads, Update-Prüfung, Aufräumen). Der Index liegt in SQLite, die
  Daten in Dateien zu 1 MiB, die erst in einen temporären Ordner geschrieben werden, damit ein Absturz nie
  ein halb geschriebenes Stück hinterlässt.
- Die Cache-Schlüssel entstehen wie bei LanCache, deshalb lässt sich ein LanCache-Cache an Ort und Stelle
  übernehmen.
- Für seine eigenen Downloads nutzt Gamestash das jeweilige Protokoll der Plattform (SteamKit2 für Steam, die Manifeste von Epic und
  Blizzard), um zu wissen, welche Dateien zu einem Spiel und einer Version gehören, und fragt sie dann über
  den eigenen Cache ab, genau wie ein PC.
- Die Oberfläche ist eine statische SvelteKit-App aus demselben Prozess; Live-Daten kommen über
  Server-Sent Events.

## Mitmachen

Fehlerberichte, Ideen und Pull Requests sind willkommen. [CONTRIBUTING.md](CONTRIBUTING.md) beschreibt die
Entwicklungsumgebung, den Aufbau des Projekts und die Regeln; für Fehler und Wünsche gibt es Vorlagen bei
den Issues.

## Lizenz

Gamestash ist quelloffen einsehbar unter der [PolyForm Strict License 1.0.0](LICENSE) mit zusätzlichen
Erlaubnissen. Kurz gesagt:

- Du darfst es kostenlos für dich nutzen und für Freunde und Familie betreiben, solange du kein Geld dafür
  nimmst.
- Keine kommerzielle Nutzung, kein Verkauf von Gamestash oder dem Zugang dazu, keine Weitergabe und keine
  eigenen veränderten Versionen oder Forks.
- Änderungen am Code sind nur erlaubt, um sie hier als Pull Request vorzuschlagen.

Verbindlich ist der Text in [LICENSE](LICENSE).

Gamestash steht in keiner Verbindung zu Valve, Epic Games, Blizzard oder einer anderen Plattform, die es
cacht, und auch nicht zum LanCache-Projekt.
