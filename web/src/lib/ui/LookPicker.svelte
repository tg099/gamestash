<script lang="ts">
	import { CATS, LOOK_LIST, type Cat, type LookInfo } from '#lib/themes/looks.ts';
	import Glyph from './Glyph.svelte';
	import { i18n, t } from './i18n.svelte.ts';
	import { ui } from './ui.svelte.ts';

	// The themes page: every theme by category, a search over name, genre and category, and chips
	// to show one category. Each preview shows the light side top left and the dark side bottom
	// right. Saved per user.
	let query = $state('');
	let only = $state<Cat | 'all'>('all');

	const name = (l: LookInfo) => (l.id === 'standard' ? t('look.standard') : l.name);
	const catLabel = (c: { de: string; en: string }) => c[i18n.lang];
	/** lower case without accents, so "pokemon" finds "Pokémon" */
	const fold = (s: string) => s.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

	const words = $derived(fold(query).split(/\s+/).filter(Boolean));
	const found = $derived(
		LOOK_LIST.filter((l) => {
			if (!words.length) return true;
			const cat = CATS.find((c) => c.id === l.cat)!;
			const hay = fold([name(l), l.genre?.de, l.genre?.en, cat.de, cat.en].join(' '));
			return words.every((w) => hay.includes(w));
		})
	);
	const count = (c: Cat) => found.filter((l) => l.cat === c).length;
	const sections = $derived(CATS.filter((c) => (only === 'all' || only === c.id) && count(c.id) > 0));

	/** a side of the preview as CSS variables */
	function vars(side: LookInfo['light']) {
		const [bg, hud, panel, ink, acc, rad = '4px', frame = 'none'] = side;
		return `--bg:${bg};--hud:${hud};--panel:${panel};--ink:${ink};--acc:${acc};--rad:${rad};--frame:${frame}`;
	}
</script>

