// What a game page (Steam, Epic, Battle.net) says about the cache in one line, and its actions.
import { bytes } from '#lib/format.ts';
import { t } from '../i18n.svelte.ts';
import { missingSize, type Tone } from '../steam/status.ts';

export type Action = { label: string; run: () => void; fill?: boolean; disabled?: boolean };

/**
 * "Vollständig im Cache · 12,6 GB", "Nicht im Cache · 12,6 GB", "8,1 von 12,6 GB im Cache".
 * `unknown`: the size was never worked out (platforms), so there is nothing to compare with.
 */
export function cacheLine(g: { size: number; cached: number; complete: boolean; exact: boolean }, unknown?: string): { text: string; tone: Tone } {
	const size = g.size > 0 ? ` · ${bytes(g.size)}` : '';
	if (g.complete || (g.size > 0 && g.cached >= g.size)) return { text: t('steam.g.full') + size, tone: 'good' };
	if (g.cached <= 0) return { text: unknown ?? t('steam.st.none') + size, tone: 'empty' };
	if (g.size <= 0) return { text: t('steam.st.some', { size: bytes(g.cached) }), tone: 'part' };
	const v = { cached: bytes(g.cached), size: bytes(g.size) };
	if (v.cached === v.size || g.cached / g.size >= 0.99)
		return { text: t(g.exact ? 'steam.g.missing' : 'steam.g.aboutMissing', { missing: missingSize(g.size, g.cached), size: v.size }), tone: 'part' };
	return { text: g.exact ? t('steam.g.ofSize', v) : t('steam.g.aboutOf', v), tone: 'part' };
}
