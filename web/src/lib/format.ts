import { i18n, num, t } from './ui/i18n.svelte.ts';

export { num };

/** platform names as people know them (keys from the cache-domains list) */
const SERVICE: Record<string, string> = {
	steam: 'Steam',
	blizzard: 'Battle.net',
	epicgames: 'Epic Games',
	riot: 'Riot Games',
	origin: 'EA',
	uplay: 'Ubisoft',
	rockstar: 'Rockstar',
	wsus: 'Windows Update',
	xboxlive: 'Xbox',
	sony: 'PlayStation',
	nintendo: 'Nintendo',
	wargaming: 'Wargaming',
	arenanet: 'Guild Wars 2',
	bsg: 'Escape from Tarkov',
	cod: 'Call of Duty',
	daybreak: 'Daybreak',
	frontier: 'Frontier',
	neverwinter: 'Neverwinter',
	nexusmods: 'Nexus Mods',
	pathofexile: 'Path of Exile',
	renegadex: 'Renegade X',
	square: 'Square Enix',
	teso: 'Elder Scrolls Online',
	warframe: 'Warframe',
	cityofheroes: 'City of Heroes',
	blur: 'Blur',
	test: 'LanCache-Test'
};
export const serviceName = (s: string) => (s === 'other' ? t('service.other') : (SERVICE[s] ?? s));

const nf = (n: number, digits: number) => n.toLocaleString(i18n.locale, { maximumFractionDigits: digits, minimumFractionDigits: 0 });

/** bytes in decimal units like Windows and Steam show them: 812 MB, 1,4 GB, 1,62 TB */
export function bytes(n: number | null | undefined): string {
	const v = Math.max(0, n ?? 0);
	if (v < 1e6) return `${nf(v / 1e3, 0)} KB`;
	if (v < 1e9) return `${nf(v / 1e6, v < 1e7 ? 1 : 0)} MB`;
	if (v < 1e12) return `${nf(v / 1e9, v < 1e10 ? 2 : 1)} GB`;
	return `${nf(v / 1e12, 2)} TB`;
}

/** a transfer rate: 240 MB/s, 3,1 MB/s, 850 KB/s */
export function speed(bytesPerSecond: number): string {
	const v = Math.max(0, bytesPerSecond);
	if (v < 1e6) return `${nf(v / 1e3, 0)} KB/s`;
	return `${nf(v / 1e6, v < 1e7 ? 1 : 0)} MB/s`;
}

/** a line speed the way internet contracts state it: 36 Mbit/s */
export const mbit = (bytesPerSecond: number) => `${nf((bytesPerSecond * 8) / 1e6, bytesPerSecond < 1.25e6 ? 1 : 0)} Mbit/s`;

/** waiting time saved: 25 Min., 3,5 Std., 2,1 Tage */
export function waited(seconds: number): string {
	const s = Math.max(0, seconds);
	const mins = Math.max(1, Math.round(s / 60));
	if (mins < 60) return t('dur.min', { n: nf(mins, 0) });
	if (s < 86400 * 2) return t('dur.h', { n: nf(s / 3600, s < 36000 ? 1 : 0) });
	return t('dur.d', { n: nf(s / 86400, 1) });
}

/**
 * A number as people type it: "1,5" and "1.5" are one and a half; "1.900" in German and "1,900" in English are
 * a thousand nine hundred; spaces don't count. NaN if it isn't a number.
 */
export function parseDecimal(text: string): number {
	let v = text.replace(/[\s\u00a0\u202f']/g, '');
	if (!v) return NaN;
	const dot = v.lastIndexOf('.');
	const comma = v.lastIndexOf(',');
	const thousands = (sep: string) => new RegExp(`^-?\\d{1,3}(\\${sep}\\d{3})+$`).test(v);
	if (dot >= 0 && comma >= 0) v = dot > comma ? v.replace(/,/g, '') : v.replace(/\./g, '').replace(',', '.');
	else if (comma >= 0) v = !i18n.locale.startsWith('de') && thousands(',') ? v.replace(/,/g, '') : v.replace(',', '.');
	else if (dot >= 0 && i18n.locale.startsWith('de') && thousands('.')) v = v.replace(/\./g, '');
	return /^-?\d*\.?\d+$/.test(v) || /^-?\d+\.?$/.test(v) ? Number(v) : NaN;
}

export const percent = (part: number, whole: number) => (whole > 0 ? `${nf((part / whole) * 100, 0)} %` : '–');