{#snippet screen(side: LookInfo['light'])}
	<span class="screen" style={vars(side)}>
		<span class="hud"></span>
		<span class="panel"><span class="acc"></span><span class="ln"></span></span>
		<span class="panel"><span class="ln"></span><span class="ln short"></span></span>
	</span>
{/snippet}

<div class="bar">
	<label class="field search">
		<Glyph name="search" size={18} weight={2.2} />
		<input type="search" bind:value={query} placeholder={t('look.search')} aria-label={t('look.search')} />
	</label>
	<div class="chips" role="radiogroup" aria-label={t('look.cats')}>
		<button type="button" class="chip" role="radio" aria-checked={only === 'all'} onclick={() => (only = 'all')}>
			{t('look.all')} <span class="n">{found.length}</span>
		</button>
		{#each CATS as c (c.id)}
			{#if count(c.id) > 0 || only === c.id}
				<button type="button" class="chip" role="radio" aria-checked={only === c.id} onclick={() => (only = only === c.id ? 'all' : c.id)}>
					{catLabel(c)} <span class="n">{count(c.id)}</span>
				</button>
			{/if}
		{/each}
	</div>
</div>

{#each sections as c (c.id)}
	<section class="section">
		<div class="section-head"><span class="caps">{catLabel(c)}</span></div>
		<div class="group">
			<div class="grid" role="radiogroup" aria-label={catLabel(c)}>
				{#each found.filter((l) => l.cat === c.id) as look (look.id)}
					{@const on = ui.look === look.id}
					<button type="button" class="opt" role="radio" aria-checked={on} data-v={look.id} onclick={() => ui.setLook(look.id)}>
						<span class="preview" class:on style:--user-accent={ui.accent || '#6a5ae0'}>
							<span class="split">
								<span class="half">{@render screen(look.light)}</span>
								<span class="half r">{@render screen(look.dark)}</span>
							</span>
						</span>
						<span class="tlabel">{name(look)}</span>
						{#if look.genre}<span class="genre">{look.genre[i18n.lang]}</span>{/if}
						<span class="radio" class:on aria-hidden="true">{#if on}<Glyph name="check" size={14} weight={3.2} />{/if}</span>
					</button>
				{/each}
			</div>
		</div>
	</section>
{:else}
	<p class="none t-sub t-2">{t('look.none')}</p>
{/each}
<p class="section-foot">{t('account.lookHint')}</p>

<style>
	.bar {
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 10px 12px;
		margin-bottom: 20px;
	}
	.search {
		flex: 0 1 300px;
		min-width: 200px;
	}
	.chips {
		display: flex;
		flex-wrap: wrap;
		gap: 6px;
		flex: 1 1 auto;
		min-width: 0;
	}
	.chip {
		flex: none;
		height: 34px;
		padding: 0 14px;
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
	@media (max-width: 720px) {
		.search {
			flex: 1 1 100%;
		}
		.chips {
			flex-wrap: nowrap;
			overflow-x: auto;
			scrollbar-width: none;
			margin: 0 -16px;
			padding: 0 16px;
		}
		.chips::-webkit-scrollbar {
			display: none;
		}
	}
	.none {
		padding: 24px 16px;
		text-align: center;
	}

	.grid {
		display: grid;
		grid-template-columns: repeat(auto-fill, minmax(92px, 1fr));
		gap: 18px 10px;
		padding: 16px;
	}
	.opt {
		display: grid;
		justify-items: center;
		align-content: start;
		gap: 6px;
		border-radius: 18px;
	}
	.preview {
		position: relative;
		width: min(100%, 96px);
		aspect-ratio: 0.56;
		border-radius: 16px;
		padding: 3px;
		box-shadow: 0 0 0 1px var(--sep);
		transition:
			box-shadow 260ms var(--ease),
			transform 420ms var(--ease);
	}
	.opt:active .preview {
		transform: scale(0.95);
		transition-duration: 90ms;
	}
	.preview.on {
		box-shadow: 0 0 0 2.5px var(--tint-fill);
	}
	.split {
		position: relative;
		display: block;
		height: 100%;
		border-radius: 13px;
		overflow: hidden;
	}
	.half {
		position: absolute;
		inset: 0;
	}
	.half.r {
		clip-path: polygon(100% 0, 100% 100%, 0 100%);
	}

	/* a tiny screen in the theme's own fixed colours: a status strip and two boxes */
	.screen {
		display: grid;
		align-content: start;
		gap: 7%;
		height: 100%;
		background: var(--bg);
		overflow: hidden;
	}
	.hud {
		height: 15%;
		background: var(--hud);
	}
	.panel {
		display: grid;
		gap: 5px;
		margin: 0 10%;
		padding: 9% 8%;
		background: var(--panel);
		border-radius: var(--rad);
		box-shadow: var(--frame);
	}
	.acc {
		height: 9px;
		border-radius: calc(var(--rad) / 2);
		background: var(--acc);
	}
	.ln {
		height: 3px;
		border-radius: 1px;
		background: var(--ink);
		opacity: 0.55;
	}
	.ln.short {
		width: 55%;
	}

	.tlabel {
		font-size: var(--f-foot);
		font-weight: 600;
		text-align: center;
		line-height: 1.2;
	}
	.genre {
		margin-top: -4px;
		font-size: var(--f-cap);
		color: var(--label-2);
		text-align: center;
		line-height: 1.2;
	}
	.radio {
		display: grid;
		place-items: center;
		width: 22px;
		height: 22px;
		border-radius: 50%;
		box-shadow: inset 0 0 0 1.5px var(--label-3);
		color: var(--on-tint);
		transition:
			background 200ms var(--ease),
			box-shadow 200ms var(--ease);
	}
	.radio.on {
		background: var(--tint-fill);
		box-shadow: none;
	}
	@media (prefers-reduced-motion: reduce) {
		.preview {
			transition: box-shadow 200ms var(--ease);
		}
		.opt:active .preview {
			transform: none;
		}
	}
</style>
