<script lang="ts">
	import { api, post, put } from '#lib/api.ts';
	import { bytes, speed } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import ModePicker from './ModePicker.svelte';
	import { LANGUAGES, languageName, steam, type Defaults, type SteamSettings } from './steam.svelte.ts';

	// Admins: the rules every game follows unless it has its own, requests and quotas, and the
	// content server used for loading.
	let s = $state<SteamSettings | null>(null);
	let allLangs = $state(false);
	let measuring = $state(false);
	let quotaInput = $state<Record<number, string>>({});
	let defaultQuota = $state('');

	async function load() {
		try {
			s = await api<SteamSettings>('/api/steam/settings');
			defaultQuota = s.defaults.default_quota ? String(Math.round(s.defaults.default_quota / 1e9)) : '';
			quotaInput = Object.fromEntries(s.users.map((u) => [u.id, u.quota === null ? '' : String(Math.round(u.quota / 1e9))]));
		} catch (e) {
			ui.fail(e);
		}
	}
	$effect(() => {
		if (steam.settingsOpen) load();
	});

	async function save(p: Partial<Defaults>) {
		if (!s) return;
		const next = { ...s.defaults, ...p };
		try {
			s.defaults = await put<Defaults>('/api/steam/settings', next);
			steam.load();
		} catch (e) {
			ui.fail(e);
			load();
		}
	}
	function toggleLang(l: string) {
		if (!s) return;
		const cur = s.defaults.languages;
		const next = cur.includes(l) ? cur.filter((x) => x !== l) : [...cur, l];
		if (next.length) save({ languages: next });
	}
	function toggleOs(o: string) {
		if (!s) return;
		const cur = s.defaults.os;
		const next = cur.includes(o) ? cur.filter((x) => x !== o) : [...cur, o];
		if (next.length) save({ os: next });
	}

	const gb = (v: string) => (v.trim() === '' ? null : Math.max(0, Math.round(Number(v.replace(',', '.')) * 1e9)));

	async function saveQuota(id: number) {
		const v = gb(quotaInput[id] ?? '');
		if (v !== null && Number.isNaN(v)) return;
		try {
			await put(`/api/steam/quotas/${id}`, { max_bytes: v });
			ui.say(t('toast.saved'));
		} catch (e) {
			ui.fail(e);
		}
	}
	function saveDefaultQuota() {
		const v = gb(defaultQuota) ?? 0;
		if (!Number.isNaN(v) && s && v !== s.defaults.default_quota) save({ default_quota: v });
	}

	async function measure() {
		measuring = true;
		try {
			await post('/api/steam/cdn/measure');
			await load();
		} catch (e) {
			ui.fail(e);
		} finally {
			measuring = false;
		}
	}

	const langs = $derived(
		allLangs || !s ? LANGUAGES : LANGUAGES.filter((l) => ['german', 'english', 'french', 'spanish', 'italian', 'polish', 'russian', 'japanese'].includes(l) || s!.defaults.languages.includes(l))
	);
	const OS = ['windows', 'linux', 'macos'];
	const switches: { key: 'load_purchases' | 'suggest_from_cache' | 'preload' | 'auto_approve'; label: Key; text: Key }[] = [
		{ key: 'load_purchases', label: 'steam.set.purchases', text: 'steam.set.purchasesText' },
		{ key: 'suggest_from_cache', label: 'steam.set.suggest', text: 'steam.set.suggestText' },
		{ key: 'preload', label: 'steam.set.preload', text: 'steam.set.preloadText' }
	];
</script>

