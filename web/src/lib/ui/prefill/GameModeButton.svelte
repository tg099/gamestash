<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { nav, ui } from '../ui.svelte.ts';
	import { prefill, progress, whoPlays } from './prefill.svelte.ts';
	import { reverse } from '../steam/reverse.svelte.ts';

	// Sidebar, above the account: game mode at a glance and one tap away, and what the queue is loading.
	$effect(() => prefill.use());
	const d = $derived(prefill.data);
	const gm = $derived(d?.game_mode);
	const first = $derived(d?.jobs.find((j) => j.state !== 'paused'));
	const loading = $derived(d?.status.state === 'running');

	async function toggle(on: boolean) {
		try {
			await prefill.setGameMode(on);
			ui.say(on ? t('prefill.gm.onToast') : t('prefill.gm.offToast'), on ? 'pause' : 'play', 'info');
		} catch (e) {
			ui.fail(e);
		}
	}
</script>

<div class="gm-wrap">
	{#if reverse.current}
		<button class="queue" onclick={() => nav.select('downloads')} title={t('rev.sideTitle')}>
			<span class="ring live" style:--p={reverse.share} aria-hidden="true"></span>
			<span class="grow">
				<span class="b clip">{reverse.current.name}</span>
				<span class="b t-foot t-2 clip">{t('rev.side', { pct: Math.floor(reverse.share * 100) })}</span>
			</span>
		</button>
	{/if}
	{#if first}
		<button class="queue" onclick={() => nav.select('downloads')} title={first.title}>
			<span class="ring" class:live={loading} style:--p={progress(first)} aria-hidden="true"></span>
			<span class="grow">
				<span class="b clip">{first.title}</span>
				<span class="b t-foot t-2 clip">
					{loading ? t('prefill.side.loading', { pct: Math.floor(progress(first) * 100) }) : t('prefill.side.waiting', { n: d!.jobs.length })}
				</span>
			</span>
		</button>
	{/if}
	<div class="gm" class:on={gm?.active}>
		<span class="ic" aria-hidden="true"><Glyph name="games" size={19} weight={2} /></span>
		<span class="grow">
			<span class="b">{t('prefill.gm.title')}</span>
			<span class="b t-foot t-2 clip" title={gm?.active ? whoPlays(gm) : undefined}>
				{gm?.active ? whoPlays(gm) : t('prefill.gm.offShort')}
			</span>
		</span>
		<Switch checked={!!gm?.active} label={t('prefill.gm.title')} onchange={toggle} />
	</div>
</div>

<style>
	/* takes the sidebar's free space, so it sits right above the account at the bottom */
	.gm-wrap {
		flex: 1 0 auto;
		display: flex;
		flex-direction: column;
		justify-content: flex-end;
		gap: 2px;
		padding-top: 16px;
		margin-bottom: 4px;
	}
	.gm,
	.queue {
		display: flex;
		align-items: center;
		gap: 10px;
		padding: 8px 8px 8px 6px;
		border-radius: 20px;
		font-size: var(--f-sub);
		text-align: left;
	}
	.queue:hover {
		background: var(--fill-3);
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	.ic {
		display: grid;
		place-items: center;
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 50%;
		background: var(--fill-3);
		color: var(--label-2);
		transition:
			background 200ms var(--ease),
			color 200ms var(--ease);
	}
	.gm.on .ic {
		background: var(--accent);
		color: #fff;
	}
	/* how far the first job is: a small ring */
	.ring {
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 50%;
		background: conic-gradient(var(--accent) calc(var(--p) * 360deg), var(--fill-2) 0);
		-webkit-mask: radial-gradient(circle, transparent 11px, #000 11.5px);
		mask: radial-gradient(circle, transparent 11px, #000 11.5px);
	}
	.ring:not(.live) {
		filter: grayscale(1);
		opacity: 0.6;
	}
</style>
