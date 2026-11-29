<script lang="ts">
	import { cache } from '#lib/cache.svelte.ts';
	import EmptyState from '../EmptyState.svelte';
	import Page from '../Page.svelte';
	import PlatformBars from '../PlatformBars.svelte';
	import { t } from '../i18n.svelte.ts';

	// Until the store knows the games by name (Steam account linking), the cache is shown per platform.
	const s = $derived(cache.summary);
</script>

<Page title={t('tab.games')} avatar>
	{#if s && s.services.length}
		<div class="section">
			<div class="section-head"><h2>{t('games.byPlatform')}</h2></div>
			<PlatformBars services={s.services} total={s.used_bytes} />
			<p class="section-foot">{t('games.namesSoon')}</p>
		</div>
	{:else}
		<EmptyState icon="games" title={t('games.empty')} text={t('games.emptyText')} />
	{/if}
</Page>