<Sheet bind:open={steam.settingsOpen} label={t('steam.set.title')}>
	{#snippet header()}
		<SheetBar title={t('steam.set.title')} confirm={{ label: t('common.done'), run: () => (steam.settingsOpen = false) }} />
	{/snippet}
	{#if s}
		<div class="set">
			<div class="section">
				<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
				<ModePicker mode={s.defaults.update_mode} days={s.defaults.played_days} onchange={(m, n) => save({ update_mode: m, played_days: n })} />
				<p class="section-foot">{t('steam.set.updatesFoot')}</p>
			</div>

			<div class="section">
				<div class="group">
					{#each switches as sw (sw.key)}
						<div class="cell">
							<span class="grow"><span class="b">{t(sw.label)}</span><span class="b t-foot t-2">{t(sw.text)}</span></span>
							<Switch checked={s.defaults[sw.key]} label={t(sw.label)} onchange={(v) => save({ [sw.key]: v })} />
						</div>
					{/each}
				</div>
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('steam.set.languages')}</span></div>
				<ul class="group">
					{#each langs as l (l)}
						<li>
							<button class="cell" role="checkbox" aria-checked={s.defaults.languages.includes(l)} onclick={() => toggleLang(l)}>
								<span class="grow">{languageName(l)}</span>
								{#if s.defaults.languages.includes(l)}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
							</button>
						</li>
					{/each}
					{#if !allLangs}
						<li><button class="cell" onclick={() => (allLangs = true)}><span class="grow tintc">{t('steam.set.moreLanguages')}</span></button></li>
					{/if}
				</ul>
				<p class="section-foot">{t('steam.set.languagesFoot')}</p>
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('steam.set.os')}</span></div>
				<ul class="group">
					{#each OS as o (o)}
						<li>
							<button class="cell" role="checkbox" aria-checked={s.defaults.os.includes(o)} onclick={() => toggleOs(o)}>
								<span class="grow">{t(`steam.os.${o}` as Key)}</span>
								{#if s.defaults.os.includes(o)}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
							</button>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('steam.set.osFoot')}</p>
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('steam.set.requests')}</span></div>
				<div class="group">
					<div class="cell">
						<span class="grow"><span class="b">{t('steam.set.autoApprove')}</span><span class="b t-foot t-2">{t('steam.set.autoApproveText')}</span></span>
						<Switch checked={s.defaults.auto_approve} label={t('steam.set.autoApprove')} onchange={(v) => save({ auto_approve: v })} />
					</div>
					<label class="cell">
						<span class="grow">{t('steam.set.defaultQuota')}</span>
						<input class="in num" inputmode="decimal" bind:value={defaultQuota} onblur={saveDefaultQuota} placeholder={t('steam.set.noLimit')} aria-label={t('steam.set.defaultQuota')} />
						<span class="unit">GB</span>
					</label>
				</div>
				<p class="section-foot">{t('steam.set.quotaFoot')}</p>
			</div>

			{#if s.users.some((u) => !u.is_admin)}
				<div class="section">
					<div class="section-head"><span class="caps">{t('steam.set.quotas')}</span></div>
					<ul class="group">
						{#each s.users.filter((u) => !u.is_admin) as u (u.id)}
							<li>
								<label class="cell">
									<span class="grow">
										<span class="b clip">{u.display_name}</span>
										<span class="b t-foot t-2">{t('steam.set.used', { used: bytes(u.used) })}</span>
									</span>
									<input class="in num" inputmode="decimal" bind:value={quotaInput[u.id]} onblur={() => saveQuota(u.id)} placeholder={t('steam.set.asDefault')} aria-label={t('steam.set.quotaFor', { name: u.display_name })} />
									<span class="unit">GB</span>
								</label>
							</li>
						{/each}
					</ul>
				</div>
			{/if}

			<div class="section">
				<div class="section-head"><span class="caps">{t('steam.set.cdn')}</span></div>
				<ul class="group">
					{#each s.cdn.hosts as h, i (h.host)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip mono host">{h.host}</span>
									{#if i === 0}<span class="b t-foot t-2">{t('steam.set.cdnUsed')}</span>{/if}
								</span>
								<span class="value t-sub">{h.bytes_per_second ? speed(h.bytes_per_second) : '–'}</span>
							</div>
						</li>
					{/each}
					<li>
						<button class="cell" onclick={measure} disabled={measuring}>
							<span class="grow tintc">{measuring ? t('steam.set.measuring') : t('steam.set.measure')}</span>
						</button>
					</li>
				</ul>
				<p class="section-foot">{s.cdn.measured_at ? t('steam.set.cdnFoot', { ago: ago(s.cdn.measured_at) }) : t('steam.set.cdnNever')}</p>
			</div>
		</div>
	{/if}
</Sheet>

<style>
	.set {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
	}
	.section {
		margin-bottom: 24px;
	}
	.tick {
		color: var(--accent-text);
	}
	.num {
		flex: 0 0 6.5em;
		text-align: right;
		font-variant-numeric: tabular-nums;
	}
	.unit {
		color: var(--label-2);
	}
	.host {
		font-size: var(--f-sub);
	}
</style>
