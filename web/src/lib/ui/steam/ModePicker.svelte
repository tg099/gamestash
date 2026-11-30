<script lang="ts">
	import { t, type Key } from '../i18n.svelte.ts';
	import type { Mode } from './steam.svelte.ts';

	// How updates are handled: one switch for the choices, a line that explains the chosen one,
	// and the period when it is "if played".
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

<div class="group picker">
	<div class="row" role="radiogroup" aria-label={t('steam.set.updates')}>
		{#each modes as m (m)}
			<button class="pick" role="radio" aria-checked={mode === m} onclick={() => onchange(m, days)}>{t(`steam.mode.${m}` as Key)}</button>
		{/each}
	</div>
	{#if mode === 'played'}
		<div class="days" role="group" aria-label={t('steam.set.days')}>
			{#each DAYS as n (n)}
				<button class="pick" aria-pressed={days === n} onclick={() => onchange(mode, n)}>{t('steam.set.daysN', { n })}</button>
			{/each}
		</div>
	{/if}
	<p class="what t-foot t-2">{t(textOf(mode), { n: days })}</p>
</div>

<style>
	.picker {
		padding: 12px;
	}
	.row,
	.days {
		display: flex;
		flex-wrap: wrap;
		gap: 8px;
	}
	.days {
		padding-top: 10px;
		border-top: 0.5px solid var(--sep);
		margin-top: 12px;
	}
	.what {
		padding: 10px 4px 0;
		line-height: 1.4;
	}
</style>
