// The Steam side as the UI sees it: linked accounts, the merged library, and which sheet is open.
import { api, del, put } from '#lib/api.ts';
import { cache } from '#lib/cache.svelte.ts';
import { i18n } from '../i18n.svelte.ts';

export type Owner = { user_id: number; name: string; family: boolean };
export type Game = {
	app_id: number;
	name: string;
	header_image: string | null;
	capsule: string | null;
	owners: Owner[];
	follow: boolean;
	mark: 'new' | 'suggested' | 'dismissed' | null;
	size: number;
	cached: number;
	exact: boolean;
	complete: boolean;
	pending: { bytes: number; detected_at: number; reason: string } | null;
	last_played: number | null;
	playing: boolean;
	blocking: boolean;
	ignore_game_mode: boolean;
	preload: boolean;
	requested: { mine: boolean; pending: number; approved: boolean } | null;
	release_date: number | null;
};
export type Library = {
	connected: number;
	accounts: number;
	/** null while an account is connected */
	offline: { reason: 'signin' | 'replaced' | 'connecting'; since: number | null; retry_at: number | null } | null;
	quota: number;
	quota_used: number;
	games: Game[];
};
export type Account = {
	id: number;
	user_id: number;
	user_name: string | null;
	mine: boolean;
	steam_id: string;
	account_name: string;
	persona_name: string | null;
	state: 'connecting' | 'connected' | 'offline' | 'signin';
	error: string | null;
	retry_at: number | null;
	ignore_game_mode: boolean;
	playing: { app_id: number; name: string | null; ignored: boolean } | null;
	synced_at: number | null;
	games: number;
};
export type IgnoredGame = { app_id: number; name: string | null; playing: boolean };
export type Mode = 'auto' | 'played' | 'ask' | 'never';
export type Settings = { update_mode: Mode; played_days: number; languages: string[]; os: string[]; branch: string; dlcs: number[] | null };
export type Override = Partial<Omit<Settings, 'dlcs'>> & { dlcs?: number[] | null };
export type CacheState = { version: string; total: number; cached: number; chunks: number; cached_chunks: number; exact: boolean; checked_at: number };
export type Request = { id: number; user_id: number; user_name: string; app_id: number; name: string; header: string | null; status: 'pending' | 'approved' | 'denied'; bytes: number; created_at: number; decided_at: number | null };
export type Detail = {
	game: Game;
	depots: { depot_id: number; name: string | null; language: string | null; dlc_app_id: number | null; dlc_name: string | null; shared: boolean; download: number; size: number; manifest: string; branch: string }[];
	languages: string[];
	branches: { name: string; description: string | null; password_required: boolean; build_id: number; time_updated: number | null }[];
	build_id: number | null;
	updated: number | null;
	dlcs: { app_id: number; name: string; owned: boolean; selected: boolean; has_content: boolean }[];
	settings: Settings;
	override: Override | null;
	requests: Request[];
};
export type Preview = { download: number; total: number; cached: number; missing_chunks: number; finish: number | null; free_after: number; exact: boolean };
export type Defaults = {
	update_mode: Mode;
	played_days: number;
	languages: string[];
	os: string[];
	load_purchases: boolean;
	suggest_from_cache: boolean;
	preload: boolean;
	auto_approve: boolean;
	default_quota: number;
};
export type SteamSettings = {
	defaults: Defaults;
	users: { id: number; display_name: string; is_admin: boolean; quota: number | null; used: number }[];
	cdn: { hosts: { host: string; type: string; bytes_per_second: number | null }[]; measured_at: number; sample: string | null };
};

class Steam {
	library = $state<Library | null>(null);
	accounts = $state<Account[] | null>(null);
	requests = $state<Request[]>([]);
	/** the game whose sheet is open */
	gameId = $state<number | null>(null);
	gameOpen = $state(false);
	linkOpen = $state(false);
	#timer = 0;

	async load() {
		try {
			this.library = await api<Library>('/api/steam/games');
		} catch {
			/* shown as before; the next round tries again */
		}
	}

	async loadAccounts() {
		try {
			this.accounts = await api<Account[]>('/api/steam/accounts');
		} catch {
			/* idem */
		}
	}

	async loadRequests() {
		try {
			this.requests = await api<Request[]>('/api/steam/requests');
		} catch {
			/* idem */
		}
	}

	#off = () => {};

	/**
	 * while the library is on screen: library and accounts every 20 s (connection state, new purchases), and
	 * the library at once when a game's state or the download queue changed (a delete changes games too)
	 */
	start() {
		this.stop();
		const round = () => {
			this.load();
			this.loadAccounts();
			this.loadRequests();
		};
		round();
		this.#timer = window.setInterval(round, 20000);
		this.#off = cache.onChange(['games', 'jobs'], () => this.load());
	}

	stop() {
		clearInterval(this.#timer);
		this.#off();
	}

	open(id: number) {
		this.gameId = id;
		this.gameOpen = true;
	}

	ignoredGames = () => api<IgnoredGame[]>('/api/steam/gamemode/ignored');

	ignoreGameMode(appId: number, ignore: boolean) {
		return ignore ? put(`/api/steam/gamemode/ignored/${appId}`) : del(`/api/steam/gamemode/ignored/${appId}`);
	}

	setAccountGameMode(accountId: number, ignore: boolean) {
		return put(`/api/steam/accounts/${accountId}/gamemode`, { ignore_game_mode: ignore });
	}
}
export const steam = new Steam();

// Steam's language names → BCP 47, so the browser names them in the reader's language
const LANG: Record<string, string> = {
	german: 'de',
	english: 'en',
	french: 'fr',
	italian: 'it',
	spanish: 'es-ES',
	latam: 'es-419',
	portuguese: 'pt-PT',
	brazilian: 'pt-BR',
	polish: 'pl',
	russian: 'ru',
	ukrainian: 'uk',
	czech: 'cs',
	hungarian: 'hu',
	romanian: 'ro',
	bulgarian: 'bg',
	greek: 'el',
	turkish: 'tr',
	dutch: 'nl',
	danish: 'da',
	swedish: 'sv',
	norwegian: 'nb',
	finnish: 'fi',
	japanese: 'ja',
	koreana: 'ko',
	schinese: 'zh-Hans',
	tchinese: 'zh-Hant',
	thai: 'th',
	vietnamese: 'vi',
	indonesian: 'id',
	arabic: 'ar'
};
export const LANGUAGES = Object.keys(LANG);

export function languageName(steamName: string): string {
	const code = LANG[steamName];
	if (!code) return steamName;
	try {
		return new Intl.DisplayNames([i18n.locale], { type: 'language' }).of(code) ?? steamName;
	} catch {
		return steamName;
	}
}

/** share of the current version in the cache, 0…1 */
export const share = (g: { size: number; cached: number }) => (g.size > 0 ? Math.min(1, g.cached / g.size) : 0);
