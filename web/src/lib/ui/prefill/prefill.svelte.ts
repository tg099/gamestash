// Prefill as the UI sees it: the queue, what the engine is doing, game mode. Polled while something on
// screen shows it: every 2 s on the Downloads tab, else every 10 s (the game mode button is always there).
import { untrack } from 'svelte';
import { api, del, post, put } from '#lib/api.ts';
import { cache } from '#lib/cache.svelte.ts';
import { i18n, t, type Key } from '../i18n.svelte.ts';

export type Reason = 'update' | 'install' | 'preload' | 'purchase' | 'request' | 'manual';
export type JobState = 'waiting' | 'running' | 'paused' | 'done' | 'failed' | 'cancelled';
export type Job = {
	id: number;
	title: string;
	service: string;
	game_id: string;
	reason: Reason;
	state: JobState;
	priority: number;
	items_total: number;
	items_done: number;
	items_failed: number;
	bytes_total: number;
	bytes_done: number;
	bytes_needed: number;
	bytes_fetched: number;
	created_at: number;
	started_at: number | null;
	finished_at: number | null;
	eta: number | null;
	requested_by: string | null;
	can_manage: boolean;
	/** moved by hand: sorting by play habits leaves it where it is */
	placed: boolean;
	/** why it sits where it is (sorting by play habits) */
	hint: Hint | null;
};
export type Hint = { kind: 'recent' | 'weekday' | 'often' | 'rare'; days: number | null; weekday: number | null };
export type GateReason = 'idle' | 'game_mode' | 'window' | 'daily' | 'live' | 'offline' | 'storage';
export type Status = {
	state: 'running' | 'starting' | 'idle' | 'paused';
	reason: GateReason | null;
	until: number | null;
	mode: Mode | null;
	mbit: number | null;
	limit: number | null;
	speed: number;
	connections: number;
	zone: string;
	/** bytes from the internet today, for the daily limit */
	today: number;
	latency: { phase: 'learning' | 'rising' | 'holding' | 'backing' | 'quiet'; base_ms: number | null; current_ms: number | null; target: number };
};
export type GameSource = { id: string; label: string; reason: string | null; since: number; until: number | null; game_id?: string | null };
export type GameMode = { active: boolean; sources: GameSource[] };
export type Overview = {
	status: Status;
	game_mode: GameMode;
	smart_order: boolean;
	jobs: Job[];
	finished: Job[];
	total: { bytes_needed: number; eta: number | null };
};

export type Mode = 'off' | 'limited' | 'full';
export type Kind = 'update' | 'new';
/** the platforms a time window can be limited to (cache keys) */
export const PLATFORMS = ['steam', 'epicgames', 'uplay', 'blizzard', 'riot'];
/** `kinds`, `services`: the window is only for these downloads (null: all) */
export type Window = { days: number[]; start: string; end: string; mode: Mode; mbit: number | null; kinds?: Kind[] | null; services?: string[] | null };
/** downloads that skip windows, limits and the daily limit */
export type Priority = { purchase: boolean; request: boolean; manual: boolean; preload: boolean; played: boolean; played_days: number };
export type Settings = {
	windows: Window[];
	outside: Mode;
	outside_mbit: number | null;
	latency_control: boolean;
	live_first: boolean;
	smart_order: boolean;
	/** at most this many GB per day; null: no limit */
	daily_gb: number | null;
	priority: Priority | null;
};
export type ApiKey = { id: number; name: string; created_at: number; last_used_at: number | null };

class Prefill {
	data = $state<Overview | null>(null);
	#subs = new Map<number, boolean>();
	#next = 0;
	#timer = 0;
	#fast = false;

	/**
	 * keep the data fresh while the caller is on screen; returns the cleanup for $effect. Reads nothing the
	 * calling effect could come to depend on: otherwise every poll would run the effect again, which
	 * subscribes again, which loads again – a loop that also reset forms fed by the same effect.
	 */
	use(fast = false): () => void {
		return untrack(() => {
			const id = ++this.#next;
			this.#subs.set(id, fast);
			this.#schedule();
			if (!this.data) this.load();
			return () => {
				this.#subs.delete(id);
				this.#schedule();
			};
		});
	}

	#off: (() => void) | null = null;

