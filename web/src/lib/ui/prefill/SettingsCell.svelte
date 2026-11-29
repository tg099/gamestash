<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import SettingsSheet from './SettingsSheet.svelte';

	// Account sheet, admin section: the way into "Downloads aus dem Internet".
	let open = $state(false);
</script>

<button class="cell" style:--inset="58px" onclick={() => (open = true)}>
	<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="downloads" size={18} weight={2.2} /></span>
	<span class="grow">{t('prefill.settings.title')}</span>
	<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
</button>
<SettingsSheet bind:open />
