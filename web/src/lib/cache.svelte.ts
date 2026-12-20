// The cache as the UI sees it: totals (polled while the app is open) and the live view (server-sent events).
import { api, ApiError, del, loads, put } from './api.ts';

export type Bytes = { hit: number; miss: number };
export type Summary = {
	database_corrupt: boolean;
	cache_dir: string;
	used_bytes: number;
	limit_bytes: number;
	disk_total: number;
	disk_free: number;
	services: { service: string; bytes: number; objects: number }[];
	today: Bytes;
	week: Bytes;
	all: Bytes;
	line_speed: number;
	saved_seconds: { today: number; week: number; all: number } | null;
	traffic_seen: boolean;
	cache_port: number;
	https_port: number;
};
export type Session = {
	client: string;
	service: string;
	group: string;
	host: string;
	started: number;
	last_seen: number;
	bytes_hit: number;
	bytes_miss: number;
	hit_speed: number;
	miss_speed: number;
	active: boolean;
};
export type Live = { sessions: Session[]; recent: Session[]; served_speed: number; internet_speed: number; line_speed: number };
export type UnknownHost = { host: string; bytes: number; requests: number; first_seen: number; last_seen: number; cache: boolean };

/** what the server says has changed: games (followed, loaded, counted), storage (deleted, imported), jobs (the download queue) */
export type Topic = 'games' | 'storage' | 'jobs';
type Revisions = Record<Topic, number>;
type Listener = { topics: Topic[]; run: () => void; every: number; timer: number; last: number; pending: boolean };

class Cache {
	summaryError = $state<'corrupt' | 'unavailable' | null>(null);
	summary = $state<Summary | null>(null);
	live = $state<Live | null>(null);
	unknown = $state<UnknownHost[]>([]);
	#events: EventSource | null = null;
	#timer = 0;
	#revisions: Revisions | null = null;
	#listeners = new Set<Listener>();

	/** while signed in: totals every 15 s and whenever storage changed, live view as it happens */
	start(admin: boolean) {
		this.stop();
		const load = () => {
			this.load();
			if (admin) this.loadUnknown();
		};
		load();
		this.#timer = window.setInterval(load, 15000);
		// the totals are a big sum: during an import (a change every moment) at most every 10 s
		const off = this.onChange(['storage'], () => this.load(), 10000);
		document.addEventListener('visibilitychange', this.#visible);
		this.#stopChanges = () => {
			off();
			document.removeEventListener('visibilitychange', this.#visible);
		};
		if (typeof EventSource === 'undefined') return;
		// pages wait for the first frame (or the connection failing) before they show
		let first = true;
		const arrived = () => {
			if (first) loads.end();
			first = false;
		};
		loads.begin();
		this.#arrived = arrived;
		this.#connect(arrived);
	}

	#stopChanges = () => {};
	#arrived = () => {};
	#retry = 0;

	#connect(arrived: () => void) {
		const es = new EventSource('/api/cache/live');
		es.onerror = () => {
			arrived();
			// the browser reconnects by itself after a dropped connection, but gives up for good on an
			// answer that isn't the stream (a proxy's 502 while the server restarts): start over then
			if (es.readyState !== EventSource.CLOSED || this.#events !== es) return;
			this.#events = null;
			clearTimeout(this.#retry);
			this.#retry = window.setTimeout(() => this.#connect(arrived), 5000);
		};
		es.onmessage = (m) => {
			try {
				this.live = JSON.parse(m.data);
			} catch {
				/* a broken frame: the next one comes in a second */
			}
			arrived();
		};
		es.addEventListener('changes', (m) => {
			try {
				this.#changed(JSON.parse((m as MessageEvent).data));
			} catch {
				/* the next change brings it */
			}
		});
		this.#events = es;
	}

	stop() {
		clearInterval(this.#timer);
		clearTimeout(this.#retry);
		this.#stopChanges();
		this.#events?.close();
		this.#events = null;
		this.#arrived();
		this.#revisions = null;
		this.summary = null;
		this.summaryError = null;
		this.live = null;
		this.unknown = [];
	}

	/**
	 * runs `run` whenever the server reports a change in one of `topics` – soon, but never more often than
	 * `every` ms (a big import or delete changes things many times a second). Returns the unsubscribe.
	 */
	onChange(topics: Topic[], run: () => void, every = 2000): () => void {
		const l: Listener = { topics, run, every, timer: 0, last: 0, pending: false };
		this.#listeners.add(l);
		return () => {
			clearTimeout(l.timer);
			this.#listeners.delete(l);
		};
	}

	#changed(next: Revisions) {
		const before = this.#revisions;
		this.#revisions = next;
		// the first frame only sets the baseline: the pages just loaded what they show. After a reconnect
		// (the server restarted) the numbers differ, and everything reloads.
		if (!before) return;
		const moved = (Object.keys(next) as Topic[]).filter((k) => before[k] !== next[k]);
		if (!moved.length) return;
		for (const l of this.#listeners) {
			if (!l.topics.some((x) => moved.includes(x)) || l.timer) continue;
			const wait = Math.max(300, l.every - (Date.now() - l.last));
			l.timer = window.setTimeout(() => {
				l.timer = 0;
				l.last = Date.now();
				// a tab in the background catches up once it is looked at again
				if (document.hidden) l.pending = true;
				else l.run();
			}, wait);
		}
	}

	#visible = () => {
		if (document.hidden) return;
		for (const l of this.#listeners)
			if (l.pending) {
				l.pending = false;
				l.run();
			}
	};

	async load() {
		try {
			this.summary = await api<Summary>('/api/cache/summary');
			this.summaryError = this.summary.database_corrupt ? 'corrupt' : null;
		} catch (e) {
			this.summary = null;
			this.summaryError = e instanceof ApiError && e.code === 'database_corrupt' ? 'corrupt' : 'unavailable';
		}
	}

	async loadUnknown() {
		try {
			this.unknown = await api<UnknownHost[]>('/api/admin/unknown-hosts');
		} catch {
			// not essential
		}
	}

	async setUnknown(host: string, cache: boolean) {
		await put(`/api/admin/unknown-hosts/${encodeURIComponent(host)}`, { cache });
		await this.loadUnknown();
	}

	async forgetUnknown(host: string) {
		await del(`/api/admin/unknown-hosts/${encodeURIComponent(host)}`);
		await this.loadUnknown();
	}
}

export const cache = new Cache();
