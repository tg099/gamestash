<script lang="ts">
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import ModePicker from './ModePicker.svelte';
	import { steamSettings } from './settings.svelte.ts';
	import { LANGUAGES, languageName } from './steam.svelte.ts';

	// Settings page, admins: what every Steam game follows unless it has its own settings.
	const s = $derived(steamSettings.s);
	let allLangs = $state(false);

	const COMMON = ['german', 'english', 'french', 'spanish', 'italian', 'polish', 'russian', 'japanese'];
	const langs = $derived(allLangs || !s ? LANGUAGES : LANGUAGES.filter((l) => COMMON.includes(l) || s.defaults.languages.includes(l)));
	const OS = ['windows', 'linux', 'macos'];
	const switches: { key: 'load_purchases' | 'suggest_from_cache' | 'preload'; label: Key; text: Key }[] = [
		{ key: 'load_purchases', label: 'steam.set.purchases', text: 'steam.set.purchasesText' },
		{ key: 'preload', label: 'steam.set.preload', text: 'steam.set.preloadText' },
		{ key: 'suggest_from_cache', label: 'steam.set.suggest', text: 'steam.set.suggestText' }
	];

	function toggle(list: 'languages' | 'os', v: string) {
		if (!s) return;
		const cur = s.defaults[list];
		const next = cur.includes(v) ? cur.filter((x) => x !== v) : [...cur, v];
		if (next.length) steamSettings.save({ [list]: next });
	}
</script>

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
		<ModePicker mode={s.defaults.update_mode} days={s.defaults.played_days} onchange={(m, n) => steamSettings.save({ update_mode: m, played_days: n })} />
		<p class="section-foot">{t('steam.set.updatesFoot')}</p>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.more')}</span></div>
		<div class="group">
			{#each switches as sw (sw.key)}
				<div class="cell">
					<span class="grow"><span class="b">{t(sw.label)}</span><span class="b t-foot t-2">{t(sw.text)}</span></span>
					<Switch checked={s.defaults[sw.key]} label={t(sw.label)} onchange={(v) => steamSettings.save({ [sw.key]: v })} />
				</div>
			{/each}
		</div>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.languages')}</span></div>
		<div class="group picks" role="group" aria-label={t('steam.set.languages')}>
			{#each langs as l (l)}
				<button class="pick" aria-pressed={s.defaults.languages.includes(l)} onclick={() => toggle('languages', l)}>{languageName(l)}</button>
			{/each}
			{#if !allLangs}<button class="pick more" onclick={() => (allLangs = true)}>{t('steam.set.moreLanguages')}</button>{/if}
		</div>
		<p class="section-foot">{t('steam.set.languagesFoot')}</p>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.os')}</span></div>
		<div class="group picks" role="group" aria-label={t('steam.set.os')}>
			{#each OS as o (o)}
				<button class="pick" aria-pressed={s.defaults.os.includes(o)} onclick={() => toggle('os', o)}>{t(`steam.os.${o}` as Key)}</button>
			{/each}
		</div>
		<p class="section-foot">{t('steam.set.osFoot')}</p>
	</section>
{/if}

