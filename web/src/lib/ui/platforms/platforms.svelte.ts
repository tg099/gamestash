// Epic, Battle.net & co. as the UI sees them: one library per platform, the open game sheet, and
// each platform's own way of getting games in (Epic: linked accounts; Battle.net: games picked by hand;
// Riot: League of Legends is simply there).
import { api, post } from '#lib/api.ts';
import { cache } from '#lib/cache.svelte.ts';
import type { Mode } from '../steam/steam.svelte.ts';

export type Service = 'epicgames' | 'uplay' | 'blizzard' | 'riot';
export const SERVICES: Service[] = ['epicgames', 'uplay', 'blizzard', 'riot'];

export type PGame = {
	id: string;
	name: string;
	image: string | null;
	image_wide: string | null;
	owners: string[];
	follow: boolean;
	mark: 'new' | 'dismissed' | null;
	size: number;
	cached: number;
	exact: boolean;
	complete: boolean;
	pending: { version: string; bytes: number; detected_at: number } | null;
	last_played: number | null;
	staged: boolean;
	gone: boolean;
	checked_at: number | null;
};
export type PLibrary = { synced_at: number | null; error: string | null; games: PGame[] };
export type PSettings = { update_mode: Mode; played_days: number; choices: string[] | null };
export type POverride = Partial<PSettings>;
export type PDetail = {
	game: PGame;
	settings: PSettings;
	override: POverride | null;
	options: { id: string; label: string; size: number; selected: boolean }[] | null;
	/** the options are a first guess (languages known without the file list); the game's own come with the size */
	options_guessed?: boolean;
	parts: { name: string; size: number }[] | null;
	version: string | null;
	checked: { version: string; total: number; cached: number; exact: boolean; checked_at: number } | null;
};
export type PPreview = { download: number; total: number; cached: number; missing_files: number; finish: number | null; free_after: number; exact: boolean; staged: boolean };
export type EpicAccount = { id: number; user_id: number; user_name: string | null; mine: boolean; display_name: string; state: 'ok' | 'signin'; synced_at: number | null; games: number };
export type UbisoftAccount = EpicAccount;
export type BlizzardProduct = { code: string; name: string };

/** A language code as a platform writes it ("deDE", "de_DE", "de-DE") as a BCP 47 tag ("de-DE"); null if it isn't one. */
export function languageTag(code: string): string | null {
	const m = /^([a-z]{2})(?:[-_]?([A-Z]{2}))?$/.exec(code);
	return m ? (m[2] ? `${m[1]}-${m[2]}` : m[1]) : null;
}

const norm = (c: string) => c.replace(/[-_]/g, '').toLowerCase();
const primary = (c: string) => (/^[a-z]{2}[A-Z]{2}$/.test(c) ? c.slice(0, 2) : c.split(/[-_]/)[0].toLowerCase());

/** The same language, whatever the spelling; a code without a region ("de") matches every region of its language. */
export const sameLanguage = (a: string, b: string) =>
	norm(a) === norm(b) || ((primary(a) === norm(a) || primary(b) === norm(b)) && primary(a) === primary(b));

/**
 * Names for a list of options: languages by their name in the UI language ("Deutsch"), with the region
 * only where the list has several of one language ("Englisch (Vereinigtes Königreich)"); anything else
 * (Epic's install tags) as the platform names it.
 */
export function optionNames(ids: string[], uiLang: string, labels: Record<string, string> = {}): Record<string, string> {
	const out: Record<string, string> = {};
	const tags = ids.map((id) => [id, languageTag(id)] as const);
	const perLang = new Map<string, number>();
	for (const [, tag] of tags) if (tag) perLang.set(tag.split('-')[0], (perLang.get(tag.split('-')[0]) ?? 0) + 1);
	for (const [id, tag] of tags) {
		let name: string | undefined;
		if (tag) {
			try {
				const names = new Intl.DisplayNames([uiLang], { type: 'language' });
				const lang = tag.split('-')[0];
				name = (perLang.get(lang) ?? 0) > 1 ? names.of(tag) : names.of(lang);
			} catch {
				name = undefined;
			}
		}
		out[id] = name && name !== tag ? name : (labels[id] ?? id);
	}
	return out;
}

