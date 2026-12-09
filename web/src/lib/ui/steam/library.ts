// Reading a Steam library folder in the browser (Rückwärts-Import of every installed game at once).
// The person picks "steamapps" (or the library folder above it); Steam keeps one appmanifest_<id>.acf
// per installed game there, with its folder under common/ and the manifest of each installed depot.

export type InstalledGame = {
	app_id: number;
	name: string;
	installdir: string;
	/** fully installed (StateFlags 4), not half downloaded */
	complete: boolean;
	size_on_disk: number;
	/** depot id → installed manifest id */
	depots: Record<string, string>;
	/** the game folder's files by path inside it, lower case (Windows doesn't mind case) */
	files: Map<string, File>;
};

type Vdf = { [key: string]: string | Vdf };

/** Valve's KeyValues text: "key" "value" and "key" { … } */
export function parseVdf(text: string): Vdf {
	let i = 0;
	const token = (): string | null => {
		while (i < text.length) {
			const c = text[i];
			if (c === '/' && text[i + 1] === '/') {
				while (i < text.length && text[i] !== '\n') i++;
			} else if (c <= ' ') i++;
			else break;
		}
		if (i >= text.length) return null;
		const c = text[i];
		if (c === '{' || c === '}') {
			i++;
			return c;
		}
		if (c === '"') {
			let s = '';
			i++;
			while (i < text.length && text[i] !== '"') {
				if (text[i] === '\\' && i + 1 < text.length) {
					const n = text[i + 1];
					s += n === 'n' ? '\n' : n === 't' ? '\t' : n;
					i += 2;
				} else s += text[i++];
			}
			i++;
			return s;
		}
		let s = '';
		while (i < text.length && text[i] > ' ' && text[i] !== '{' && text[i] !== '}' && text[i] !== '"') s += text[i++];
		return s;
	};
	const block = (): Vdf => {
		const out: Vdf = {};
		for (;;) {
			const key = token();
			if (key === null || key === '}') return out;
			const value = token();
			if (value === null) return out;
			out[key] = value === '{' ? block() : value;
		}
	};
	return block();
}

const lower = (o: Vdf) => Object.fromEntries(Object.entries(o).map(([k, v]) => [k.toLowerCase(), v]));

/** One appmanifest_*.acf, or null if it isn't one. */
export function parseAcf(text: string): Omit<InstalledGame, 'files'> | null {
	const root = lower(parseVdf(text));
	const state = root['appstate'];
	if (!state || typeof state !== 'object') return null;
	const a = lower(state);
	const id = Number(a['appid']);
	const dir = a['installdir'];
	if (!id || typeof dir !== 'string' || !dir) return null;
	const depots: Record<string, string> = {};
	const installed = a['installeddepots'];
	if (installed && typeof installed === 'object')
		for (const [depot, info] of Object.entries(installed))
			if (typeof info === 'object') {
				const m = lower(info)['manifest'];
				if (typeof m === 'string') depots[depot] = m;
			}
	return {
		app_id: id,
		name: typeof a['name'] === 'string' ? a['name'] : `App ${id}`,
		installdir: dir,
		complete: (Number(a['stateflags']) & 4) === 4,
		size_on_disk: Number(a['sizeondisk']) || 0,
		depots
	};
}

/**
 * The installed games of a picked folder, each with its files. One pass over what can be hundreds of
 * thousands of files: they are only sorted into their game folder here, nothing is read but the .acf files.
 */
export async function readLibrary(picked: FileList): Promise<InstalledGame[]> {
	const manifests: { dir: string; file: File }[] = [];
	const folders = new Map<string, Map<string, File>>();
	for (const f of Array.from(picked)) {
		const parts = (f.webkitRelativePath || f.name).split('/');
		const name = parts[parts.length - 1];
		if (/^appmanifest_\d+\.acf$/i.test(name)) {
			manifests.push({ dir: parts.slice(0, -1).join('/').toLowerCase(), file: f });
			continue;
		}
		// …/steamapps/common/<game>/<path inside the game>
		let at = parts.findIndex((p, i) => p.toLowerCase() === 'common' && i > 0 && parts[i - 1].toLowerCase() === 'steamapps');
		if (at < 0) at = parts.findIndex((p) => p.toLowerCase() === 'common');
		if (at < 0 || parts.length < at + 3) continue;
		const key = parts.slice(0, at + 2).join('/').toLowerCase();
		let files = folders.get(key);
		if (!files) folders.set(key, (files = new Map()));
		files.set(parts.slice(at + 2).join('/').toLowerCase(), f);
	}
	const games: InstalledGame[] = [];
	for (const m of manifests) {
		let acf: Omit<InstalledGame, 'files'> | null = null;
		try {
			acf = parseAcf(await m.file.text());
		} catch {
			/* unreadable: skipped */
		}
		if (!acf) continue;
		const dir = acf.installdir.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
		const files = folders.get(`${m.dir}/common/${dir}`.toLowerCase());
		if (files?.size) games.push({ ...acf, files });
	}
	return games;
}
