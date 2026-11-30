<script lang="ts">
	import Glyph from './Glyph.svelte';
	import { t, type Key } from './i18n.svelte.ts';
	import { LOOKS, ui, type Look } from './ui.svelte.ts';

	// Themes: the standard glass look, or one with its own colours, type and shapes. Every preview
	// shows the light side top left and the dark side bottom right. Saved per user.
	const LABEL: Record<Look, Key> = {
		standard: 'look.standard',
		zelda: 'look.zelda',
		alttp: 'look.alttp',
		la: 'look.la',
		oot: 'look.oot',
		ww: 'look.ww',
		tp: 'look.tp'
	};

	function key(e: KeyboardEvent) {
		const d = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : 0;
		if (!d) return;
		e.preventDefault();
		const i = LOOKS.indexOf(ui.look);
		const next = LOOKS[(i + d + LOOKS.length) % LOOKS.length];
		ui.setLook(next);
		(e.currentTarget as HTMLElement).querySelector<HTMLElement>(`[data-v="${next}"]`)?.focus();
	}
</script>

{#snippet screen(look: Look, mode: 'light' | 'dark')}
	<span class="screen pv-{look} {mode}">
		<span class="hud"></span>
		<span class="panel"><span class="acc"></span><span class="ln"></span></span>
		<span class="panel"><span class="ln"></span><span class="ln short"></span></span>
	</span>
{/snippet}

<div class="picker" role="radiogroup" aria-label={t('account.look')} tabindex="-1" onkeydown={key}>
	{#each LOOKS as look}
		{@const on = ui.look === look}
		<button type="button" class="opt" role="radio" aria-checked={on} tabindex={on ? 0 : -1} data-v={look} onclick={() => ui.setLook(look)}>
			<span class="preview" class:on style:--user-accent={ui.accent || '#6a5ae0'}>
				<span class="split">
					<span class="half">{@render screen(look, 'light')}</span>
					<span class="half r">{@render screen(look, 'dark')}</span>
				</span>
			</span>
			<span class="tlabel">{t(LABEL[look])}</span>
			<span class="radio" class:on aria-hidden="true">{#if on}<Glyph name="check" size={14} weight={3.2} />{/if}</span>
		</button>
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
	.opt {
		display: grid;
		justify-items: center;
		align-content: start;
		gap: 8px;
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

	/* a tiny screen in the theme's own fixed colours: a status strip and two panels */
	.screen {
		display: grid;
		align-content: start;
		gap: 7%;
		height: 100%;
		padding: 0 0 0;
		background: var(--bg);
		overflow: hidden;
	}
	.hud {
		height: 15%;
		background: var(--hud);
		box-shadow: inset 0 -2px 0 var(--hud-line, transparent);
	}
	.panel {
		display: grid;
		gap: 5px;
		margin: 0 10%;
		padding: 9% 8%;
		background: var(--panel);
		border-radius: var(--rad, 4px);
		box-shadow: var(--frame);
	}
	.acc {
		height: 9px;
		border-radius: calc(var(--rad, 4px) / 2);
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

	.pv-standard.light {
		--bg: #f5f5f7;
		--hud: #fff;
		--panel: #fff;
		--ink: #1d1d1f;
		--acc: var(--user-accent);
		--rad: 6px;
		--frame: 0 0 0 0.5px rgb(0 0 0 / 0.1);
	}
	.pv-standard.dark {
		--bg: #111113;
		--hud: #1e1e21;
		--panel: #28282c;
		--ink: #f2f2f4;
		--acc: var(--user-accent);
		--rad: 6px;
		--frame: none;
	}
	.pv-zelda.light {
		--bg: #fcd8a8;
		--hud: #000;
		--panel: #fce4c0;
		--ink: #000;
		--acc: #00a800;
		--rad: 0;
		--frame: 0 0 0 2px #000, 3px 3px 0 2px #c84c0c;
	}
	.pv-zelda.dark {
		--bg: #000;
		--hud: #000;
		--hud-line: #fcfcfc;
		--panel: #000;
		--ink: #fcfcfc;
		--acc: #58d854;
		--rad: 0;
		--frame: 0 0 0 2px #00a8a8, 3px 3px 0 2px #004058;
	}
	.pv-alttp.light {
		--bg: #3c8a3c;
		--hud: #182850;
		--panel: #182850;
		--ink: #f8f8f8;
		--acc: #40c840;
		--rad: 4px;
		--frame: inset 0 0 0 1.5px #f8f8f8;
	}
	.pv-alttp.dark {
		--bg: #5a3a5c;
		--hud: #100c20;
		--panel: #100c20;
		--ink: #f8f8f8;
		--acc: #e868a8;
		--rad: 4px;
		--frame: inset 0 0 0 1.5px #c8a8d8;
	}
	.pv-la.light {
		--bg: #9bbc0f;
		--hud: #0f380f;
		--panel: #8bac0f;
		--ink: #0f380f;
		--acc: #306230;
		--rad: 0;
		--frame: 0 0 0 2px #0f380f;
	}
	.pv-la.dark {
		--bg: #0f380f;
		--hud: #081c08;
		--panel: #306230;
		--ink: #9bbc0f;
		--acc: #9bbc0f;
		--rad: 0;
		--frame: 0 0 0 2px #8bac0f;
	}
	.pv-oot.light {
		--bg: linear-gradient(#bfe0f0, #cfe6b0);
		--hud: rgb(0 0 0 / 0.72);
		--panel: #f6efd6;
		--ink: #3a2a08;
		--acc: #3a7a3a;
		--rad: 6px;
		--frame: inset 0 0 0 1.5px #c8a040;
	}
	.pv-oot.dark {
		--bg: radial-gradient(120% 70% at 50% 0%, #3a1850, #0b0a16);
		--hud: rgb(0 0 0 / 0.7);
		--panel: rgb(0 0 0 / 0.72);
		--ink: #fff;
		--acc: #e8c040;
		--rad: 6px;
		--frame: inset 0 0 0 1.5px #d0a840;
	}
	.pv-ww.light {
		--bg: linear-gradient(#5ec0f0, #b8e8fb);
		--hud: #fffaf0;
		--hud-line: #1d2b4f;
		--panel: #fffaf0;
		--ink: #1d2b4f;
		--acc: #2f9e44;
		--rad: 8px;
		--frame: 0 0 0 2px #1d2b4f, 0 3px 0 2px #1d2b4f;
	}
	.pv-ww.dark {
		--bg: linear-gradient(#0b1d3a, #163a66);
		--hud: #172a4d;
		--hud-line: #050b18;
		--panel: #172a4d;
		--ink: #f4f1e6;
		--acc: #ffd23f;
		--rad: 8px;
		--frame: 0 0 0 2px #050b18, 0 3px 0 2px #050b18;
	}
	.pv-tp.light {
		--bg: radial-gradient(120% 70% at 80% 0%, #fff4d0, #d9cfb4);
		--hud: #3a3020;
		--panel: #efe7d2;
		--ink: #2a2418;
		--acc: #5a7f2e;
		--rad: 2px;
		--frame: inset 0 0 0 1px #8a6a3a, inset 0 0 0 3px #efe7d2, inset 0 0 0 4px rgb(138 106 58 / 0.5);
	}
	.pv-tp.dark {
		--bg: radial-gradient(120% 70% at 80% 0%, #7a3a14, #0a0f10 70%);
		--hud: #0e1414;
		--panel: #101818;
		--ink: #e8e2d0;
		--acc: #3fd6c6;
		--rad: 2px;
		--frame: inset 0 0 0 1px #9a7a44, inset 0 0 0 3px #101818, inset 0 0 0 4px rgb(154 122 68 / 0.5);
	}

	.tlabel {
		font-size: var(--f-foot);
		font-weight: 500;
		text-align: center;
		line-height: 1.25;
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