/**
 * A version as people read it. Epic's is "App:build|Dlc:build" ("Sugar:++Prime+Update60.1-CL-533021"):
 * the game's build. Long hashes (Ubisoft's manifest ids) are shortened.
 */
export function displayVersion(service: Service, v: string): string {
	let s = v;
	if (service === 'epicgames') s = (s.split('|')[0].split(':').slice(1).join(':') || s).replace(/^\+*/, '');
	return s.replace(/\b[0-9A-Fa-f]{20,}\b/g, (h) => h.slice(0, 8));
}

/** the cover component's shape */
export const coverOf = (g: PGame) => ({ name: g.name, capsule: g.image, header_image: g.image_wide });

class Platforms {
	libraries = $state<Record<string, PLibrary | null>>({ epicgames: null, uplay: null, blizzard: null, riot: null });
	libraryErrors = $state<Record<string, string | null>>({ epicgames: null, uplay: null, blizzard: null, riot: null });
	epicAccounts = $state<EpicAccount[] | null>(null);
	epicAccountsError = $state<string | null>(null);
	ubisoftAccounts = $state<UbisoftAccount[] | null>(null);
	ubisoftAccountsError = $state<string | null>(null);
	blizzardProducts = $state<BlizzardProduct[] | null>(null);
	/** the game whose sheet is open */
	service = $state<Service>('epicgames');
	gameId = $state<string | null>(null);
	gameOpen = $state(false);
	linkOpen = $state(false);
	pickOpen = $state(false);
	#timer = 0;

	async load(service: Service) {
		try {
			this.libraries[service] = await api<PLibrary>(`/api/platforms/${service}/games`);
			this.libraryErrors[service] = null;
		} catch (e) {
			if (!this.libraries[service]) this.libraryErrors[service] = (e as Error)?.message || 'error';
		}
	}

	async loadEpicAccounts() {
		try {
			this.epicAccounts = await api<EpicAccount[]>('/api/epic/accounts');
			this.epicAccountsError = null;
		} catch (e) {
			if (this.epicAccounts === null) this.epicAccountsError = (e as Error)?.message || 'error';
		}
	}

	async loadUbisoftAccounts() {
		try {
			this.ubisoftAccounts = await api<UbisoftAccount[]>('/api/ubisoft/accounts');
			this.ubisoftAccountsError = null;
		} catch (e) {
			if (this.ubisoftAccounts === null) this.ubisoftAccountsError = (e as Error)?.message || 'error';
		}
	}

	async loadBlizzardProducts() {
		try {
			this.blizzardProducts = await api<BlizzardProduct[]>('/api/blizzard/products');
		} catch {
			/* idem */
		}
	}

	#off = () => {};

	/** while a platform's library is shown: refreshed every 20 s, and at once when games or the queue changed */
	start(service: Service) {
		this.stop();
		const round = () => {
			this.load(service);
			if (service === 'epicgames') this.loadEpicAccounts();
			else if (service === 'uplay') this.loadUbisoftAccounts();
			else if (service === 'blizzard') this.loadBlizzardProducts();
		};
		round();
		this.#timer = window.setInterval(round, 20000);
		this.#off = cache.onChange(['games', 'jobs'], () => this.load(service));
	}

	stop() {
		clearInterval(this.#timer);
		this.#off();
	}

	/** asks the platform for the library right now instead of at the next round */
	syncing = $state(false);
	async sync(service: Service) {
		this.syncing = true;
		try {
			await post(`/api/platforms/${service}/sync`);
			await this.load(service);
		} finally {
			this.syncing = false;
		}
	}

	open(service: Service, id: string) {
		this.service = service;
		this.gameId = id;
		this.gameOpen = true;
	}
}
export const platforms = new Platforms();

/** share of the current version in the cache, 0…1 */
export const pshare = (g: { size: number; cached: number }) => (g.size > 0 ? Math.min(1, g.cached / g.size) : 0);
