// German texts of the "import" feature. Keys start with "import.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const importDe = {
	'import.title': 'LanCache übernehmen',
	'import.cellDone': 'Übernommen',
	'import.cellRunning': 'Läuft …',
	'import.intro':
		'Gamestash übernimmt, was dein LanCache schon geladen hat. Die Dateien bleiben, wo sie sind: Es wird nichts kopiert und nichts noch einmal aus dem Internet geladen.',

	'import.how': 'So geht’s',
	'import.step1': 'LanCache-Container stoppen',
	'import.step1Text': 'Sonst schreibt und löscht LanCache weiter in dem Ordner, während Gamestash ihn liest.',
	'import.step2': 'Prüfen',
	'import.step2Text': 'Gamestash liest alle Dateien und zeigt, was sich übernehmen lässt. Dabei wird nichts verändert.',
	'import.step3': 'Übernehmen',
	'import.step3Text': 'Gamestash nimmt die Dateien in seinen Cache auf. Ein Abbruch schadet nicht: Beim nächsten Start geht es an derselben Stelle weiter.',
	'import.step4': 'DNS auf Gamestash umstellen',
	'import.step4Text': 'Ab dann laden die PCs ihre Spiele von Gamestash, auch die alten aus dem LanCache.',
	'import.noWayBack':
		'Danach gibt es keinen Weg zurück zu LanCache: Gamestash verwaltet den Ordner selbst und löscht dort alte Dateien, wenn Platz gebraucht wird. Starte LanCache danach nicht mehr auf diesem Ordner.',

	'import.folder': 'Ordner',
	'import.source': 'LanCache-Cache',
	'import.notSet': 'nicht eingebunden',
	'import.found': 'gefunden',
	'import.missing': 'fehlt',
	'import.folderHint': 'Im Container eingebunden als GAMESTASH_IMPORT_DIR. Ändere diesen Pfad nach der Übernahme nicht mehr: Gamestash findet die Dateien nur unter ihm.',
	'import.notSetHint':
		'Binde den alten Cache-Ordner von LanCache in den Container ein und setze GAMESTASH_IMPORT_DIR auf diesen Pfad. Das Unraid-Template macht das mit dem Feld „LanCache cache“.',
	'import.missingHint': 'Der Ordner ist im Container nicht da. Wenn du von LanCache kommst: Binde im Unraid-Template unter „LanCache cache“ den alten Cache-Ordner ein (zum Beispiel /mnt/cache/lancache/cache) und starte Gamestash neu.',
	'import.readonlyHint':
		'Gamestash darf in diesem Ordner nicht schreiben. Binde ihn mit Lese- und Schreibzugriff ein: Gamestash muss dort später alte Dateien löschen können, wenn der Speicher voll ist.',
	'import.recent': (v: V) =>
		`In den letzten 10 Minuten haben sich dort ${v.n} Dateien geändert. Läuft LanCache noch? Stoppe den Container, bevor du übernimmst.`,
	'import.blocked': (v: V) =>
		`Gamestash darf ${v.n} Ordner nicht öffnen oder dort nichts löschen. Die Dateien gehören wohl noch dem Benutzer von LanCache. Auf Unraid hilft im Terminal: chown -R nobody:users auf den Cache-Ordner.`,

	'import.check': 'Prüfen',
	'import.checkAgain': 'Erneut prüfen',
	'import.start': 'Übernehmen',
	'import.resume': 'Fortsetzen',
	'import.cancel': 'Abbrechen',
	'import.confirmTitle': 'LanCache jetzt übernehmen?',
	'import.confirmText':
		'Ist der LanCache-Container gestoppt? Nach der Übernahme verwaltet Gamestash den Ordner und löscht dort alte Dateien, wenn Platz gebraucht wird. Zurück zu LanCache geht es dann nicht mehr.',
	'import.resumeHint': 'Die letzte Übernahme wurde unterbrochen. Sie geht an derselben Stelle weiter.',
	'import.checkFirst': 'Prüfe zuerst, was sich übernehmen lässt.',

	'import.checking': 'Prüfung läuft',
	'import.importing': 'Übernahme läuft',
	'import.filesOf': (v: V) => `${v.done} von etwa ${v.total} Dateien`,
	'import.filesSeen': (v: V) => `${v.done} Dateien gelesen`,
	'import.read': 'Gelesen',
	'import.taken': 'Übernommen',
	'import.rate': 'Tempo',
	'import.rateValue': (v: V) => `${v.speed} · ${v.files} Dateien/s`,
	'import.eta': 'Restzeit',
	'import.etaValue': (v: V) => `etwa ${v.d}`,
	'import.runHint': 'Du kannst das Fenster schließen; es läuft weiter. Downloads aus dem Cache gehen vor, dann wird es etwas langsamer.',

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
	'import.checkCancelled': 'Prüfung abgebrochen; das Ergebnis ist unvollständig.',
	'import.error.failed': 'Die Übernahme ist an einem Fehler gescheitert. Einzelheiten stehen im Protokoll des Containers. Ein neuer Start macht an derselben Stelle weiter.',
	'import.error.readonly':
		'Nicht begonnen: Gamestash darf die Dateien lesen, aber nicht löschen. Das muss es können, um später Platz zu schaffen.',
	'import.doneFoot': (v: V) => `${String(v.ago).charAt(0).toUpperCase()}${String(v.ago).slice(1)} übernommen. Gamestash verwaltet den Ordner jetzt selbst.`,

	'import.reason.temp': 'Unfertige Downloads',
	'import.reason.foreign': 'Keine Cache-Dateien',
	'import.reason.header': 'Unbekanntes Format oder beschädigt',
	'import.reason.key': 'Schlüssel passt nicht zur Datei',
	'import.reason.status': 'Keine verwendbare Antwort',
	'import.reason.length': 'Unvollständig',
	'import.reason.slice': 'Andere Stückgröße als 1 MiB',
	'import.reason.permission': 'Keine Leserechte',
	'import.reason.unreadable': 'Nicht lesbar',
	'import.reason.known': 'Schon im Cache',
	'import.reason.changed': 'Andere Version im Cache',

	'err.import_no_dir': 'Es ist kein LanCache-Ordner eingebunden.',
	'err.import_dir_missing': 'Der LanCache-Ordner ist im Container nicht da.',
	'err.import_overlaps': 'Der LanCache-Ordner darf nicht der Cache- oder Datenordner von Gamestash sein und nicht in ihm liegen.',
	'err.import_readonly': 'Gamestash darf im LanCache-Ordner nicht schreiben. Binde ihn mit Schreibzugriff ein.',
	'err.import_busy': 'Es läuft schon eine Prüfung oder Übernahme.'
} satisfies Record<string, string | ((v: V) => string)>;
