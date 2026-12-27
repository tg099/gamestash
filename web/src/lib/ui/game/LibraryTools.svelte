<script module lang="ts">
	import type { Game } from '../steam/steam.svelte.ts';
	import type { PGame } from '../platforms/platforms.svelte.ts';

	type LibraryGame = Game | PGame;
	const matches = {
		all: () => true,
		cache: (g: LibraryGame) => g.cached > 0,
		uncached: (g: LibraryGame) => g.cached <= 0,
		follow: (g: LibraryGame) => g.follow,
		unfollowed: (g: LibraryGame) => !g.follow,
		new: (g: LibraryGame) => g.mark === 'new' || g.mark === 'suggested',
		requests: (g: LibraryGame) => 'requested' in g && !!g.requested && !g.follow
	};
	export type Filter = keyof typeof matches;
	const ids = Object.keys(matches) as Filter[];

	export function filteredGames<G extends LibraryGame>(games: G[], filter: Filter, query: string): G[] {
		const q = query.trim().toLowerCase();
		return games.filter((g) => matches[filter](g) && (!q || g.name.toLowerCase().includes(q)));
	}
</script>

<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { num, t } from '../i18n.svelte.ts';

	let { games, query = $bindable(), filter = $bindable(), layout, onlayout }: {
		games: LibraryGame[];
		query: string;
		filter: Filter;
		layout: 'grid' | 'list';
		onlayout: (layout: 'grid' | 'list') => void;
	} = $props();

	const filters = $derived(ids.map((id) => ({ id, count: games.filter(matches[id]).length })));
</script>

<div class="section tools">
	<label class="field search">
		<Glyph name="search" size={18} weight={2.2} />
		<input type="search" bind:value={query} placeholder={t('steam.search')} aria-label={t('steam.search')} />
	</label>
	<div class="chips" role="radiogroup" aria-label={t('steam.f.label')}>
		{#each filters as f (f.id)}
			{#if f.id === 'all' || f.count > 0 || filter === f.id}
				<button class="chip" role="radio" aria-checked={filter === f.id} onclick={() => (filter = f.id)}>
					{t(`steam.f.${f.id}`)} <span class="n">{num(f.count)}</span>
				</button>
			{/if}
		{/each}
	</div>
	<div class="layout" role="radiogroup" aria-label={t('steam.layout')}>
		<button class="icon-btn" role="radio" aria-checked={layout === 'grid'} onclick={() => onlayout('grid')} aria-label={t('steam.layout.grid')} title={t('steam.layout.grid')}><Glyph name="grid" size={19} weight={2} /></button>
		<button class="icon-btn" role="radio" aria-checked={layout === 'list'} onclick={() => onlayout('list')} aria-label={t('steam.layout.list')} title={t('steam.layout.list')}><Glyph name="list" size={19} weight={2} /></button>
	</div>
</div>

<style>
	.tools {
		container-type: inline-size;
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 12px;
	}
	.search {
		flex: 0 1 300px;
		min-width: 200px;
	}
	.chips {
		display: flex;
		gap: 6px;
		flex-wrap: wrap;
		flex: 1 1 0;
		min-width: 0;
	}
	.chip {
		flex: none;
		height: 34px;
		padding: 0 16px;
		border-radius: 999px;
		background: var(--ctl);
		box-shadow: var(--ctl-shadow);
		font-size: var(--f-sub);
		font-weight: 500;
		color: var(--label);
	}
	.chip .n {
		margin-left: 2px;
		color: var(--label-2);
		font-weight: 500;
		font-variant-numeric: tabular-nums;
	}
	.chip[aria-checked='true'] {
		background: var(--tint-fill);
		color: var(--on-tint);
		box-shadow: var(--fill-shadow);
	}
	.chip[aria-checked='true'] .n {
		color: inherit;
		opacity: 0.7;
	}
	.layout {
		display: flex;
		margin-left: auto;
	}
	.layout .icon-btn {
		width: 38px;
		height: 38px;
		color: var(--label-3);
	}
	.layout .icon-btn[aria-checked='true'] {
		color: var(--label);
		background: var(--fill-3);
	}
	@container (max-width: 1150px) {
		.chips {
			order: 1;
			flex-basis: 100%;
		}
	}
	@media (max-width: 720px) {
		.layout {
			display: none;
		}
		.search {
			flex: 1 1 100%;
		}
		.chip {
			font-size: var(--f-foot);
			padding: 0 10px;
		}
	}
</style>
