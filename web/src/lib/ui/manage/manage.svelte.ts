// Managing what is stored: the storage browser, deletes, checks, devices and the size limit. Admins only,
// except the device names (shown in the live view). Sheets open through `manage.*Open`.
import { api, del, post, put, ApiError } from '#lib/api.ts';
import { bytes, serviceName, waited } from '#lib/format.ts';
import { i18n, t } from '../i18n.svelte.ts';
import { ago, ui } from '../ui.svelte.ts';

export type Speed = { bytes: number; seconds: number; maybe_cached: boolean; measured_at: number; bytes_per_second: number };
export type Group = { group: string; bytes: number; files: number; last_used: number; first_stored: number; speed: Speed | null };
export type Item = {
	key: string;
	game_id: string | null;
	name: string | null;
	image_url: string | null;
	bytes: number;
	files: number;
	last_used: number;
	first_stored: number;
	groups: Group[];
};
export type Platform = { service: string; bytes: number; files: number; groups: number; last_used: number; first_stored: number };
export type Storage = {
	platforms: Platform[];
	used_bytes: number;
	limit_bytes: number;
	line_speed: number;
	lan_speed: number;
	speed: { measured: number; slow: number; slowest: number | null; last_at: number | null };
};
export type Preview = { service: string; groups: string[]; bytes: number; files: number; redownload_seconds: number | null; line_speed: number };
export type Job = {
	id: number;
	kind: 'delete' | 'tidy' | 'speed' | 'integrity' | 'clean';
	state: 'queued' | 'running' | 'done' | 'failed' | 'cancelled';
	service: string | null;
	groups: number | null;
	game_id: string | null;
	done: number;
	total: number;
	waiting: boolean;
	error: string | null;
	result: any;
	created_at: number;
	started_at: number | null;
	finished_at: number | null;
};
export type Removal = { at: number; service: string; group: string; bytes: number; objects: number; reason: 'limit' | 'manual' | 'old'; user_id: number | null; user_name: string | null; game_name: string | null };
export type TidyResult = { at: number; freed: number; objects: number; groups: number; other: number; auto: boolean };
export type Tidy = { auto: boolean; last: TidyResult | null; grace_days: number };
export type StorageSettings = {
	cache_dir: string;
	disk_total: number;
	disk_free: number;
	used_bytes: number;
	limit_bytes: number;
	limit_override: number;
	env_limit: number;
	disk_limit: number;
	removals: Removal[];
	tidy: Tidy;
};
export type Health = {
	checked_slices: number;
	missing: number;
	missing_bytes: number;
	wrong_size: number;
	wrong_size_bytes: number;
	orphans: number;
	orphan_bytes: number;
	temp_files: number;
	temp_bytes: number;
	cleaned: boolean;
	finished_at: number;
};
export type PlatformItem = { service: string; item: Item };
export type Suggestion = { kind: 'unused' | 'big_unused' | 'slow' | 'stray'; days: number; bytes: number; count: number; items: PlatformItem[] };
export type Device = { ip: string; name: string | null; hit_bytes: number; miss_bytes: number; first_seen: number; last_seen: number };

/** a selection to delete or check: one platform, some of its groups, or one game */
export type Selection = { service: string; groups?: string[]; game?: string | null };

/** 2.5 Gbit LAN minus overhead; the server says the same in `lan_speed` */
export const LAN = 290e6;
/** smaller groups aren't measured: too few bytes for a meaningful number (the server's `SpeedCheck.MinBytes`) */
export const MIN_MEASURE = 64e6;

// ---------------------------------------------------------------- formatting

const nf = (n: number, d: number) => n.toLocaleString(i18n.locale, { maximumFractionDigits: d, minimumFractionDigits: 0 });

/** disk read speed: 1,8 GB/s, 240 MB/s */
export const diskSpeed = (bps: number) => (bps >= 1e9 ? `${nf(bps / 1e9, 1)} GB/s` : `${nf(bps / 1e6, 0)} MB/s`);

