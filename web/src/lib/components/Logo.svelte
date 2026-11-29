<script lang="ts">
	let { size = 32 }: { size?: number } = $props();
</script>

<!-- Gamestash: an arrow in the accent drops into a grey box – it's stashed. Flat colours, no gradients.
     A wide tile-coloured stroke under the arrow cuts a gap into the box's lid where it passes, like
     the crossing curves in Crossfade's mark. Colours follow the theme (--mark-* in app.css). -->
<svg class="logo" width={size} height={size} viewBox="0 0 32 32" aria-hidden="true">
	<rect class="tile" x="0.25" y="0.25" width="31.5" height="31.5" rx="8.75" />
	<path class="box" d="M7.5 15.5v6.2a2.3 2.3 0 0 0 2.3 2.3h12.4a2.3 2.3 0 0 0 2.3-2.3v-6.2M7.5 15.5h17" />
	<path class="gap" d="M16 7v11.5" />
	<path class="in" d="M16 7v11.5M12.2 14.8 16 18.6l3.8-3.8" />
</svg>

<style>
	.logo {
		flex: none;
		display: block;
		filter: drop-shadow(0 2px 5px rgb(0 0 0 / 0.18));
	}
	.tile {
		fill: var(--mark-bg);
		stroke: var(--mark-rim);
		stroke-width: 0.5;
	}
	path {
		fill: none;
		stroke-width: 3;
		stroke-linecap: round;
		stroke-linejoin: round;
	}
	.box {
		stroke: var(--mark-out);
	}
	.gap {
		stroke: var(--mark-bg);
		stroke-width: 6.4;
	}
	.in {
		stroke: var(--mark-in);
	}
</style>
