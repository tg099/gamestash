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
/** a theme brings its own colours, type and shapes; only "standard" takes an accent.
 *  'zelda' is the NES one (kept under its first id) */
export type Look = 'standard' | 'zelda' | 'alttp' | 'la' | 'oot' | 'ww' | 'tp';
export const LOOKS: Look[] = ['standard', 'zelda', 'alttp', 'la', 'oot', 'ww', 'tp'];
/** the accent: '' = the default violet, else #rrggbb */
export type Accent = string;
export interface Appearance {
	theme: Theme;
	accent: Accent;
	look: Look;
}
export const DEFAULT_APPEARANCE: Appearance = { theme: 'system', accent: '', look: 'standard' };

/** the browser bar's colour per theme */
const BG: Record<Look, { light: string; dark: string }> = {
	standard: { light: '#f5f5f7', dark: '#111113' },
	zelda: { light: '#fcd8a8', dark: '#000000' },
	alttp: { light: '#3c8a3c', dark: '#3a2448' },
	la: { light: '#9bbc0f', dark: '#0f380f' },
	oot: { light: '#dfeec2', dark: '#0b0a16' },
	ww: { light: '#5ec0f0', dark: '#0b1d3a' },
	tp: { light: '#e4dbc2', dark: '#0a0f10' }
};
const darkQuery = typeof matchMedia === 'undefined' ? null : matchMedia('(prefers-color-scheme: dark)');
let shown: Appearance | null = null;
/** the scheme in effect: html[data-scheme] lets the themes pick their light or dark side in one rule */
const schemeOf = (th: Theme) => (th === 'system' ? (darkQuery?.matches ? 'dark' : 'light') : th);
darkQuery?.addEventListener('change', () => {
	if (shown) document.documentElement.dataset.scheme = schemeOf(shown.theme);
});
const CACHE = 'gamestash.prefs'; // last known appearance/lang, so the first paint is right before the user is loaded

/** html[data-theme] forces a scheme (without it the CSS follows prefers-color-scheme),
 *  html[data-look] a theme, --ac an own accent (app.css derives light and dark shades from it) */
export function applyAppearance(a: Appearance) {
	const root = document.documentElement;
	shown = a;
	if (a.theme === 'system') delete root.dataset.theme;
	else root.dataset.theme = a.theme;
	root.dataset.scheme = schemeOf(a.theme);
	if (a.look === 'standard') delete root.dataset.look;
	else root.dataset.look = a.look;
	if (a.accent && a.look === 'standard') {
		root.dataset.accent = '';
		root.style.setProperty('--ac', a.accent);
	} else {
		delete root.dataset.accent;
		root.style.removeProperty('--ac');
	}
	const bg = BG[a.look] ?? BG.standard;
	for (const m of document.querySelectorAll<HTMLMetaElement>('meta[name="theme-color"]')) {
		m.content = a.theme === 'system' ? (m.media.includes('dark') ? bg.dark : bg.light) : bg[a.theme];
	}
}

class UI {
	phone = $state(false);
	theme = $state<Theme>('system');
	accent = $state<Accent>('');
	look = $state<Look>('standard');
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

	get appearance(): Appearance {
		return { theme: this.theme, accent: this.accent, look: this.look };
	}

	/** what we knew last time (appearance, language), until the signed-in user arrives */
	loadCached() {
		try {
			const c = JSON.parse(localStorage.getItem(CACHE) ?? '{}');
			this.applyPrefs({ ...DEFAULT_APPEARANCE, ...c }, c.lang ?? 'system');
		} catch {
			this.applyPrefs(DEFAULT_APPEARANCE, 'system');
		}
	}

	applyPrefs(a: Partial<Appearance>, lang: LangPref) {
		const next: Appearance = {
			theme: a.theme || 'system',
			accent: a.accent ?? '',
			look: a.look && LOOKS.includes(a.look) ? a.look : 'standard'
		};
		this.theme = next.theme;
		this.accent = next.accent;
		this.look = next.look;
		applyAppearance(next);
		i18n.set(lang);
		try {
			localStorage.setItem(CACHE, JSON.stringify({ ...next, lang }));
		} catch {
			/* only a cache */
		}
	}

	/** stored with the user's account, so it follows them to every device */
	#setAppearance(change: Partial<Appearance>) {
		const next = { ...this.appearance, ...change };
		const doc = document as Document & { startViewTransition?: (cb: () => void) => unknown };
		const apply = () => this.applyPrefs(next, i18n.pref);
		if (!reducedMotion() && doc.startViewTransition) doc.startViewTransition(apply);
		else apply();
		put('/api/auth/me', change).catch(() => this.say(t('err.notSaved'), 'alert', 'fault'));
	}

	setTheme(th: Theme) {
		if (th !== this.theme) this.#setAppearance({ theme: th });
	}

	setLook(look: Look) {
		if (look !== this.look) this.#setAppearance({ look });
	}

	/** live while dragging the colour picker: shown at once, saved by setAccent */
	previewAccent(accent: Accent) {
		applyAppearance({ ...this.appearance, accent });
	}

	setAccent(accent: Accent) {
		if (accent === this.accent) return this.previewAccent(accent);
		this.applyPrefs({ ...this.appearance, accent }, i18n.pref);
		put('/api/auth/me', { accent }).catch(() => this.say(t('err.notSaved'), 'alert', 'fault'));
	}

	setLang(l: LangPref) {
		if (l === i18n.pref) return;
		this.applyPrefs(this.appearance, l);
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
