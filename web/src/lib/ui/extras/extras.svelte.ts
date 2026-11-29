// The "extras" feature: notifications, Home Assistant, DNS check, year in review. Which sheet is open,
// and the shapes the server sends.
import { api } from '#lib/api.ts';

export type ChannelStatus = { last_sent_at: number | null; last_error_at: number | null; last_error: string | null };
export type NotifyState = {
	ntfy: { enabled: boolean; server: string; topic: string; token: string | null };
	discord: { enabled: boolean; webhook: string | null };
	telegram: { enabled: boolean; token: string | null; chat_id: string };
	kinds: Record<string, boolean>;
	status: Record<string, ChannelStatus>;
	suppressed: number;
};

export type HaState = {
	enabled: boolean;
	host: string;
	port: number;
	tls: boolean;
	user: string | null;
	password: string | null;
	prefix: string;
	status: { status: 'off' | 'connecting' | 'connected' | 'error'; error: string | null; detail: string | null; since: number | null; last_publish: number | null; messages: number };
	entities: { id: string; name: string }[];
};

export type DnsForm = { dns_server: string; gamestash_ip: string; failover_name: string; technitium_url: string; technitium_token: string | null; guess_ip: string | null; saved: boolean };
export type DomainResult = { name: string; status: DnsStatus; addresses: string[]; cnames: string[] };
export type DnsStatus = 'ok' | 'partial' | 'elsewhere' | 'cname_only' | 'missing' | 'no_answer';
export type DnsResult = {
	checked_at: number;
	server: string;
	gamestash_ip: string;
	reachable: boolean;
	steam: DomainResult;
	platforms: { service: string; status: DnsStatus; domains: DomainResult[] }[];
	failover: { name: string; status: DnsStatus; addresses: string[]; health: string | null; failure_reason: string | null; txt: string | null } | null;
	technitium: {
		error: string | null;
		detail: string | null;
		app: string | null;
		lan_cache_enabled: boolean | null;
		global_cache_addresses: string[] | null;
		cache_addresses: Record<string, string[]> | null;
		fallback_on_cname_target_no_answer: boolean | null;
		disabled_caches: string[] | null;
		enabled_caches: string[] | null;
	} | null;
};

export type Review = {
	year: number;
	years: number[];
	has_data: boolean;
	hit: number;
	miss: number;
	line_speed: number;
	saved_seconds: number | null;
	biggest_day: { date: string; hit: number; miss: number } | null;
	best_cache_day: { date: string; hit: number; miss: number } | null;
	busiest_month: { number: number; hit: number; miss: number } | null;
	months: { number: number; hit: number; miss: number }[];
	active_days: number;
	longest_streak: number;
	first_day: string | null;
	platforms: { service: string; hit: number; miss: number }[];
	games: { service: string; id: string | null; name: string; known: boolean; image_url: string | null; bytes: number }[];
	new_bytes: number;
	devices: number | null;
};

/** the kinds in the order the sheet lists them */
export const KINDS = ['update_cached', 'download_finished', 'game_requested', 'import_finished', 'cache_full', 'new_version', 'problem'] as const;
export const CHANNEL_NAMES: Record<string, string> = { ntfy: 'ntfy', discord: 'Discord', telegram: 'Telegram' };

class Extras {
	notifyOpen = $state(false);
	haOpen = $state(false);
	dnsOpen = $state(false);
	reviewOpen = $state(false);
	/** shown under the cells in the account sheet */
	notify = $state<NotifyState | null>(null);
	ha = $state<HaState | null>(null);

	async loadSummary() {
		try {
			[this.notify, this.ha] = await Promise.all([api<NotifyState>('/api/admin/notify'), api<HaState>('/api/admin/homeassistant')]);
		} catch {
			// only the small lines under the cells
		}
	}
}
export const extras = new Extras();

/** the year a review is about by default: last year in January, else this one */
export function reviewYear(now = new Date()) {
	return now.getMonth() === 0 ? now.getFullYear() - 1 : now.getFullYear();
}

/** December and January: the year in review is shown on the home page */
export const reviewSeason = (now = new Date()) => now.getMonth() === 11 || now.getMonth() === 0;
