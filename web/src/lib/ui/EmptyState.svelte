<script lang="ts">
	import type { Snippet } from 'svelte';
	import Glyph, { type GlyphName } from './Glyph.svelte';

	// Nothing here yet: what will appear, and how it gets here. One calm block, no illustration.
	let { icon, title, text, children }: { icon: GlyphName; title: string; text: string; children?: Snippet } = $props();
</script>

<div class="empty">
	<span class="ic"><Glyph name={icon} size={30} weight={1.8} /></span>
	<p class="t-title3">{title}</p>
	<p class="t-sub t-2 txt">{text}</p>
	{@render children?.()}
</div>

<style>
	.empty {
		display: grid;
		justify-items: center;
		gap: 8px;
		margin: 8vh auto 0;
		padding: 0 24px;
		max-width: 420px;
		text-align: center;
	}
	.ic {
		display: grid;
		place-items: center;
		width: 64px;
		height: 64px;
		margin-bottom: 6px;
		border-radius: 20px;
		background: var(--fill-3);
		color: var(--label-2);
	}
	.txt {
		line-height: 1.4;
	}
</style>
