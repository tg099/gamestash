<script lang="ts">
	import type { Snippet } from 'svelte';
	import { settled } from '#lib/api.ts';

	// Content that fills in from several requests stays hidden until they are back, then shows at
	// once: nothing moves under the reader's eyes while rows and boxes arrive one after another.
	// Takes no room of its own (display: contents); key it to show a new area the same way.
	let { children }: { children: Snippet } = $props();

	let shown = $state(false);
	$effect(() => {
		let live = true;
		settled().then(() => live && (shown = true));
		return () => (live = false);
	});
</script>

<div class="settle" class:shown aria-busy={!shown}>{@render children()}</div>

<style>
	.settle {
		display: contents;
	}
	/* only ever hides: once shown it inherits, so a parked tab stays hidden */
	.settle:not(.shown) {
		visibility: hidden;
	}
</style>
