// Interface state: navigation (tabs with real URLs), pushed pages, toasts, appearance and language.
// Data lives in lib/state.svelte.ts.
import { pushState, replaceState } from '$app/navigation';
import { put } from '#lib/api.ts';
import type { GlyphName } from './Glyph.svelte';
import { i18n, t, type Key, type LangPref } from './i18n.svelte.ts';
import { reducedMotion } from './motion.ts';
import { LOOKS as LOOK_INFO } from '#lib/themes/looks.ts';

export type Tab = 'home' | 'games' | 'downloads' | 'settings';

export const TABS: { id: Tab; label: Key; icon: GlyphName; path: string }[] = [
	{ id: 'home', label: 'tab.home', icon: 'home', path: '/' },
	{ id: 'games', label: 'tab.games', icon: 'games', path: '/games' },
	{ id: 'downloads', label: 'tab.downloads', icon: 'downloads', path: '/downloads' },
	{ id: 'settings', label: 'tab.settings', icon: 'sliders', path: '/settings' }
];

// ---------------------------------------------------------------- appearance
export type Theme = 'system' | 'light' | 'dark';
/** a theme brings its own colours, type and shapes; only "standard" takes an accent (see themes/looks.ts) */
export type Look = string;
export { LOOK_IDS as LOOKS } from '#lib/themes/looks.ts';
/** the accent: '' = the default violet, else #rrggbb */
export type Accent = string;
export interface Appearance {
	theme: Theme;
	accent: Accent;
	look: Look;
}
export const DEFAULT_APPEARANCE: Appearance = { theme: 'system', accent: '', look: 'standard' };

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
	const info = LOOK_INFO[a.look] ?? LOOK_INFO.standard;
	if (info.id === 'standard') delete root.dataset.look;
	else root.dataset.look = info.id;
	if (info.family === 'genre') root.dataset.kit = 'genre';
	else delete root.dataset.kit;
	if (a.accent && a.look === 'standard') {
		root.dataset.accent = '';
		root.style.setProperty('--ac', a.accent);
	} else {
		delete root.dataset.accent;
		root.style.removeProperty('--ac');
	}
	const bg = info.bar;
	for (const m of document.querySelectorAll<HTMLMetaElement>('meta[name="theme-color"]')) {
		m.content = a.theme === 'system' ? (m.media.includes('dark') ? bg.dark : bg.light) : bg[a.theme];
	}
}

class UI {
	phone = $state(false);
	theme = $state<Theme>('system');
	accent = $state<Accent>('');
	look = $state<Look>('standard');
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
			look: a.look && a.look in LOOK_INFO ? a.look : 'standard'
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
// `page` counts the pages pushed over the tab (lib/ui/Sheet.svelte) in that history entry.
export type NavState = { gs?: { tab: Tab; sub?: string | null }; page?: number };

export function tabFromPath(path: string): Tab {
	return TABS.find((x) => x.path !== '/' && path.startsWith(x.path))?.id ?? 'home';
}
const subFromPath = (path: string) => (path.startsWith('/settings/') ? path.slice('/settings/'.length).split('/')[0] || null : null);

const pathOf = (tab: Tab, sub?: string | null) => TABS.find((x) => x.id === tab)!.path + (tab === 'settings' && sub ? `/${sub}` : '');

class Nav {
	tab = $state<Tab>('home');
	/** the open settings area, null = the list (phone) or the first area (desktop) */
	sub = $state<string | null>(null);
	/** the settings area on screen, as the list names it (the start of a page's path) */
	areaLabel = $state('');

	init(path: string) {
		pages.reset();
		this.tab = tabFromPath(path);
		this.sub = this.tab === 'settings' ? subFromPath(path) : null;
		replaceState(pathOf(this.tab, this.sub), { gs: { tab: this.tab, sub: this.sub } } satisfies NavState);
	}

