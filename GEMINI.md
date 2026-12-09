---
description: Änderungen nach erfolgreicher Verifizierung automatisch committen und pushen
---

# Git-Workflow: Automatisches Committen & Pushen

- Nach abgeschlossenen und verifizierten Dateiänderungen (z. B. erfolgreichem Build/Check) die geänderten Dateien automatisch stagen, committen und auf den Remote-Branch (z. B. `origin main`) pushen – ohne vorher nachzufragen.
- Nur Dateien stagen, die zur aktuellen Aufgabe gehören (keine Secrets, temporären Dateien oder fremden Änderungen).
- Prägnante Commit-Messages im Stil des Repositories verwenden (auf Deutsch in diesem Projekt).
- Niemals Force-Push (`--force`) verwenden; schlägt `git push` fehl (z. B. wegen Konflikten oder Authentifizierung), abbrechen und den Fehler melden.
