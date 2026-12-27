import { bytes } from '#lib/format.ts';
import { i18n, t } from '../i18n.svelte.ts';
import type { Game } from './steam.svelte.ts';

export type Tone = 'good' | 'part' | 'empty';
type CacheInfo = Pick<Game, 'size' | 'cached' | 'complete' | 'exact'>;

/** A small but real gap can disappear when both sizes round to the same GB value. */
export function missingSize(size: number, cached: number): string {
	const missing = size - cached;
	return missing < 1000 ? `${missing.toLocaleString(i18n.locale)} B` : bytes(missing);
}

/** "Vollständig" / "87 %" / "Nicht im Cache", with the tone of the little meter */
export function cacheStatus(g: CacheInfo): { text: string; tone: Tone } {
	if (g.complete || (g.size > 0 && g.cached >= g.size)) return { text: t('steam.st.complete'), tone: 'good' };
	if (g.cached <= 0) return { text: t('steam.st.none'), tone: 'empty' };
	// size not known yet (never checked): how much is there, not a made-up share
	if (g.size <= 0) return { text: t('steam.st.some', { size: bytes(g.cached) }), tone: 'part' };
	// never "100 %" for something that isn't complete, never "0 %" for something that has begun
	const p = `${Math.min(99, Math.max(1, Math.floor((g.cached / g.size) * 100))).toLocaleString(i18n.locale)} %`;
	return { text: g.exact ? p : t('steam.st.about', { p }), tone: 'part' };
}

/** one line under a cover: status and size */
export function statusLine(g: CacheInfo): string {
	const s = cacheStatus(g);
	if (s.tone === 'part' && g.exact && g.size > 0 && g.cached / g.size >= 0.99)
		return t('steam.st.missing', { missing: missingSize(g.size, g.cached) });
	return g.size > 0 ? `${s.text} · ${bytes(g.size)}` : s.text;
}

export function when(ts: number | null | undefined): string {
	if (!ts) return '–';
	const d = new Date(ts * 1000);
	const days = (d.getTime() - Date.now()) / 86400000;
	const opts: Intl.DateTimeFormatOptions =
		Math.abs(days) < 6 ? { weekday: 'short', hour: '2-digit', minute: '2-digit' } : { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' };
	return d.toLocaleString(i18n.locale, opts);
}
