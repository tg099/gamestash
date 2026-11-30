<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { manage } from './manage.svelte.ts';

	// The admin cell in the account sheet that opens "Manage storage".
</script>

<button class="cell" style:--inset="56px" onclick={() => (manage.open = true)}>
	<span class="tile-icon" style:background="var(--tile-indigo)"><Glyph name="disk" size={18} weight={2.2} /></span>
	<span class="grow">{t('manage.title')}</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
