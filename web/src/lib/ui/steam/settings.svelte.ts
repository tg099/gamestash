// The admin's Steam settings (defaults for every game, requests and quotas, content servers), loaded
// once for the settings page and shared by its parts.
import { api, post, put } from '#lib/api.ts';
import { parseDecimal } from '#lib/format.ts';
import { i18n, t } from '../i18n.svelte.ts';
import { ui } from '../ui.svelte.ts';
import { steam, type Defaults, type SteamSettings } from './steam.svelte.ts';

class SteamSettingsState {
	s = $state<SteamSettings | null>(null);
	measuring = $state(false);

	async load() {
		try {
			this.s = await api<SteamSettings>('/api/steam/settings');
		} catch (e) {
			ui.fail(e);
		}
	}

	async save(p: Partial<Defaults>) {
		if (!this.s) return;
		const next = { ...this.s.defaults, ...p };
		const before = this.s.defaults;
		this.s.defaults = next;
		try {
			this.s.defaults = await put<Defaults>('/api/steam/settings', next);
			steam.load();
		} catch (e) {
			if (this.s) this.s.defaults = before;
			ui.fail(e);
		}
	}

	async saveQuota(id: number, maxBytes: number | null) {
		try {
			await put(`/api/steam/quotas/${id}`, { max_bytes: maxBytes });
			const u = this.s?.users.find((x) => x.id === id);
			if (u) u.quota = maxBytes;
			ui.say(t('toast.saved'));
		} catch (e) {
			ui.fail(e);
		}
	}

	async measure() {
		this.measuring = true;
		try {
			await post('/api/steam/cdn/measure');
			await this.load();
		} catch (e) {
			ui.fail(e);
		} finally {
			this.measuring = false;
		}
	}
}
export const steamSettings = new SteamSettingsState();

/** "12,5" → bytes; "" → null (no own value); NaN for what isn't a non-negative number */
export const gb = (v: string) => {
	if (v.trim() === '') return null;
	const n = parseDecimal(v);
	return Number.isFinite(n) && n >= 0 ? Math.round(n * 1e9) : NaN;
};
export const gbText = (b: number | null | undefined) =>
	b ? (Math.round(b / 1e8) / 10).toLocaleString(i18n.locale, { maximumFractionDigits: 1, useGrouping: false }) : '';