/** what a group is called: the game, else "Depot 731" for Steam, else the host */
export function groupLabel(service: string, group: string) {
	return service === 'steam' && /^\d+$/.test(group) ? t('manage.depot', { id: group }) : group;
}
export const itemLabel = (service: string, it: Item) => it.name ?? groupLabel(service, it.groups[0]?.group ?? '');

/** like ago(), but in months once it's that long */
export function since(ts: number) {
	const days = (Date.now() / 1000 - ts) / 86400;
	if (ts && days >= 60) return t('manage.monthsAgo', { n: Math.round(days / 30.4) });
	return ago(ts);
}

/** "ca. 9 Std." over the internet line, or the honest "unknown" */
export const redownload = (seconds: number | null) => (seconds == null ? t('manage.lineUnknown') : t('manage.about', { time: waited(seconds) }));

export function selectionQuery(s: Selection) {
	const q = new URLSearchParams({ service: s.service });
	if (s.game) q.set('game', s.game);
	for (const g of s.groups ?? []) q.append('group', g);
	return q.toString();
}

function jobLabel(j: Job) {
	const p = j.service ? serviceName(j.service) : '';
	switch (j.kind) {
		case 'delete':
			if (!j.service) return t('manage.job.clear');
			return t('manage.job.delete', { what: j.groups ? t('manage.groupsOf', { n: j.groups, platform: p }) : p });
		case 'tidy':
			return t('manage.job.tidy');
		case 'speed':
			return t('manage.job.speed');
		case 'clean':
			return t('manage.job.clean');
		default:
			return t('manage.job.integrity');
	}
}
export { jobLabel };

// ---------------------------------------------------------------- state

class Manage {
	/** the storage page is on screen (settings → storage) */
	open = $state(false);
	platformOpen = $state(false);
	itemOpen = $state(false);
	reviewOpen = $state(false);
	devicesOpen = $state(false);
	limitOpen = $state(false);

	storageError = $state<'corrupt' | 'unavailable' | null>(null);
	storage = $state<Storage | null>(null);
	settings = $state<StorageSettings | null>(null);
	health = $state<Health | null>(null);
	suggestions = $state<Suggestion[]>([]);
	lineSpeed = $state(0);
	devices = $state<Device[]>([]);
	jobs = $state<Job[]>([]);
	/** what the platform sheet shows */
	platform = $state<string | null>(null);
	items = $state<Item[] | null>(null);
	/** what the item sheet shows */
	item = $state<{ service: string; key: string; from: 'platform' | 'review' } | null>(null);
	/** what the review sheet shows */
	review = $state<Suggestion | null>(null);
	/** ip → name, for showing names instead of addresses (anyone signed in) */
	names = $state<Record<string, string>>({});

	#poll = 0;
	#told = new Set<number>();
	/** what to do once a delete is through (the game sheet reloads its numbers) */
	#after = new Map<number, () => void>();
	/** runs when a delete is through, for screens of other features (game library) */
	ondeleted: (() => void)[] = [];

	/** the item sheet's current data, kept live as the platform reloads */
	get current(): Item | null {
		const it = this.item;
		if (!it) return null;
		if (it.from === 'platform') return this.items?.find((x) => x.key === it.key) ?? null;
		return this.review?.items.find((x) => x.service === it.service && x.item.key === it.key)?.item ?? null;
	}

	async loadStorage() {
		const [s, st, h] = await Promise.allSettled([
			api<Storage>('/api/manage/storage'),
			api<StorageSettings>('/api/manage/settings'),
			api<Health | null>('/api/manage/integrity')
		]);
		this.storage = s.status === 'fulfilled' ? s.value : null;
		this.settings = st.status === 'fulfilled' ? st.value : null;
		this.health = h.status === 'fulfilled' ? h.value : null;
		if (this.storage) this.lineSpeed = this.storage.line_speed;
		const failed = [s, st, h].filter((r) => r.status === 'rejected');
		this.storageError = failed.some((r) => r.reason instanceof ApiError && r.reason.code === 'database_corrupt')
			? 'corrupt' : failed.length ? 'unavailable' : null;
	}

