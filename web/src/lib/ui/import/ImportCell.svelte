<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import ImportSheet from './ImportSheet.svelte';
	import { importer } from './importer.svelte.ts';

	// The row in the account sheet's admin section; the sheet itself floats above (it portals to the body).
	$effect(() => {
		importer.load().catch(() => {});
	});
	const st = $derived(importer.status);
</script>

<button class="cell" style:--inset="58px" onclick={() => (importer.open = true)}>
	<span class="tile-icon" style:background="var(--tile-indigo)"><Glyph name="stash" size={19} weight={2.1} /></span>
	<span class="grow">{t('import.title')}</span>
	{#if st?.running}<span class="tag accent">{t('import.cellRunning')}</span>
	{:else if st?.completed_at}<span class="tag good">{t('import.cellDone')}</span>{/if}
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
<ImportSheet />
