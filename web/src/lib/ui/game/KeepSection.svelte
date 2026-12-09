<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import ModePicker from '../steam/ModePicker.svelte';
	import type { Mode } from '../steam/steam.svelte.ts';

	// "Keep up to date" as one switch with what it means; how updates come in only while it is on,
	// opened in place. A mode of its own for this game can go back to the one all games follow.
	let {
		follow,
		mode,
		days,
		own,
		modes,
		textOf = (m: Mode) => `steam.mode.${m}Text` as Key,
		onfollow,
		onmode,
		onreset
	}: {
		follow: boolean;
		mode: Mode;
		days: number;
		/** this game has a mode of its own */
		own: boolean;
		modes?: Mode[];
		textOf?: (m: Mode) => Key;
		onfollow: (on: boolean) => void;
		onmode: (mode: Mode, days: number) => void;
		onreset: () => void;
	} = $props();

	let picking = $state(false);
</script>

<section class="section">
	<div class="group">
		<div class="cell">
			<span class="grow">
				<span class="b">{t('steam.g.follow')}</span>
				<span class="b t-foot t-2">{follow ? t(textOf(mode), { n: days }) : t('steam.g.followOff')}</span>
			</span>
			<Switch bind:checked={() => follow, onfollow} label={t('steam.g.follow')} />
		</div>
		{#if follow}
			<button class="cell" aria-expanded={picking} onclick={() => (picking = !picking)}>
				<span class="grow">{t('steam.set.updates')}</span>
				<span class="value">{t(`steam.mode.${mode}` as Key)}</span>
				<span class="chev" class:up={picking}><Glyph name="chevronDown" size={18} weight={2.4} /></span>
			</button>
		{/if}
	</div>
	{#if follow && picking}
		<div class="modes"><ModePicker {mode} {days} {modes} {textOf} onchange={onmode} /></div>
	{/if}
	{#if follow && own}
		<p class="section-foot">
			{t('steam.g.customOn')}
			<button class="text-btn link" onclick={onreset}>{t('steam.g.reset')}</button>
		</p>
	{/if}
</section>

<style>
	.modes {
		margin-top: 10px;
	}
	.chev {
		transition: transform 240ms var(--ease);
	}
	.chev.up {
		transform: rotate(180deg);
	}
	.link {
		display: inline;
		min-height: 0;
		padding: 0;
		font-size: inherit;
		font-weight: 600;
	}
</style>
