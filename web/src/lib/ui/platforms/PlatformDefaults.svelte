<script lang="ts">
	import { api, put } from '#lib/api.ts';
	import { serviceName } from '#lib/format.ts';
	import { i18n, t, type Key } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import ModePicker from '../steam/ModePicker.svelte';
	import type { Mode } from '../steam/steam.svelte.ts';
	import { optionNames, sameLanguage, type PSettings, type Service } from './platforms.svelte.ts';

	// Settings page, admins: a platform's defaults for all its games: how updates are handled and
	// which languages are loaded (Epic: for games whose language packs are known). A game's own choice wins.
	let { service, active }: { service: Service; active: boolean } = $props();
	let s = $state<PSettings | null>(null);
	const LOCALES = ['de-DE', 'en-US', 'en-GB', 'fr-FR', 'es-ES', 'es-MX', 'it-IT', 'pl-PL', 'ru-RU', 'pt-BR', 'ja-JP', 'ko-KR', 'zh-TW', 'zh-CN'];
	const languages = $derived(service === 'blizzard' || service === 'riot' || service === 'uplay' || service === 'epicgames');
	/** the platform's own spelling: Battle.net "deDE", Riot "de_DE", Ubisoft "de-DE" */
	const codeOf = (tag: string) => (service === 'blizzard' ? tag.replace('-', '') : service === 'riot' ? tag.replace('-', '_') : tag);
	const names = $derived(optionNames(LOCALES, i18n.lang));
	// nothing chosen: the platforms load German
	const chosen = (tag: string) => (s?.choices ?? ['de-DE']).some((c) => sameLanguage(c, tag));
	const MODES: Mode[] = $derived(service === 'epicgames' ? ['auto', 'played', 'ask', 'never'] : ['auto', 'ask', 'never']);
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

	function toggleLocale(tag: string) {
		if (!s) return;
		const cur = s.choices ?? [codeOf('de-DE')];
		const next = chosen(tag) ? cur.filter((c) => !sameLanguage(c, tag)) : [...cur, codeOf(tag)];
		if (next.length) save({ ...s, choices: next });
	}
</script>

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
		<ModePicker mode={s.update_mode} days={s.played_days} modes={MODES} {textOf} onchange={(m, n) => s && save({ ...s, update_mode: m, played_days: n })} />
	</section>
	{#if languages}
		<section class="section">
			<div class="section-head"><span class="caps">{t('plat.set.languages')}</span></div>
			<div class="group picks" role="group" aria-label={t('plat.set.languages')}>
				{#each LOCALES as l (l)}
					<button class="pick" aria-pressed={chosen(l)} onclick={() => toggleLocale(l)} title={l}>{names[l]}</button>
				{/each}
			</div>
			<p class="section-foot">{t('plat.set.languagesFoot', { platform: serviceName(service) })}</p>
		</section>
	{/if}
{/if}

