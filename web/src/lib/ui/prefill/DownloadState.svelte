<script lang="ts">
	import { steady } from '../steady.ts';
	import { bytes } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { nav } from '../ui.svelte.ts';
	import { jobLine, openJob, progress, when } from './prefill.svelte.ts';

	// A game's download that is queued or running, in its sheet: how far, how much, when it will be done.
	// A tap leads to the queue (the sheet closes first through `onopen`).
	let { service, gameId, onopen }: { service: string; gameId: string | number; onopen?: () => void } = $props();

	const job = $derived(openJob(service, gameId));
</script>

{#if job}
	<div class="section">
		<button
			class="group pad dl"
			onclick={() => {
				onopen?.();
				nav.select('downloads');
			}}
		>
			<span class="top">
				<span class="what">{jobLine(job)}</span>
				<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
			</span>
			<span
				class="bar"
				class:idle={job.state !== 'running'}
				role="progressbar"
				aria-label={jobLine(job)}
				aria-valuemin="0"
				aria-valuemax={Math.max(1, job.bytes_total)}
				aria-valuenow={job.bytes_done}
			>
				<span style:transform="translateX({progress(job) * 100 - 100}%)"></span>
			</span>
			<span class="t-foot t-2" use:steady>
				{t('prefill.job.of', { done: bytes(job.bytes_done), total: bytes(job.bytes_total) })}
				{#if job.state !== 'paused'}· {job.eta ? t('prefill.eta', { when: when(job.eta) }) : t('prefill.job.etaUnknown')}{/if}
			</span>
		</button>
	</div>
{/if}

<style>
	.dl {
		display: grid;
		gap: 8px;
		width: 100%;
		padding: 16px 20px;
		text-align: left;
	}
	.dl:active {
		background: color-mix(in srgb, var(--sheet-solid), var(--label) 7%);
	}
	.top {
		display: flex;
		align-items: center;
		gap: 8px;
	}
	.what {
		flex: 1;
		min-width: 0;
		font-weight: 500;
		font-variant-numeric: tabular-nums;
	}
	.chev {
		color: var(--label-3);
	}
	.bar {
		display: block;
		height: 6px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.bar span {
		display: block;
		width: 100%;
		height: 100%;
		min-width: 6px;
		border-radius: 999px;
		background: var(--accent);
		transition: transform 600ms var(--ease);
	}
	.bar.idle span {
		background: var(--label-3);
	}
	.t-foot {
		font-variant-numeric: tabular-nums;
	}
	@media (prefers-reduced-motion: reduce) {
		.bar span {
			transition: none;
		}
	}
</style>
