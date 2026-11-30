// Interface state: navigation (tabs with real URLs), sheets, toasts, appearance and language.
// Data lives in lib/state.svelte.ts.
import { pushState, replaceState } from '$app/navigation';
import { put } from '#lib/api.ts';
import type { GlyphName } from './Glyph.svelte';
import { i18n, t, type Key, type LangPref } from './i18n.svelte.ts';
import { reducedMotion } from './motion.ts';

export type Tab = 'home' | 'games' | 'downloads' | 'settings';

export const TABS: { id: Tab; label: Key; icon: GlyphName; path: string }[] = [
	{ id: 'home', label: 'tab.home', icon: 'home', path: '/' },
	{ id: 'games', label: 'tab.games', icon: 'games', path: '/games' },
	{ id: 'downloads', label: 'tab.downloads', icon: 'downloads', path: '/downloads' },
	{ id: 'settings', label: 'tab.settings', icon: 'sliders', path: '/settings' }
];

// ---------------------------------------------------------------- appearance
export type Theme = 'system' | 'light' | 'dark';
const BG = { light: '#f5f5f7', dark: '#111113' };
const CACHE = 'gamestash.prefs'; // last known theme/lang, so the first paint is right before the user is loaded

/** html[data-theme] forces a scheme; without it the CSS follows prefers-color-scheme */
export function applyTheme(th: Theme) {
	const root = document.documentElement;
	if (th === 'system') delete root.dataset.theme;
	else root.dataset.theme = th;
	for (const m of document.querySelectorAll<HTMLMetaElement>('meta[name="theme-color"]')) {
		m.content = th === 'system' ? (m.media.includes('dark') ? BG.dark : BG.light) : BG[th];
	}
}

class UI {
	phone = $state(false);
	theme = $state<Theme>('system');
	/** open sheets bottom → top, with their presentation progress 0…1 */
	sheets = $state<{ id: number; p: number; h?: number }[]>([]);
	toast = $state<{ id: number; text: string; icon: GlyphName; tone: 'good' | 'info' | 'fault'; undo?: () => void } | null>(null);
	/** null = closed, 0 = new user, else user id */
	userEditing = $state<number | null>(null);
	userOpen = $state(false);
	passwordOpen = $state(false);
	/** one app-wide confirmation for destructive actions */
	ask = $state<{ title: string; message?: string; label: string; run: () => void } | null>(null);
	#toastTimer = 0;

	/** what we knew last time (theme, language), until the signed-in user arrives */
	loadCached() {
		try {
			const c = JSON.parse(localStorage.getItem(CACHE) ?? '{}');
			this.applyPrefs(c.theme ?? 'system', c.lang ?? 'system');
		} catch {
			this.applyPrefs('system', 'system');
		}
	}

	applyPrefs(theme: Theme, lang: LangPref) {
		this.theme = theme;
		applyTheme(theme);
		i18n.set(lang);
		try {
			localStorage.setItem(CACHE, JSON.stringify({ theme, lang }));
		} catch {
			/* only a cache */
		}
	}

	/** stored with the user's account, so it follows them to every device */
	setTheme(th: Theme) {
		if (th === this.theme) return;
		const doc = document as Document & { startViewTransition?: (cb: () => void) => unknown };
		const apply = () => this.applyPrefs(th, i18n.pref);
		if (!reducedMotion() && doc.startViewTransition) doc.startViewTransition(apply);
		else apply();
		put('/api/auth/me', { theme: th }).catch(() => this.say(t('err.notSaved'), 'alert', 'fault'));
	}

	setLang(l: LangPref) {
		if (l === i18n.pref) return;
		this.applyPrefs(this.theme, l);
		put('/api/auth/me', { lang: l }).catch(() => this.say(t('err.notSaved'), 'alert', 'fault'));
	}

