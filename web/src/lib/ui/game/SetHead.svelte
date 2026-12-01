<script lang="ts">
	import { t } from '../i18n.svelte.ts';

	// Heading of one of a game's own settings; while it differs from all games, a way back to them.
	let { label, own = false, onreset }: { label: string; own?: boolean; onreset?: () => void } = $props();
</script>

<div class="section-head">
	<span class="caps">{label}</span>
	{#if own && onreset}<button class="text-btn reset" onclick={onreset}>{t('steam.g.reset')}</button>{/if}
</div>

<style>
	.section-head {
		min-height: 32px;
	}
	.reset {
		min-height: 32px;
		padding: 0 12px;
		font-size: var(--f-sub);
		font-weight: 600;
	}
</style>
