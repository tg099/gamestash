<script lang="ts">
	// A game's artwork from Steam's image CDN: the portrait library capsule for the grid, the wide
	// header for rows and the sheet. Missing art falls back to the other one, then to the name.
	let { game, wide = false }: { game: { name: string; capsule: string | null; header_image: string | null }; wide?: boolean } = $props();

	const sources = $derived((wide ? [game.header_image, game.capsule] : [game.capsule, game.header_image]).filter((x): x is string => !!x));
	let failed = $state(0);
	$effect(() => {
		sources;
		failed = 0;
	});
	const src = $derived(sources[failed]);
	// a wide header shown in a portrait frame sits in the middle, on a blurred copy of itself
	const letterbox = $derived(!wide && src !== undefined && src === game.header_image);
</script>

<span class="cover" class:wide>
	{#if src}
		{#if letterbox}<img class="bg" {src} alt="" aria-hidden="true" loading="lazy" />{/if}
		<img class:fit={letterbox} {src} alt="" loading="lazy" decoding="async" onerror={() => failed++} />
	{:else}
		<span class="name">{game.name}</span>
	{/if}
</span>

<style>
	.cover {
		position: relative;
		display: block;
		width: 100%;
		aspect-ratio: 2 / 3;
		overflow: hidden;
		border-radius: 14px;
		background: var(--fill-3);
		box-shadow: inset 0 0 0 0.5px var(--rim-edge);
	}
	.cover.wide {
		aspect-ratio: 460 / 215;
		border-radius: 10px;
	}
	img {
		position: absolute;
		inset: 0;
		width: 100%;
		height: 100%;
		object-fit: cover;
	}
	img.fit {
		object-fit: contain;
	}
	.bg {
		filter: blur(18px) saturate(1.3);
		transform: scale(1.3);
		opacity: 0.7;
	}
	.name {
		position: absolute;
		inset: 0;
		display: grid;
		place-items: center;
		padding: 12px;
		text-align: center;
		color: var(--label-2);
		font-size: var(--f-sub);
		font-weight: 500;
	}
</style>
