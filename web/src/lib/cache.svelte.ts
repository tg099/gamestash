// The cache as the UI sees it: totals (polled while the app is open) and the live view (server-sent events).
import { api, del, put } from './api.ts';

export type Bytes = { hit: number; miss: number };
export type Summary = {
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

class Cache {
	summary = $state<Summary | null>(null);
	live = $state<Live | null>(null);
	unknown = $state<UnknownHost[]>([]);
	#events: EventSource | null = null;
	#timer = 0;

	/** while signed in: totals every 15 s, live view as it happens */
	start(admin: boolean) {
		this.stop();
		const load = () => {
			this.load();
			if (admin) this.loadUnknown();
		};
		load();
		this.#timer = window.setInterval(load, 15000);
		if (typeof EventSource === 'undefined') return;
		const es = new EventSource('/api/cache/live');
		es.onmessage = (m) => {
			try {
				this.live = JSON.parse(m.data);
			} catch {
				/* a broken frame: the next one comes in a second */
			}
		};
		this.#events = es;
	}

	stop() {
		clearInterval(this.#timer);
		this.#events?.close();
		this.#events = null;
	}

	async load() {
		try {
			this.summary = await api<Summary>('/api/cache/summary');
		} catch {
			// shown again with the next poll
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
