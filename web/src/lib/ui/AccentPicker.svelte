<script lang="ts">
	import Glyph from './Glyph.svelte';
	import { t, type Key } from './i18n.svelte.ts';
	import { ui } from './ui.svelte.ts';

	// The app's one accent (logo, focus, progress). A few clear hues plus any colour; a theme
	// brings its own colours, so the picker rests while one is on. Saved per user.
	const PRESETS: { value: string; swatch: string; label: Key }[] = [
		{ value: '', swatch: '#6a5ae0', label: 'accent.violet' },
		{ value: '#2f6fdf', swatch: '#2f6fdf', label: 'accent.blue' },
		{ value: '#0f97ac', swatch: '#0f97ac', label: 'accent.teal' },
		{ value: '#2c9a55', swatch: '#2c9a55', label: 'accent.green' },
		{ value: '#e07a1f', swatch: '#e07a1f', label: 'accent.orange' },
		{ value: '#d93f3f', swatch: '#d93f3f', label: 'accent.red' },
		{ value: '#d4407f', swatch: '#d4407f', label: 'accent.pink' },
		{ value: '#5b5b66', swatch: '#5b5b66', label: 'accent.graphite' }
	];

	const locked = $derived(ui.look !== 'standard');
	const custom = $derived(ui.accent !== '' && !PRESETS.some((p) => p.value === ui.accent));
	/** the colour input needs a value; on a preset it starts from that preset */
	const pickerValue = $derived(ui.accent || '#6a5ae0');
</script>

<div class="accents" role="radiogroup" aria-label={t('account.accent')} aria-disabled={locked} class:locked>
	{#each PRESETS as p}
		{@const on = !locked && ui.accent === p.value}
		<button
			type="button"
			class="sw"
			role="radio"
			aria-checked={on}
			aria-label={t(p.label)}
			title={t(p.label)}
			disabled={locked}
			style:--sw={p.swatch}
			onclick={() => ui.setAccent(p.value)}
		>
			{#if on}<Glyph name="check" size={16} weight={3.2} />{/if}
		</button>
	{/each}
	<label class="sw any" class:on={!locked && custom} title={t('accent.custom')} style:--sw={custom ? ui.accent : undefined}>
		<input
			type="color"
			aria-label={t('accent.custom')}
			disabled={locked}
			value={pickerValue}
			oninput={(e) => ui.previewAccent(e.currentTarget.value)}
			onchange={(e) => ui.setAccent(e.currentTarget.value.toLowerCase())}
		/>
		{#if !locked && custom}<Glyph name="check" size={16} weight={3.2} />{:else}<Glyph name="plus" size={16} weight={2.6} />{/if}
	</label>
</div>

<style>
	.accents {
		display: flex;
		flex-wrap: wrap;
		gap: 12px;
		padding: 16px;
	}
	.sw {
		position: relative;
		display: grid;
		place-items: center;
		width: 36px;
		height: 36px;
		border-radius: 50%;
		background: var(--sw);
		color: #fff;
		box-shadow: inset 0 0 0 1px rgb(0 0 0 / 0.08);
		transition:
			transform 300ms var(--ease),
			box-shadow 200ms var(--ease);
	}
	.sw[aria-checked='true'],
	.sw.any.on {
		box-shadow:
			0 0 0 2.5px var(--bg),
			0 0 0 4.5px var(--sw);
	}
	.sw:active {
		transform: scale(0.9);
		transition-duration: 90ms;
	}
	/* any colour: a colour wheel until one is picked */
	.sw.any {
		cursor: pointer;
		background: var(--sw, conic-gradient(#e5484d, #f29b26, #f5d90a, #30a46c, #0f97ac, #2f6fdf, #8a5fcc, #d4407f, #e5484d));
	}
	.sw.any:not(.on) :global(svg) {
		filter: drop-shadow(0 0 2px rgb(0 0 0 / 0.5));
	}
	.sw.any:focus-within {
		outline: 3px solid color-mix(in srgb, var(--tint-fill) 70%, var(--accent));
		outline-offset: 2px;
	}
	input {
		position: absolute;
		inset: 0;
		width: 100%;
		height: 100%;
		opacity: 0;
		cursor: pointer;
	}
	.locked .sw {
		opacity: 0.35;
		cursor: default;
	}
	.locked input {
		cursor: default;
	}
	@media (prefers-reduced-motion: reduce) {
		.sw:active {
			transform: none;
		}
	}
</style>
