<script lang="ts">
	import { api, put } from '#lib/api.ts';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import ModePicker from '../steam/ModePicker.svelte';
	import type { Mode } from '../steam/steam.svelte.ts';
	import type { PSettings, Service } from './platforms.svelte.ts';

	// Settings page, admins: a platform's defaults for all its games: how updates are handled and
	// (Battle.net) which languages are loaded.
	let { service, active }: { service: Service; active: boolean } = $props();
	let s = $state<PSettings | null>(null);
	const LOCALES = ['deDE', 'enUS', 'enGB', 'frFR', 'esES', 'itIT', 'plPL', 'ruRU', 'ptBR', 'koKR', 'zhTW', 'zhCN'];
	const MODES: Mode[] = $derived(service === 'blizzard' ? ['auto', 'ask', 'never'] : ['auto', 'played', 'ask', 'never']);
	const textOf = (m: Mode) => (m === 'auto' || m === 'played' ? `plat.mode.${m}Text` : `steam.mode.${m}Text`) as Key;

	$effect(() => {
		if (!active) return;
		api<PSettings>(`/api/platforms/${service}/settings`).then((r) => (s = r), () => {});
	});

	async function save(next: PSettings) {
		const before = s;
		s = next;
		try {
			await put(`/api/platforms/${service}/settings`, next);
		} catch (e) {
			s = before;
			ui.fail(e);
		}
	}

	function toggleLocale(l: string) {
		if (!s) return;
		const cur = s.choices ?? ['deDE'];
		const next = cur.includes(l) ? cur.filter((x) => x !== l) : [...cur, l];
		if (next.length) save({ ...s, choices: next });
	}
	const localeName = (l: string) => {
		try {
			return new Intl.DisplayNames([document.documentElement.lang || 'de'], { type: 'language' }).of(l.slice(0, 2) + '-' + l.slice(2)) ?? l;
		} catch {
			return l;
		}
	};
</script>

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
		<ModePicker mode={s.update_mode} days={s.played_days} modes={MODES} {textOf} onchange={(m, n) => s && save({ ...s, update_mode: m, played_days: n })} />
		<p class="section-foot">{t('steam.set.updatesFoot')}</p>
	</section>
	{#if service === 'blizzard'}
		<section class="section">
			<div class="section-head"><span class="caps">{t('plat.set.languages')}</span></div>
			<div class="group picks" role="group" aria-label={t('plat.set.languages')}>
				{#each LOCALES as l (l)}
					<button class="pick" aria-pressed={(s.choices ?? ['deDE']).includes(l)} onclick={() => toggleLocale(l)} title={l}>{localeName(l)}</button>
				{/each}
			</div>
			<p class="section-foot">{t('plat.set.languagesFoot')}</p>
		</section>
	{/if}
{/if}