	async loadPlatform(service: string) {
		if (this.platform !== service) this.items = null;
		this.platform = service;
		const r = await api<{ items: Item[]; line_speed: number }>(`/api/manage/storage/${encodeURIComponent(service)}`);
		if (this.platform === service) this.items = r.items;
		this.lineSpeed = r.line_speed;
	}

	async loadSuggestions() {
		const r = await api<{ suggestions: Suggestion[]; line_speed: number }>('/api/manage/suggestions');
		this.suggestions = r.suggestions;
		this.lineSpeed = r.line_speed;
		// an open review follows the new numbers
		if (this.review) this.review = r.suggestions.find((s) => s.kind === this.review!.kind) ?? { ...this.review, items: [] };
	}

	async loadDevices() {
		this.devices = await api<Device[]>('/api/manage/devices');
	}

	async loadNames() {
		try {
			this.names = await api<Record<string, string>>('/api/manage/device-names');
		} catch {
			// names are a nicety
		}
	}

	/** the PC's name if an admin gave it one, else its address */
	deviceName = (ip: string) => this.names[ip] ?? ip;

	async rename(ip: string, name: string) {
		await put(`/api/manage/devices/${encodeURIComponent(ip)}`, { name });
		await Promise.all([this.loadDevices(), this.loadNames()]);
	}

	async setLimit(limitBytes: number) {
		this.settings = await put<StorageSettings>('/api/manage/settings', { limit_bytes: limitBytes });
		this.loadStorage().catch(() => {});
	}

	openPlatform(service: string) {
		this.loadPlatform(service).catch(ui.fail);
		this.platformOpen = true;
	}

	openItem(service: string, key: string) {
		this.item = { service, key, from: this.reviewOpen ? 'review' : 'platform' };
		this.itemOpen = true;
	}

	openReview(s: Suggestion) {
		this.review = s;
		this.reviewOpen = true;
	}

	// ------------------------------------------------------------ jobs

	get running() {
		return this.jobs.filter((j) => j.state === 'queued' || j.state === 'running');
	}

	async loadJobs() {
		const before = new Map(this.jobs.map((j) => [j.id, j.state]));
		this.jobs = await api<Job[]>('/api/manage/jobs');
		const ended = this.jobs.filter(
			(j) => before.has(j.id) && before.get(j.id) !== j.state && (j.state === 'done' || j.state === 'failed' || j.state === 'cancelled') && !this.#told.has(j.id)
		);
		// two loads in flight at once (the poll and a change) would both see the end: it is told once
		for (const j of ended) {
			this.#told.add(j.id);
			this.#ended(j);
		}
		if (this.running.length) this.#schedule();
	}

	#schedule() {
		clearTimeout(this.#poll);
		// a hiccup asks again; signed out (or no longer an admin) stops asking
		this.#poll = window.setTimeout(() => this.loadJobs().catch((e) => ![401, 403].includes((e as ApiError).status) && this.#schedule()), 1000);
	}

	track(job: Job) {
		this.jobs = [job, ...this.jobs.filter((j) => j.id !== job.id)];
		this.#schedule();
	}

