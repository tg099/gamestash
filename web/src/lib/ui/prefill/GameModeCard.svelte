<script lang="ts">
	import { speed } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { nav, ui } from '../ui.svelte.ts';
	import { prefill, progress, statusText, when, whoPlays } from './prefill.svelte.ts';

	// Overview: on phones the game mode switch (the sidebar has it on larger screens), and on every
	// screen what the queue is loading right now.
	$effect(() => prefill.use());
	const d = $derived(prefill.data);
	const gm = $derived(d?.game_mode);
	const first = $derived(d?.jobs.find((j) => j.state !== 'paused'));
	const show = $derived(!!d && (ui.phone || !!first));

	async function toggle(on: boolean) {
		try {
			await prefill.setGameMode(on);
			ui.say(on ? t('prefill.gm.onToast') : t('prefill.gm.offToast'), on ? 'pause' : 'play', 'info');
		} catch (e) {
			ui.fail(e);
		}
	}
</script>

{#if show && d}
	<div class="section">
		<div class="group card">
			{#if ui.phone}
				<div class="cell" style:--inset="60px">
					<span class="tile-icon" style:background={gm?.active ? 'var(--accent)' : 'var(--tile-grey)'}><Glyph name="games" size={19} weight={2.1} /></span>
					<span class="grow">
						<span class="b strong">{t('prefill.gm.title')}</span>
						<span class="b t-foot t-2">{gm?.active ? t('prefill.gm.onBy', { who: whoPlays(gm) }) : t('prefill.gm.offLong')}</span>
					</span>
					<Switch bind:checked={() => !!gm?.active, toggle} label={t('prefill.gm.title')} />
				</div>
			{/if}
			{#if first}
				<button class="cell" style:--inset="60px" onclick={() => nav.select('downloads')}>
					<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="downloads" size={19} weight={2.1} /></span>
					<span class="grow">
						<span class="b strong clip">{t('prefill.card.loading', { title: first.title })}</span>
						<span class="b t-foot t-2">
							{Math.floor(progress(first) * 100)} % · {statusText(d, speed)}{first.eta && d.status.state === 'running' ? ` · ${t('prefill.eta', { when: when(first.eta) })}` : ''}
						</span>
						<span class="bar" aria-hidden="true"><span style:transform="translateX({(progress(first) - 1) * 100}%)"></span></span>
					</span>
					<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
				</button>
			{/if}
		</div>
	</div>
{/if}

<style>
	.strong {
		font-weight: 500;
	}
	.bar {
		display: block;
		height: 4px;
		margin-top: 8px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.bar span {
		display: block;
		height: 100%;
		min-width: 4px;
		border-radius: 999px;
		background: var(--accent);
		width: 100%;
		transition: transform 600ms var(--ease);
	}
	@media (prefers-reduced-motion: reduce) {
		.bar span {
			transition: none;
		}
	}
</style>
