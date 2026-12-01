<script lang="ts">
	import type { Snippet } from 'svelte';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';

	// Everything a game page rarely needs, behind one row that opens in place.
	let { open = $bindable(false), summary, children }: { open?: boolean; summary: string; children: Snippet } = $props();
</script>

<div class="section">
	<div class="group">
		<button class="cell" aria-expanded={open} onclick={() => (open = !open)}>
			<span class="tile-icon" style:background="var(--tile-grey)"><Glyph name="sliders" size={18} weight={2.2} /></span>
			<span class="grow">
				<span class="b">{t('steam.g.advanced')}</span>
				<span class="b t-foot t-2">{summary}</span>
			</span>
			<span class="chev" class:up={open}><Glyph name="chevronDown" size={18} weight={2.4} /></span>
		</button>
	</div>
</div>
{#if open}
	<div class="adv">{@render children()}</div>
{/if}

<style>
	.chev {
		transition: transform 240ms var(--ease);
	}
	.chev.up {
		transform: rotate(180deg);
	}
	.adv {
		margin-top: -8px;
	}
</style>