	#schedule() {
		const fast = [...this.#subs.values()].some(Boolean);
		if (this.#subs.size === 0) {
			clearInterval(this.#timer);
			this.#timer = 0;
			this.#off?.();
			this.#off = null;
			return;
		}
		// a job added, started, finished: shown at once, not with the next poll
		this.#off ??= cache.onChange(['jobs'], () => this.load());
		if (this.#timer && fast === this.#fast) return;
		clearInterval(this.#timer);
		this.#fast = fast;
		this.#timer = window.setInterval(() => this.load(), fast ? 2000 : 10000);
		if (fast) this.load();
	}

	async load() {
		if (typeof document !== 'undefined' && document.hidden) return;
		try {
			this.data = await api<Overview>('/api/prefill');
		} catch {
			// shown again with the next poll
		}
	}

	/** a job action, then fresh data */
	async act(job: Job, what: 'pause' | 'resume' | 'top' | 'cancel') {
		if (what === 'cancel') await del(`/api/prefill/jobs/${job.id}`);
		else await post(`/api/prefill/jobs/${job.id}/${what}`);
		await this.load();
	}

	/** the open jobs in a new order, top first (admins); `moved` is the one dragged, it stays there */
	async reorder(ids: number[], moved?: number) {
		await put('/api/prefill/order', { ids, moved });
		await this.load();
	}

	/** downloads moved by hand are sorted by play habits again (admins) */
	async autoOrder() {
		await post('/api/prefill/order/auto');
		await this.load();
	}

	async clearFinished() {
		await post('/api/prefill/clear');
		await this.load();
	}

	/** on: my own game mode; off: game mode ends for every source ("load anyway") */
	async setGameMode(on: boolean) {
		const gm = await post<GameMode>('/api/gamemode', on ? { active: true } : { active: false, all: true });
		if (this.data) this.data.game_mode = gm;
		this.load();
		return gm;
	}

	settings = () => api<Settings>('/api/prefill/settings');
	saveSettings = (s: Settings) => put<Settings>('/api/prefill/settings', s);
	keys = () => api<ApiKey[]>('/api/prefill/keys');
	createKey = (name: string) => post<ApiKey & { key: string }>('/api/prefill/keys', { name });
	revokeKey = (id: number) => del(`/api/prefill/keys/${id}`);
	manual = (title: string, urls: string) => post<{ id: number }>('/api/prefill/manual', { title, urls });
}

export const prefill = new Prefill();

// ---------------------------------------------------------------- formatting

const sameDay = (a: Date, b: Date) => a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();

/** a clock time, rounded to five minutes: "03:40" / "3:40 AM" */
export function clock(ts: number): string {
	const d = new Date(Math.round((ts * 1000) / 300000) * 300000);
	return d.toLocaleTimeString(i18n.locale, { hour: '2-digit', minute: '2-digit' });
}

/** when something ends, as people say it: "heute gegen 03:40", "am Donnerstag gegen 03:40", "am 12. Dezember" */
export function when(ts: number): string {
	const now = new Date();
	const d = new Date(ts * 1000);
	if (ts * 1000 - now.getTime() < 10 * 60000) return t('prefill.when.soon');
	const time = clock(ts);
	if (sameDay(d, now)) return t('prefill.when.today', { time });
	const tomorrow = new Date(now);
	tomorrow.setDate(now.getDate() + 1);
	if (sameDay(d, tomorrow)) return t('prefill.when.tomorrow', { time });
	if (d.getTime() - now.getTime() < 6 * 86400000)
		return t('prefill.when.weekday', { day: d.toLocaleDateString(i18n.locale, { weekday: 'long' }), time });
	return t('prefill.when.date', { date: d.toLocaleDateString(i18n.locale, { day: 'numeric', month: 'long' }), time });
}

/** a start or end of a window, given as "HH:mm", in the user's clock style */
export function hhmm(v: string): string {
	const [h, m] = v.split(':').map(Number);
	return new Date(2000, 0, 1, h, m).toLocaleTimeString(i18n.locale, { hour: '2-digit', minute: '2-digit' });
}

const DAY_KEYS: Key[] = ['prefill.day.1', 'prefill.day.2', 'prefill.day.3', 'prefill.day.4', 'prefill.day.5', 'prefill.day.6', 'prefill.day.7'];
export const dayShort = (d: number) => t(DAY_KEYS[d - 1]);

/** the days of a window in words: "Jeden Tag", "Mo–Fr", "Sa, So", "Mo, Mi, Fr" */
export function daysText(days: number[]): string {
	const s = [...new Set(days)].sort((a, b) => a - b);
	if (s.length === 7) return t('prefill.days.all');
	if (s.join() === '1,2,3,4,5') return t('prefill.days.weekdays');
	if (s.join() === '6,7') return t('prefill.days.weekend');
	// runs of three or more become ranges
	const parts: string[] = [];
	for (let i = 0; i < s.length; ) {
		let j = i;
		while (j + 1 < s.length && s[j + 1] === s[j] + 1) j++;
		parts.push(j - i >= 2 ? `${dayShort(s[i])}–${dayShort(s[j])}` : s.slice(i, j + 1).map(dayShort).join(', '));
		i = j + 1;
	}
	return parts.join(', ');
}

/** "Volle Geschwindigkeit", "Höchstens 8 Mbit/s", "Keine Downloads" */
export function modeText(mode: Mode, mbit: number | null): string {
	if (mode === 'full') return t('prefill.mode.fullLong');
	if (mode === 'off') return t('prefill.mode.offLong');
	return t('prefill.mode.limitedLong', { mbit: (mbit ?? 0).toLocaleString(i18n.locale) });
}

/** minutes after midnight of "HH:mm" */
export const minutes = (v: string) => {
	const [h, m] = v.split(':').map(Number);
	return h * 60 + m;
};

const ON_KEYS: Key[] = ['prefill.on.1', 'prefill.on.2', 'prefill.on.3', 'prefill.on.4', 'prefill.on.5', 'prefill.on.6', 'prefill.on.7'];

/** why a download sits where it is: "gestern gespielt", "oft dienstags gespielt", "von Hand verschoben" */
export function hintText(j: Job): string | null {
	if (j.placed) return t('prefill.hint.placed');
	const h = j.hint;
	if (!h) return null;
	switch (h.kind) {
		case 'recent':
			return t('prefill.hint.recent', { n: h.days ?? 0 });
		case 'weekday':
			return h.weekday ? t('prefill.hint.weekday', { day: t(ON_KEYS[h.weekday - 1]) }) : null;
		case 'often':
			return t('prefill.hint.often', { n: h.days ?? 0 });
		case 'rare':
			return t('prefill.hint.rare');
	}
	return null;
}

/** who keeps game mode on: "Sam", "Steam: spielt Dota 2 · Home Assistant" */
export const whoPlays = (gm: GameMode) => gm.sources.map((s) => (s.reason ? `${s.label}: ${s.reason}` : s.label)).join(' · ');

/** what the engine is doing, in one sentence */
export function statusText(o: Overview, speedText: (bps: number) => string): string {
	const s = o.status;
	if (s.state === 'idle') return t('prefill.status.idle');
	if (s.state === 'starting') return t('prefill.status.starting');
	if (s.state === 'running') return t('prefill.status.running', { speed: speedText(s.speed) });
	switch (s.reason) {
		case 'game_mode':
			return t('prefill.status.gameMode', { who: whoPlays(o.game_mode) });
		case 'window':
			return s.until ? t('prefill.status.window', { when: when(s.until) }) : t('prefill.status.windowNever');
		case 'daily':
			return t('prefill.status.daily', { when: s.until ? when(s.until) : '' });
		case 'live':
			return t('prefill.status.live');
		case 'offline':
			return t('prefill.status.offline');
		case 'storage':
			return t('prefill.status.storage');
		default:
			return t('prefill.status.paused');
	}
}

/** the game's download that is queued or running, if any (a running one first) */
export function openJob(service: string, gameId: string | number): Job | null {
	const id = String(gameId);
	const jobs = (prefill.data?.jobs ?? []).filter((j) => j.service === service && j.game_id === id);
	return jobs.find((j) => j.state === 'running') ?? jobs.find((j) => j.state === 'waiting') ?? jobs[0] ?? null;
}

/** progress of a job, 0…1 */
export const progress = (j: Job) =>
	Math.max(0, Math.min(1, j.bytes_total > 0 ? j.bytes_done / j.bytes_total : j.items_total > 0 ? j.items_done / j.items_total : 0));

/** a game's download in a few words: "Lädt · 45 %", "Update wartet · 12 %", "Angehalten" */
export function jobLine(j: Job): string {
	if (j.state === 'paused') return t('prefill.job.paused');
	const p = progress(j);
	const loading = j.state === 'running' && prefill.data?.status.state === 'running';
	const update = j.reason === 'update' || j.reason === 'preload';
	const what = t(update ? (loading ? 'prefill.game.updateRunning' : 'prefill.game.updateWaiting') : loading ? 'prefill.job.running' : 'prefill.job.waiting');
	// never "100 %" while it isn't through, never "0 %" once it has begun
	return p > 0 ? `${what} · ${Math.min(99, Math.max(1, Math.floor(p * 100))).toLocaleString(i18n.locale)} %` : what;
}