	select(tab: Tab) {
		if (tab === this.tab && pages.depth) return pages.popAll();
		if (tab === this.tab) {
			document.querySelector<HTMLElement>(`[data-tab="${tab}"] .scroller`)?.scrollTo({ top: 0, behavior: reducedMotion() ? 'auto' : 'smooth' });
			return;
		}
		this.tab = tab;
		this.#go(pathOf(tab, tab === 'settings' ? this.sub : null), { gs: { tab, sub: tab === 'settings' ? this.sub : null } });
	}

	/** a settings area (null: back to the list) */
	openSettings(sub: string | null) {
		if (this.tab === 'settings' && this.sub === sub && !pages.depth) return;
		this.tab = 'settings';
		this.sub = sub;
		this.#go(pathOf('settings', sub), { gs: { tab: 'settings', sub } });
	}

	/** pages pushed over the old place go with it: the new place takes their history entry, so Back
	 *  from it leads to where they were opened, not into a page that is gone */
	#go(path: string, state: NavState) {
		if (pages.dropAll()) replaceState(path, state);
		else pushState(path, state);
	}

	/** the history entry we are on, as SvelteKit restores it */
	get state(): NavState {
		return { gs: { tab: this.tab, sub: this.tab === 'settings' ? this.sub : null } };
	}

	/** the browser moved through history (back / forward) */
	sync(state: NavState) {
		this.tab = state.gs?.tab ?? tabFromPath(location.pathname);
		if (this.tab === 'settings') this.sub = state.gs?.sub ?? subFromPath(location.pathname);
		pages.sync(state.page ?? 0);
	}
}
export const nav = new Nav();

// ---------------------------------------------------------------- pushed pages
// A page opened over the current view (Sheet.svelte) gets a history entry of its own, so the
// browser's and Android's Back close it. Pages open and close from app state (an `open` flag), so
// this keeps history in step with them: one entry per open page, given back when it closes.
// History calls are async, so they run one at a time; each step looks again at what is open.
type PageEntry = {
	id: number;
	/** false once it is leaving (it stays in the stack until it has slid out) */
	shown: boolean;
	/** fully in place: what lies underneath can't be seen */
	covers: boolean;
	close: (instant?: boolean) => void;
	/** what the page is called in the path of the pages above it */
	label: string;
};

/** One step of a page's path: where it was opened from, and how to get back there. */
export type Crumb = { label: string; run: () => void };

/** Desktop settings: pages open beside the list of areas, which stays (the shell moves their layer). */
export const inPane = () => !ui.phone && nav.tab === 'settings';

/** The path to a page: the tab (or the settings area) and the pages it was opened from. */
export function crumbsOf(id: number): Crumb[] {
	const tab = TABS.find((x) => x.id === nav.tab)!;
	const root = nav.tab === 'settings' && nav.areaLabel ? nav.areaLabel : t(tab.label);
	return [{ label: root, run: () => pages.popAll() }, ...pages.below(id).map((p) => ({ label: p.label, run: () => pages.closeAbove(p.id) }))];
}

class Pages {
	/** bottom → top, including pages still sliding out */
	stack = $state<PageEntry[]>([]);
	/** pages in the history entry we are on */
	#hist = 0;
	#busy = false;
	#goTo = -1;
	#queued = false;
	#reset = false;
	#fallback = 0;