	/** feedback; with `undo` the toast offers "Undo" and stays a little longer */
	say(text: string, icon: GlyphName = 'check', tone: 'good' | 'info' | 'fault' = 'good', undo?: () => void) {
		clearTimeout(this.#toastTimer);
		this.toast = { id: Date.now(), text, icon, tone, undo };
		this.#toastTimer = window.setTimeout(() => (this.toast = null), undo ? 5000 : tone === 'fault' ? 7000 : 3200);
	}
	fail(e: unknown) {
		this.say((e as Error)?.message || t('err.generic'), 'alert', 'fault');
	}

	editUser(id: number | 0) {
		this.userEditing = id;
		this.userOpen = true;
	}

	/** everything that floats over the app goes away (signed out, session ended) */
	closeAll() {
		this.userOpen = this.passwordOpen = false;
		this.ask = null;
	}
}
export const ui = new UI();

// ---------------------------------------------------------------- navigation
// One view per tab for now; every tab has a URL, so reloads and the back button agree.
// Tab changes are shallow (SvelteKit pushState): the tab travels in the history entry's state.
// The settings tab has one page per area (/settings/storage …); `sub` is that area.
export type NavState = { gs?: { tab: Tab; sub?: string | null } };

export function tabFromPath(path: string): Tab {
	return TABS.find((x) => x.path !== '/' && path.startsWith(x.path))?.id ?? 'home';
}
const subFromPath = (path: string) => (path.startsWith('/settings/') ? path.slice('/settings/'.length).split('/')[0] || null : null);

const pathOf = (tab: Tab, sub?: string | null) => TABS.find((x) => x.id === tab)!.path + (tab === 'settings' && sub ? `/${sub}` : '');

class Nav {
	tab = $state<Tab>('home');
	/** the open settings area, null = the list (phone) or the first area (desktop) */
	sub = $state<string | null>(null);

	init(path: string) {
		this.tab = tabFromPath(path);
		this.sub = this.tab === 'settings' ? subFromPath(path) : null;
		replaceState(pathOf(this.tab, this.sub), { gs: { tab: this.tab, sub: this.sub } } satisfies NavState);
	}

	select(tab: Tab) {
		if (tab === this.tab) {
			document.querySelector<HTMLElement>(`[data-tab="${tab}"] .scroller`)?.scrollTo({ top: 0, behavior: reducedMotion() ? 'auto' : 'smooth' });
			return;
		}
		this.tab = tab;
		pushState(pathOf(tab, tab === 'settings' ? this.sub : null), { gs: { tab, sub: tab === 'settings' ? this.sub : null } } satisfies NavState);
	}

	/** a settings area (null: back to the list) */
	openSettings(sub: string | null) {
		if (this.tab === 'settings' && this.sub === sub) return;
		this.tab = 'settings';
		this.sub = sub;
		pushState(pathOf('settings', sub), { gs: { tab: 'settings', sub } } satisfies NavState);
	}

	/** the browser moved through history (back / forward) */
	sync(state: NavState) {
		this.tab = state.gs?.tab ?? tabFromPath(location.pathname);
		if (this.tab === 'settings') this.sub = state.gs?.sub ?? subFromPath(location.pathname);
	}
}
export const nav = new Nav();

// ---------------------------------------------------------------- helpers

/** relative time from a unix timestamp in seconds */
export function ago(ts: number | null | undefined) {
	if (!ts) return t('ago.never');
	const m = Math.round((Date.now() / 1000 - ts) / 60);
	if (m < 1) return t('ago.now');
	if (m < 60) return t('ago.min', { n: m });
	const h = Math.round(m / 60);
	if (h < 24) return t('ago.h', { n: h });
	const d = Math.round(h / 24);
	return d === 1 ? t('ago.yesterday') : t('ago.d', { n: d });
}

export async function copyText(text: string) {
	try {
		await navigator.clipboard.writeText(text);
		ui.say(t('common.copied'), 'copy');
	} catch {
		ui.say(t('common.copyFailed'), 'alert', 'info');
	}
}

/** a stable hue per user for their avatar */
export function userHue(id: string | number): number {
	let h = 2166136261;
	const s = String(id);
	for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
	return (h >>> 0) % 360;
}
