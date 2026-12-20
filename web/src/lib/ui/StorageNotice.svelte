<script lang="ts">
	import { app } from '#lib/state.svelte.ts';
	import { i18n, t } from './i18n.svelte.ts';
	import Glyph from './Glyph.svelte';

	let { corrupt, retry }: { corrupt: boolean; retry: () => void } = $props();
</script>

<div class="section" role="alert">
	<div class="group">
		<div class="cell">
			<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="disk" size={18} weight={2.2} /></span>
			<div class="grow">
				<p class="strong">{t(corrupt ? 'err.database_corrupt' : 'storage.loadFailed')}</p>
				{#if corrupt && app.user?.is_admin}
					<p class="t-sub t-2">{t('storage.repair')}</p>
					<a class="text-btn" href={i18n.lang === 'de' ? 'https://github.com/tg099/gamestash/blob/main/README.de.md#datenbankreparatur' : 'https://github.com/tg099/gamestash#database-repair'} target="_blank" rel="noreferrer">{t('storage.guide')}</a>
				{:else if corrupt}
					<p class="t-sub t-2">{t('storage.contact')}</p>
				{:else}
					<button class="text-btn" onclick={retry}>{t('storage.retry')}</button>
				{/if}
			</div>
		</div>
	</div>
</div>
