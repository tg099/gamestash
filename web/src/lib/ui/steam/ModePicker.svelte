<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import type { Mode } from './steam.svelte.ts';

	// How updates are handled: four choices with what each one means, and the period for "if played".
	let {
		mode,
		days,
		onchange,
		modes = ['auto', 'played', 'ask', 'never'],
		textOf = (m: Mode) => `steam.mode.${m}Text` as Key
	}: {
		mode: Mode;
		days: number;
		onchange: (mode: Mode, days: number) => void;
		/** the choices offered (a platform that can't tell what was played leaves out "played") */
		modes?: Mode[];
		/** the explanation of a choice */
		textOf?: (m: Mode) => Key;
	} = $props();
	const DAYS = [7, 14, 30, 90];
</script>

<ul class="group" role="radiogroup" aria-label={t('steam.set.updates')}>
	{#each modes as m (m)}
		<li>
			<button class="cell" role="radio" aria-checked={mode === m} onclick={() => onchange(m, days)}>
				<span class="grow">
					<span class="b">{t(`steam.mode.${m}` as Key)}</span>
					<span class="b t-foot t-2">{t(textOf(m), { n: days })}</span>
				</span>
				{#if mode === m}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
			</button>
		</li>
	{/each}
	{#if mode === 'played'}
		<li>
			<div class="cell days">
				<span class="grow">{t('steam.set.days')}</span>
				{#each DAYS as n (n)}
					<button class="day" aria-pressed={days === n} onclick={() => onchange(mode, n)}>{t('steam.set.daysN', { n })}</button>
				{/each}
			</div>
		</li>
	{/if}
</ul>

<style>
	.tick {
		color: var(--accent-text);
	}
	.days {
		flex-wrap: wrap;
		gap: 6px;
	}
	.days .grow {
		flex-basis: 100%;
	}
	.day {
		height: 32px;
		padding: 0 12px;
		border-radius: 999px;
		background: var(--fill-3);
		font-size: var(--f-sub);
		font-weight: 500;
	}
	.day[aria-pressed='true'] {
		background: var(--tint-fill);
		color: var(--on-tint);
	}
</style>
