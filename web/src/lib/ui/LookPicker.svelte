<script lang="ts">
	import { LOOK_LIST, type Family, type LookInfo } from '#lib/themes/looks.ts';
	import Glyph from './Glyph.svelte';
	import { i18n, t, type Key } from './i18n.svelte.ts';
	import { ui } from './ui.svelte.ts';

	// Themes: the standard glass look, the Zelda series and one for every kind of game. Each preview
	// shows the light side top left and the dark side bottom right. Saved per user.
	const FAMILIES: { id: Family; label: Key | null }[] = [
		{ id: 'standard', label: null },
		{ id: 'zelda', label: 'look.family.zelda' },
		{ id: 'genre', label: 'look.family.genre' }
	];
	const name = (l: LookInfo) => (l.id === 'standard' ? t('look.standard') : l.name);

	/** a side of the preview as CSS variables */
	function vars(side: LookInfo['light']) {
		const [bg, hud, panel, ink, acc, rad = '4px', frame = 'none'] = side;
		return `--bg:${bg};--hud:${hud};--panel:${panel};--ink:${ink};--acc:${acc};--rad:${rad};--frame:${frame}`;
	}

	function key(e: KeyboardEvent) {
		const d = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : 0;
		if (!d) return;
		e.preventDefault();
		const i = LOOK_LIST.findIndex((l) => l.id === ui.look);
		const next = LOOK_LIST[(i + d + LOOK_LIST.length) % LOOK_LIST.length];
		ui.setLook(next.id);
		(e.currentTarget as HTMLElement).querySelector<HTMLElement>(`[data-v="${next.id}"]`)?.focus();
	}
</script>

{#snippet screen(side: LookInfo['light'])}
	<span class="screen" style={vars(side)}>
		<span class="hud"></span>
		<span class="panel"><span class="acc"></span><span class="ln"></span></span>
		<span class="panel"><span class="ln"></span><span class="ln short"></span></span>
	</span>
{/snippet}

<div class="picker" role="radiogroup" aria-label={t('account.look')} tabindex="-1" onkeydown={key}>
	{#each FAMILIES as f}
		{#if f.label}<div class="fam">{t(f.label)}</div>{/if}
		{#each LOOK_LIST.filter((l) => l.family === f.id) as look (look.id)}
			{@const on = ui.look === look.id}
			<button type="button" class="opt" role="radio" aria-checked={on} tabindex={on ? 0 : -1} data-v={look.id} onclick={() => ui.setLook(look.id)}>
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
	{/each}
</div>

<style>
	.picker {
		display: grid;
		grid-template-columns: repeat(auto-fill, minmax(96px, 1fr));
		gap: 16px 10px;
		padding: 16px;
		outline: none;
	}
	.fam {
		grid-column: 1 / -1;
		margin: 8px 0 -6px;
		font-size: var(--f-foot);
		font-weight: 600;
		color: var(--label-2);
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
		width: min(100%, 92px);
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