	#ended(j: Job) {
		if (j.kind === 'delete' || j.kind === 'tidy') {
			this.#after.get(j.id)?.();
			this.#after.delete(j.id);
			for (const f of this.ondeleted) f();
		}
		if (j.state === 'failed')
			ui.say(j.error === 'integrity_disk_missing' ? t('manage.integrityDiskMissing') : t('manage.jobFailed', { what: jobLabel(j) }), 'alert', 'fault');
		else if (j.state === 'cancelled') {
			/* stopped on purpose: nothing to say */
		} else if (j.kind === 'tidy') {
			const freed = (j.result?.freed ?? 0) + (j.result?.other ?? 0);
			ui.say(freed > 0 ? t('manage.tidied', { size: bytes(freed) }) : t('manage.tidiedNothing'), 'sparkle', 'good');
		} else if (j.kind === 'delete') ui.say(t('manage.deleted', { size: bytes(j.result?.freed ?? j.done) }), 'trash');
		else if (j.kind === 'speed') {
			if (j.result?.slow) ui.say(t('manage.speedSlow', { n: j.result.slow }), 'alert', 'info');
			else if (!j.result?.groups && j.result?.small) ui.say(t('manage.speedSmallDone'), 'check');
			else ui.say(t('manage.speedFine', { n: j.result?.groups ?? 0 }), 'check', 'good');
		}
		else ui.say(t('manage.healthDone'), 'shield');
		this.refresh();
	}

	/** after something changed on disk: everything that is open reloads */
	refresh() {
		const r: Promise<unknown>[] = [this.loadSuggestions()];
		if (this.open) r.push(this.loadStorage(), this.loadJobs());
		if (this.platformOpen && this.platform) r.push(this.loadPlatform(this.platform));
		Promise.all(r).catch(() => {});
	}

	async cancel(j: Job) {
		await del(`/api/manage/jobs/${j.id}`);
		await this.loadJobs();
	}

	/**
	 * asks first, with what it frees and what loading it again would cost; then deletes in the background.
	 * `started` runs once the delete is under way (a sheet closes), `done` once it is through (numbers reload).
	 */
	async confirmDelete(sel: Selection, name: string, on: { started?: () => void; done?: () => void } = {}) {
		let p: Preview;
		try {
			p = await api<Preview>(`/api/manage/preview?${selectionQuery(sel)}`);
		} catch (e) {
			return ui.fail(e);
		}
		ui.ask = {
			title: t('manage.deleteQ', { name }),
			message: t('manage.deleteMsg', { size: bytes(p.bytes), time: redownload(p.redownload_seconds) }) + (sel.game || !sel.groups?.length ? ` ${t('manage.deleteStops')}` : ''),
			label: t('manage.delete'),
			run: () => this.delete(sel, on.done).then(on.started, ui.fail)
		};
	}

	/** deletes in the background; `after` runs once the job is through */
	async delete(sel: Selection, after?: () => void) {
		const job = await del<Job>(`/api/manage/storage?${selectionQuery(sel)}`);
		if (after) this.#after.set(job.id, after);
		this.track(job);
	}

	/** everything in the cache, with every download still queued: asks first, with the size and what loading it all again would take */
	async confirmClear() {
		let p: { bytes: number; redownload_seconds: number | null };
		try {
			p = await api('/api/manage/preview/all');
		} catch (e) {
			return ui.fail(e);
		}
		ui.ask = {
			title: t('manage.clearQ'),
			message: t('manage.clearMsg', { size: bytes(p.bytes), time: redownload(p.redownload_seconds) }),
			label: t('manage.clear'),
			run: async () => {
				try {
					this.track(await del<Job>('/api/manage/storage/all'));
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}

	/** tidying up on its own (once a day, and after downloads) or only when asked */
	async setTidyAuto(auto: boolean) {
		const r = await put<Tidy>('/api/manage/tidy', { auto });
		if (this.settings) this.settings.tidy = r;
	}

	/** removes what only earlier versions of games needed, now */
	async tidyNow() {
		try {
			this.track(await post<Job>('/api/manage/tidy'));
		} catch (e) {
			ui.fail(e);
		}
	}

	async speedCheck(service?: string, groups?: string[]) {
		try {
			this.track(await post<Job>('/api/manage/speed-check', { service: service ?? null, groups: groups ?? null }));
			ui.say(t('manage.speedStarted'), 'bolt', 'info');
		} catch (e) {
			ui.fail(e);
		}
	}

	async healthCheck(clean = false) {
		try {
			this.track(await post<Job>('/api/manage/integrity-check', { clean }));
		} catch (e) {
			ui.fail(e);
		}
	}
}

export const manage = new Manage();