	constructor() {
		if (typeof window === 'undefined') return;
		window.addEventListener('popstate', () => {
			if (this.#goTo < 0) return;
			// our own step back has landed
			this.#hist = this.#goTo;
			this.#done();
		});
	}

	get depth() {
		return this.stack.filter((p) => p.shown).length;
	}
	/** something covers the tab's view completely */
	get covered() {
		return this.stack.some((p) => p.covers);
	}
	/** a page lies under another one that covers it */
	coveredAbove(id: number) {
		const i = this.stack.findIndex((p) => p.id === id);
		return i >= 0 && this.stack.slice(i + 1).some((p) => p.covers);
	}
	isTop(id: number) {
		const shown = this.stack.filter((p) => p.shown);
		return shown[shown.length - 1]?.id === id;
	}
	index(id: number) {
		return this.stack.findIndex((p) => p.id === id);
	}

	add(id: number, close: (instant?: boolean) => void, label = '') {
		const e = this.stack.find((p) => p.id === id);
		if (e) e.shown = true;
		else this.stack.push({ id, shown: true, covers: false, close, label });
		this.#schedule();
	}

	setLabel(id: number, label: string) {
		const e = this.stack.find((p) => p.id === id);
		if (e && e.label !== label) e.label = label;
	}

	/** the open pages under this one, bottom first */
	below(id: number) {
		const i = this.stack.findIndex((p) => p.id === id);
		return i < 0 ? [] : this.stack.slice(0, i).filter((p) => p.shown);
	}

	/** back to this page: the ones opened from it close */
	closeAbove(id: number) {
		const i = this.stack.findIndex((p) => p.id === id);
		const next = this.stack.slice(i + 1).find((p) => p.shown);
		next?.close();
	}

	setCovers(id: number, covers: boolean) {
		const e = this.stack.find((p) => p.id === id);
		if (e && e.covers !== covers) e.covers = covers;
	}

	/** the page is closing: pages opened from it close with it */
	hide(id: number) {
		const i = this.stack.findIndex((p) => p.id === id);
		if (i < 0 || !this.stack[i].shown) return;
		this.stack[i].shown = false;
		this.stack[i].covers = false;
		for (const p of this.stack.slice(i + 1).reverse()) if (p.shown) p.close();
		this.#schedule();
	}

	/** slid out: gone for good */
	remove(id: number) {
		const i = this.stack.findIndex((p) => p.id === id);
		if (i >= 0) this.stack.splice(i, 1);
		this.#schedule();
	}

	/** the place changes under the pages: they vanish without stepping back through history.
	 *  True if there were any (the caller then replaces their entry). */
	dropAll() {
		const open = this.stack.filter((p) => p.shown);
		if (!open.length) return false;
		this.#hist = 0;
		// a page's entry still on its way in ends up replaced as well
		if (this.#busy) this.#reset = true;
		for (const p of open.reverse()) p.close(true);
		return true;
	}

	/** back to the tab itself, one step through history */
	popAll() {
		for (const p of this.stack.filter((p) => p.shown).reverse()) p.close();
	}

	/** the history entry changed (Back / Forward, or one of our own steps arriving) */
	sync(depth: number) {
		if (this.#busy || depth === this.#hist) return;
		this.#hist = depth;
		// Back: the pages above the entry close. Forward into a page that is gone: step back again.
		for (const p of this.stack.filter((p) => p.shown).slice(depth).reverse()) p.close();
		this.#schedule();
	}

	#schedule() {
		if (this.#queued) return;
		this.#queued = true;
		queueMicrotask(() => {
			this.#queued = false;
			this.#step();
		});
	}

	/** a new app shell starts on a history entry without pages */
	reset() {
		clearTimeout(this.#fallback);
		this.#hist = 0;
		this.#busy = this.#reset = false;
		this.#goTo = -1;
	}

	#step() {
		if (this.#busy) return;
		// the app shell is gone (signed out): its pages went with it, history stays as it is
		if (!document.getElementById('gs-pages')) return;
		const want = this.depth;
		if (want > this.#hist) {
			const d = this.#hist + 1;
			this.#busy = true;
			pushState('', { ...nav.state, page: d } satisfies NavState)
				.catch(() => {})
				.finally(() => {
					this.#hist = d;
					this.#done();
				});
		} else if (want < this.#hist) {
			this.#busy = true;
			this.#goTo = want;
			history.go(want - this.#hist);
			// no entry to go back to (it can't happen, but nothing may hang on it)
			this.#fallback = window.setTimeout(() => {
				if (this.#goTo < 0) return;
				this.#hist = this.#goTo;
				this.#done();
			}, 1000);
		}
	}

	#done() {
		if (this.#reset) this.#hist = 0;
		this.#reset = false;
		clearTimeout(this.#fallback);
		this.#goTo = -1;
		this.#busy = false;
		this.#schedule();
	}
}
export const pages = new Pages();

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
