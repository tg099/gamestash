// English texts of the "import" feature, same keys as import.de.ts.
import type { importDe } from './import.de.ts';

type V = Record<string, string | number>;

export const importEn: Record<keyof typeof importDe, string | ((v: V) => string)> = {
	'import.title': 'Take over LanCache',
	'import.cellDone': 'Taken over',
	'import.cellRunning': 'Running …',
	'import.intro':
		'Gamestash takes over what your LanCache has already downloaded. The files stay where they are: nothing is copied and nothing is downloaded from the internet again.',

	'import.how': 'How it works',
	'import.step1': 'Stop the LanCache container',
	'import.step1Text': 'Otherwise LanCache keeps writing to and deleting from the folder while Gamestash reads it.',
	'import.step2': 'Check',
	'import.step2Text': 'Gamestash reads every file and shows what can be taken over. Nothing is changed.',
	'import.step3': 'Take over',
	'import.step3Text': 'Gamestash adds the files to its cache. Stopping half-way does no harm: the next start continues where it left off.',
	'import.step4': 'Point the DNS at Gamestash',
	'import.step4Text': 'From then on the PCs get their games from Gamestash, including the old ones from LanCache.',
	'import.noWayBack':
		'There is no way back to LanCache afterwards: Gamestash manages the folder itself and deletes old files there when it needs room. Don’t start LanCache on this folder again.',

	'import.folder': 'Folder',
	'import.source': 'LanCache cache',
	'import.notSet': 'not mounted',
	'import.found': 'found',
	'import.missing': 'missing',
	'import.folderHint': 'Mounted in the container as GAMESTASH_IMPORT_DIR. Don’t change this path after the takeover: Gamestash finds the files only there.',
	'import.notSetHint': 'Mount LanCache’s old cache folder into the container and set GAMESTASH_IMPORT_DIR to that path. The Unraid template does this with the “LanCache cache” field.',
	'import.missingHint': 'The folder isn’t there in the container. If you come from LanCache: in the Unraid template, mount the old cache folder as “LanCache cache” (for example /mnt/cache/lancache/cache) and restart Gamestash.',
	'import.readonlyHint':
		'Gamestash may not write to this folder. Mount it read-write: Gamestash has to be able to delete old files there later, when the storage is full.',
	'import.recent': (v: V) => `${v.n} files there changed in the last 10 minutes. Is LanCache still running? Stop the container before taking over.`,
	'import.blocked': (v: V) =>
		`Gamestash may not open ${v.n} folders, or not delete anything there. The files probably still belong to LanCache’s user. On Unraid, run chown -R nobody:users on the cache folder in the terminal.`,

	'import.check': 'Check',
	'import.checkAgain': 'Check again',
	'import.start': 'Take over',
	'import.resume': 'Continue',
	'import.cancel': 'Cancel',
	'import.confirmTitle': 'Take over LanCache now?',
	'import.confirmText':
		'Is the LanCache container stopped? After the takeover Gamestash manages the folder and deletes old files there when it needs room. There is no way back to LanCache then.',
	'import.resumeHint': 'The last takeover was interrupted. It continues where it left off.',
	'import.checkFirst': 'Check first what can be taken over.',

	'import.checking': 'Checking',
	'import.importing': 'Taking over',
	'import.filesOf': (v: V) => `${v.done} of about ${v.total} files`,
	'import.filesSeen': (v: V) => `${v.done} files read`,
	'import.read': 'Read',
	'import.taken': 'Taken over',
	'import.rate': 'Speed',
	'import.rateValue': (v: V) => `${v.speed} · ${v.files} files/s`,
	'import.eta': 'Time left',
	'import.etaValue': (v: V) => `about ${v.d}`,
	'import.runHint': 'You can close this; it keeps running. Downloads from the cache come first, which slows it down a little.',

	'import.checkResult': 'Check result',
	'import.importResult': 'Takeover',
	'import.usable': 'Can be taken over',
	'import.usableValue': (v: V) => `in ${v.files} files`,
	'import.skippedValue': (v: V) => `${v.files} ${v.n === 1 ? 'file' : 'files'} · ${v.size}`,
	'import.imported': 'Taken over',
	'import.nothing': 'No files that can be taken over. Is this really LanCache’s cache folder?',
	'import.perPlatform': 'By platform',
	'import.skipped': 'Skipped',
	'import.skippedFoot': 'Skipped files stay in the folder as they are.',
	'import.cancelled': 'Cancelled. The next start continues where it left off.',
	'import.checkCancelled': 'Check cancelled; the result is incomplete.',
	'import.error.failed': 'The takeover stopped on an error. The container log has the details. The next start continues where it left off.',
	'import.error.readonly': 'Not started: Gamestash may read the files but not delete them. It needs to, to make room later.',
	'import.doneFoot': (v: V) => `Taken over ${v.ago}. Gamestash manages the folder itself now.`,

	'import.reason.temp': 'Unfinished downloads',
	'import.reason.foreign': 'Not cache files',
	'import.reason.header': 'Unknown format or damaged',
	'import.reason.key': 'Key doesn’t match the file',
	'import.reason.status': 'No usable response',
	'import.reason.length': 'Incomplete',
	'import.reason.slice': 'Slice size other than 1 MiB',
	'import.reason.permission': 'No permission to read',
	'import.reason.unreadable': 'Unreadable',
	'import.reason.known': 'Already in the cache',
	'import.reason.changed': 'Another version in the cache',

	'err.import_no_dir': 'No LanCache folder is mounted.',
	'err.import_dir_missing': 'The LanCache folder isn’t there in the container.',
	'err.import_overlaps': 'The LanCache folder must not be Gamestash’s cache or data folder, nor lie inside them.',
	'err.import_readonly': 'Gamestash may not write to the LanCache folder. Mount it read-write.',
	'err.import_busy': 'A check or takeover is already running.'
};
