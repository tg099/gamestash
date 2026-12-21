// The "extras" feature: notifications, Home Assistant, DNS check, year in review. Which sheet is open,
// and the shapes the server sends.
import { api } from '#lib/api.ts';

export type ChannelStatus = { last_sent_at: number | null; last_error_at: number | null; last_error: string | null; last_attempt_failed: boolean };
export type NotifyState = {
	ntfy: { enabled: boolean; server: string; topic: string; token: string | null };
	gotify: { enabled: boolean; server: string; token: string | null };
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

export type DnsForm = { dns_server: string; gamestash_ip: string; failover_name: string; technitium_url: string; technitium_token: string | null; guess_ip: string | null; saved: boolean; kind: string };
export type DomainResult = { name: string; status: DnsStatus; addresses: string[]; cnames: string[]; ipv6: string[] | null };
export type DnsStatus = 'ok' | 'partial' | 'elsewhere' | 'ipv6' | 'cname_only' | 'missing' | 'no_answer';

/** the DNS servers the setup page explains, in the order it lists them */
export const DNS_KINDS = ['technitium', 'pihole', 'adguard', 'dnsmasq', 'openwrt', 'unbound', 'bind', 'lancache_dns', 'gamestash'] as const;
export type DnsKind = (typeof DNS_KINDS)[number];
/** Gamestash writes the entries into these itself */
export const DNS_AUTO: readonly string[] = ['technitium', 'adguard'];

export type DnsServerStatus = {
	enabled: boolean;
	listening: boolean;
	port: number;
	error: string | null;
	forwarders: string[];
	address: string | null;
	local: number;
	forwarded: number;
	failed: number;
	refused: number;
	clients: number;
	recent_clients: string[];
};
export type DnsSetup = {
	kind: string;
	gamestash_ip: string;
	guess_ip: string | null;
	dns_server: string;
	names: number;
	platforms: number;
	file_base: string | null;
	files: Record<string, string>;
	previews: Record<string, { text: string; lines: number; cut: boolean }> | null;
	upstream: string[];
	cache_port: number;
	server: DnsServerStatus;
	server_forwarders: string;
	access: {
		technitium_url: string;
		technitium_token: string | null;
		adguard_url: string;
		adguard_user: string;
		adguard_password: string | null;
		failover_name: string;
	};
	apply: { kind: string; auto: boolean; applied_at: number | null; error: string | null; detail: string | null; failover: boolean };
	failover_default: string;
};
export type ApplyResult = { kind: string; ok: boolean; steps: { id: string; status: 'done' | 'unchanged' | 'failed'; detail: string | null }[]; at: number };
export type DnsDetected = { kind: string | null; version: string | null; technitium_url: string | null; adguard_url: string | null };
export type DnsResult = {
	checked_at: number;
	server: string;
	gamestash_ip: string;
	reachable: boolean;
	steam: DomainResult;
	platforms: { service: string; status: DnsStatus; domains: DomainResult[] }[];
	failover: { name: string; status: DnsStatus; addresses: string[]; health: string | null; failure_reason: string | null; txt: string | null } | null;
	kind: string;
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
export const CHANNEL_NAMES: Record<string, string> = { ntfy: 'ntfy', gotify: 'Gotify', discord: 'Discord', telegram: 'Telegram' };

class Extras {
	notifyOpen = $state(false);
	haOpen = $state(false);
	dnsOpen = $state(false);
	/** the DNS setup page (mounted once, opened from the home page and the settings) */
	dnsSetupOpen = $state(false);
	/** the chosen DNS server, as the settings cell shows it */
	dnsKind = $state<string | null>(null);
	reviewOpen = $state(false);
	/** shown under the rows on the settings page */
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
