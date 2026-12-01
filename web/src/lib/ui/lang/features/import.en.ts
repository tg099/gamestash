// English texts of the "import" feature, same keys as import.de.ts.
import type { importDe } from './import.de.ts';

type V = Record<string, string | number>;

export const importEn: Record<keyof typeof importDe, string | ((v: V) => string)> = {
	'import.title': 'Switching from LanCache',
	'import.cellDone': 'Imported',
	'import.cellRunning': 'Running …',

	'import.how': 'How it works',
	'import.step1': 'Stop the LanCache container',
	'import.step1Text': 'Otherwise LanCache keeps writing to and deleting from the folder while Gamestash reads it.',
	'import.step2': 'Check',
	'import.step2Text': 'Gamestash reads every file and shows what can be imported. Nothing is changed.',
	'import.step3': 'Import',
	'import.step3Text': 'Gamestash adds the files to its cache without copying them. Stopping halfway does no harm: the next start picks up where it left off.',
	'import.step4': 'Point DNS at Gamestash',
	'import.step4Text': 'From then on the PCs get their games through Gamestash, including the ones already in LanCache.',
	'import.noWayBack': 'Afterwards the folder belongs to Gamestash. Don’t start LanCache with it again.',

	'import.folder': 'Folder',
	'import.source': 'LanCache folder',
	'import.notSet': 'not mounted',
	'import.found': 'found',
	'import.missing': 'missing',
	'import.folderHint': 'Don’t change this path after the import.',
	'import.notSetHint':
		'Only needed if you’ve been using LanCache. Then enter the old LanCache folder as “LanCache cache” in the Unraid template (with Docker Compose: GAMESTASH_IMPORT_DIR) and restart Gamestash. Without LanCache there’s nothing to do here.',
	'import.missingHint': 'Folder not found. In the Unraid template, enter the old folder as “LanCache cache” (e.g. /mnt/cache/lancache/cache) and restart Gamestash.',
	'import.readonlyHint':
		'Gamestash can’t write to this folder. Mount it read-write, because Gamestash needs to delete old files there later when the cache is full.',
	'import.recent': (v: V) => `${v.n} files there changed in the last 10 minutes. Is LanCache still running? Stop the container before you import its files.`,
	'import.blocked': (v: V) =>
		`Gamestash can’t open ${v.n} folders or delete anything in them. The files probably still belong to LanCache’s user. On Unraid, run chown -R nobody:users on the cache folder in the terminal.`,

	'import.check': 'Check',
	'import.checkAgain': 'Check again',
	'import.start': 'Import',
	'import.resume': 'Continue',
	'import.cancel': 'Cancel',
	'import.confirmTitle': 'Import LanCache now?',
	'import.confirmText':
		'Is the LanCache container stopped? After the import Gamestash manages the folder and deletes old files there when it needs room. There is no going back to LanCache afterwards.',
	'import.resumeHint': 'The last import was interrupted and picks up where it left off.',
	'import.checkFirst': 'Check first what can be imported.',

	'import.checking': 'Checking',
	'import.importing': 'Importing',
	'import.filesOf': (v: V) => `${v.done} of about ${v.total} files`,
	'import.filesSeen': (v: V) => `${v.done} files read`,
	'import.read': 'Read',
	'import.taken': 'Imported',
	'import.rate': 'Speed',
	'import.rateValue': (v: V) => `${v.speed} · ${v.files} files/s`,
	'import.eta': 'Time left',
	'import.etaValue': (v: V) => `about ${v.d}`,
	'import.runHint': 'Keeps running when you leave the page.',

	'import.checkResult': 'Check result',
	'import.importResult': 'Import',
	'import.usable': 'Can be imported',
	'import.usableValue': (v: V) => `in ${v.files} files`,
	'import.skippedValue': (v: V) => `${v.files} ${v.n === 1 ? 'file' : 'files'} · ${v.size}`,
	'import.imported': 'Imported',
	'import.nothing': 'No files that can be imported. Is this really LanCache’s cache folder?',
	'import.perPlatform': 'By platform',
	'import.skipped': 'Skipped',
	'import.skippedFoot': 'Skipped files stay in the folder as they are.',
	'import.cancelled': 'Cancelled. The next start picks up where it left off.',
	'import.checkCancelled': 'Check cancelled, the result is incomplete.',
	'import.error.failed': 'The import stopped with an error. The container log has the details. The next start picks up where it left off.',
	'import.error.readonly': 'Not started: Gamestash can read the files but not delete them, which it needs to make room later.',
	'import.doneFoot': (v: V) => `Imported ${v.ago}. Gamestash manages the folder itself now.`,

	'import.reason.temp': 'Unfinished downloads',
	'import.reason.foreign': 'Not cache files',
	'import.reason.header': 'Unknown format or damaged',
	'import.reason.key': 'Key doesn’t match the file',
	'import.reason.status': 'No usable response',
	'import.reason.length': 'Incomplete',
	'import.reason.slice': 'Block size other than 1 MiB',
	'import.reason.permission': 'No permission to read',
	'import.reason.unreadable': 'Unreadable',
	'import.reason.known': 'Already in the cache',
	'import.reason.changed': 'Another version in the cache',

	'err.import_no_dir': 'No LanCache folder is mounted.',
	'err.import_dir_missing': 'The LanCache folder is missing in the container.',
	'err.import_overlaps': 'The LanCache folder can’t be Gamestash’s cache or data folder, or lie inside either.',
	'err.import_readonly': 'Gamestash can’t write to the LanCache folder. Mount it read-write.',
	'err.import_busy': 'A check or import is already running.'
};
