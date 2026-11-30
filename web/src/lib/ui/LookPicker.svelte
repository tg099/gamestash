<script lang="ts">
	import Glyph from './Glyph.svelte';
	import { t, type Key } from './i18n.svelte.ts';
	import PixelHeart from './PixelHeart.svelte';
	import { ui, type Look } from './ui.svelte.ts';

	// Themes: the standard glass look, or one with its own colours, type and shapes. Saved per user.
	const OPTIONS: { value: Look; label: Key }[] = [
		{ value: 'standard', label: 'look.standard' },
		{ value: 'zelda', label: 'look.zelda' }
	];

	function key(e: KeyboardEvent) {
		const d = e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : 0;
		if (!d) return;
		e.preventDefault();
		const i = OPTIONS.findIndex((o) => o.value === ui.look);
		const next = OPTIONS[(i + d + OPTIONS.length) % OPTIONS.length];
		ui.setLook(next.value);
		(e.currentTarget as HTMLElement).querySelector<HTMLElement>(`[data-v="${next.value}"]`)?.focus();
	}
</script>

<div class="picker" role="radiogroup" aria-label={t('account.look')} tabindex="-1" onkeydown={key}>
	{#each OPTIONS as o}
		{@const on = ui.look === o.value}
		<button type="button" class="opt" role="radio" aria-checked={on} tabindex={on ? 0 : -1} data-v={o.value} onclick={() => ui.setLook(o.value)}>
			<span class="preview" class:on>
				{#if o.value === 'zelda'}
					<span class="screen zelda">
						<span class="hud">
							<span class="map"></span>
							<span class="hearts"><PixelHeart /><PixelHeart /><PixelHeart /></span>
						</span>
						<span class="box"><span class="ln"></span><span class="ln short"></span></span>
						<span class="box"><span class="ln"></span><span class="ln short"></span></span>
					</span>
				{:else}
					<span class="screen std" style:--pa={ui.accent || '#6a5ae0'}>
						<span class="bar"></span>
						<span class="card"></span>
						<span class="trow"><span class="dot"></span><span class="ln"></span></span>
						<span class="trow"><span class="dot"></span><span class="ln short"></span></span>
					</span>
				{/if}
			</span>
			<span class="tlabel">{t(o.label)}</span>
			<span class="radio" class:on aria-hidden="true">{#if on}<Glyph name="check" size={14} weight={3.2} />{/if}</span>
		</button>
	{/each}
</div>

<style>
	.picker {
		display: grid;
		grid-template-columns: repeat(3, 1fr);
		gap: 10px;
		padding: 16px;
		outline: none;
	}
	.opt {
		display: grid;
		justify-items: center;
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
	/* tiny screens in fixed colours: they show the look, whatever is on now */
	.screen {
		position: relative;
		display: grid;
		align-content: start;
		height: 100%;
		border-radius: 13px;
		overflow: hidden;
	}
	.std {
		gap: 6%;
		padding: 18% 10% 0;
		background: #f5f5f7;
		--soft: rgb(29 29 31 / 0.12);
	}
	.std .bar {
		width: 55%;
		height: 6px;
		border-radius: 3px;
		background: rgb(29 29 31 / 0.75);
	}
	.std .card {
		aspect-ratio: 2.1;
		border-radius: 8px;
		background: var(--pa);
	}
	.trow {
		display: flex;
		align-items: center;
		gap: 6%;
	}
	.dot {
		width: 16%;
		aspect-ratio: 1;
		border-radius: 4px;
		background: var(--soft);
	}
	.ln {
		flex: 1;
		height: 4px;
		border-radius: 2px;
		background: var(--soft);
	}
	.ln.short {
		flex: 0 0 45%;
	}

	/* the 8-bit look: sand, a black status strip with hearts, boxes with hard edges */
	.zelda {
		gap: 7%;
		background: #fcd8a8;
		border-radius: 13px;
		image-rendering: pixelated;
	}
	.hud {
		display: flex;
		align-items: center;
		justify-content: space-between;
		gap: 6%;
		padding: 12% 9% 8%;
		background: #000;
	}
	.map {
		width: 34%;
		aspect-ratio: 1.6;
		background: #747474;
	}
	.hearts {
		display: flex;
		gap: 2px;
		color: #d82800;
	}
	.hearts :global(svg) {
		width: 9px;
		height: auto;
	}
	.box {
		display: grid;
		gap: 5px;
		margin: 0 10%;
		padding: 9% 8%;
		background: #000;
		box-shadow:
			inset 0 0 0 2px #fcfcfc,
			3px 3px 0 #c84c0c;
		--soft: #fcfcfc;
	}
	.box .ln {
		height: 3px;
		border-radius: 0;
	}

	.tlabel {
		font-size: var(--f-sub);
		font-weight: 500;
		text-align: center;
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
