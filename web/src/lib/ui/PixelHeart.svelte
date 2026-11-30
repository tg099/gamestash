<script lang="ts">
	// A heart drawn on a 7×6 pixel grid, in currentColor. `half` leaves the right half empty.
	let { half = false, empty = false, size = 14 }: { half?: boolean; empty?: boolean; size?: number } = $props();
	const ROWS = ['.XX.XX.', 'XXXXXXX', 'XXXXXXX', '.XXXXX.', '..XXX..', '...X...'];
</script>

<svg width={size} height={(size * 6) / 7} viewBox="0 0 7 6" shape-rendering="crispEdges" aria-hidden="true">
	{#each ROWS as row, y}
		{#each row as c, x}
			{#if c === 'X'}
				<rect {x} {y} width="1" height="1" fill="currentColor" opacity={empty || (half && x > 3) ? 0.22 : 1} />
			{/if}
		{/each}
	{/each}
</svg>
