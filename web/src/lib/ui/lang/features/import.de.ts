// German texts of the "import" feature. Keys start with "import.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const importDe = {
	'import.title': 'Umstieg von LanCache',
	'import.cellDone': 'Übernommen',
	'import.cellRunning': 'Läuft …',

	'import.how': 'So funktioniert’s',
	'import.step1': 'LanCache-Container stoppen',
	'import.step1Text': 'Sonst schreibt und löscht LanCache weiter in dem Ordner, während Gamestash ihn liest.',
	'import.step2': 'Prüfen',
	'import.step2Text': 'Gamestash liest alle Dateien und zeigt, was sich übernehmen lässt. Dabei wird nichts verändert.',
	'import.step3': 'Übernehmen',
	'import.step3Text': 'Gamestash nimmt die Dateien in seinen Cache auf, ohne sie zu kopieren. Ein Abbruch schadet nicht: Beim nächsten Start geht es an derselben Stelle weiter.',
	'import.step4': 'DNS auf Gamestash umleiten',
	'import.step4Text': 'Ab dann laden die PCs ihre Spiele über Gamestash, auch die, die schon im LanCache lagen.',
	'import.noWayBack': 'Danach gehört der Ordner zu Gamestash. Starte LanCache nicht mehr mit diesem Ordner.',

	'import.folder': 'Ordner',
	'import.source': 'LanCache-Ordner',
	'import.notSet': 'nicht eingebunden',
	'import.found': 'gefunden',
	'import.missing': 'fehlt',
	'import.folderHint': 'Diesen Pfad nach der Übernahme nicht mehr ändern.',
	'import.notSetHint':
		'Nur nötig, wenn du bisher LanCache nutzt. Dann trag den alten LanCache-Ordner in der Unraid-Vorlage unter „LanCache cache“ ein (mit Docker Compose: GAMESTASH_IMPORT_DIR) und starte Gamestash neu. Ohne LanCache brauchst du hier nichts zu tun.',
	'import.missingHint': 'Ordner nicht gefunden. Trag den alten Ordner in der Unraid-Vorlage unter „LanCache cache“ ein (z. B. /mnt/cache/lancache/cache) und starte Gamestash neu.',
	'import.readonlyHint':
		'Gamestash darf in diesem Ordner nicht schreiben. Binde ihn mit Lese- und Schreibrechten ein, denn Gamestash muss dort später alte Dateien löschen können, wenn der Cache voll ist.',
	'import.recent': (v: V) =>
		`In den letzten 10 Minuten haben sich dort ${v.n} Dateien geändert. Läuft LanCache noch? Stoppe den Container, bevor du die Dateien übernimmst.`,
	'import.blocked': (v: V) =>
		`Gamestash kann ${v.n} Ordner nicht öffnen oder darin nichts löschen. Die Dateien gehören vermutlich noch dem Benutzer von LanCache. Auf Unraid hilft im Terminal: chown -R nobody:users auf den Cache-Ordner.`,

	'import.check': 'Prüfen',
	'import.checkAgain': 'Erneut prüfen',
	'import.start': 'Übernehmen',
	'import.resume': 'Fortsetzen',
	'import.cancel': 'Abbrechen',
	'import.confirmTitle': 'LanCache jetzt übernehmen?',
	'import.confirmText':
		'Ist der LanCache-Container gestoppt? Nach der Übernahme verwaltet Gamestash den Ordner und löscht dort alte Dateien, wenn Platz gebraucht wird. Zurück zu LanCache geht es danach nicht mehr.',
	'import.resumeHint': 'Die letzte Übernahme wurde unterbrochen und geht an derselben Stelle weiter.',
	'import.checkFirst': 'Prüfe zuerst, was sich übernehmen lässt.',

	'import.checking': 'Prüfung läuft',
	'import.importing': 'Übernahme läuft',
	'import.filesOf': (v: V) => `${v.done} von etwa ${v.total} Dateien`,
	'import.filesSeen': (v: V) => `${v.done} Dateien gelesen`,
	'import.read': 'Gelesen',
	'import.taken': 'Übernommen',
	'import.rate': 'Geschwindigkeit',
	'import.rateValue': (v: V) => `${v.speed} · ${v.files} Dateien/s`,
	'import.eta': 'Restzeit',
	'import.etaValue': (v: V) => `etwa ${v.d}`,
	'import.runHint': 'Läuft weiter, auch wenn du die Seite verlässt.',

	'import.checkResult': 'Ergebnis der Prüfung',
	'import.importResult': 'Übernahme',
	'import.usable': 'Lässt sich übernehmen',
	'import.usableValue': (v: V) => `in ${v.files} Dateien`,
	'import.skippedValue': (v: V) => `${v.files} ${v.n === 1 ? 'Datei' : 'Dateien'} · ${v.size}`,
	'import.imported': 'Übernommen',
	'import.nothing': 'Keine Dateien, die sich übernehmen lassen. Ist das wirklich der Cache-Ordner von LanCache?',
	'import.perPlatform': 'Nach Plattform',
	'import.skipped': 'Übersprungen',
	'import.skippedFoot': 'Übersprungene Dateien bleiben unverändert im Ordner liegen.',
	'import.cancelled': 'Abgebrochen. Ein neuer Start macht an derselben Stelle weiter.',
	'import.checkCancelled': 'Prüfung abgebrochen, das Ergebnis ist unvollständig.',
	'import.error.failed': 'Die Übernahme ist mit einem Fehler abgebrochen. Details stehen im Log des Containers. Ein neuer Start macht an derselben Stelle weiter.',
	'import.error.readonly':
		'Nicht gestartet: Gamestash darf die Dateien lesen, aber nicht löschen. Das braucht es, um später Platz zu schaffen.',
	'import.doneFoot': (v: V) => `${String(v.ago).charAt(0).toUpperCase()}${String(v.ago).slice(1)} übernommen. Gamestash verwaltet den Ordner jetzt selbst.`,

	'import.reason.temp': 'Unfertige Downloads',
	'import.reason.foreign': 'Keine Cache-Dateien',
	'import.reason.header': 'Unbekanntes Format oder beschädigt',
	'import.reason.key': 'Schlüssel passt nicht zur Datei',
	'import.reason.status': 'Keine verwertbare Antwort',
	'import.reason.length': 'Unvollständig',
	'import.reason.slice': 'Andere Blockgröße als 1 MiB',
	'import.reason.permission': 'Keine Leserechte',
	'import.reason.unreadable': 'Nicht lesbar',
	'import.reason.known': 'Schon im Cache',
	'import.reason.changed': 'Andere Version im Cache',

	'err.import_no_dir': 'Es ist kein LanCache-Ordner eingebunden.',
	'err.import_dir_missing': 'Der LanCache-Ordner fehlt im Container.',
	'err.import_overlaps': 'Der LanCache-Ordner darf weder der Cache- noch der Datenordner von Gamestash sein und auch nicht darin liegen.',
	'err.import_readonly': 'Gamestash darf im LanCache-Ordner nicht schreiben. Binde ihn mit Schreibrechten ein.',
	'err.import_busy': 'Es läuft schon eine Prüfung oder Übernahme.'
} satisfies Record<string, string | ((v: V) => string)>;
