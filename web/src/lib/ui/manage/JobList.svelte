<script lang="ts">
	import { steady } from '../steady.ts';
	import { bytes, percent } from '#lib/format.ts';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { jobLabel, manage, type Job } from './manage.svelte.ts';

	// What runs in the background right now (deletes, checks), with progress and a way to stop it.
	const jobs = $derived(manage.running);

	function detail(j: Job) {
		if (j.state === 'queued') return t('manage.queued');
		if (j.waiting) return t('manage.waiting');
		if (j.kind === 'tidy' && j.total === 0) return t('manage.progress.tidyLooking');
		if (j.kind === 'delete' || j.kind === 'tidy') return t('manage.progress.delete', { done: bytes(j.done), total: bytes(j.total) });
		if (j.kind === 'speed') return t('manage.progress.speed', { done: bytes(j.done), total: bytes(j.total) });
		return t('manage.progress.check', { share: percent(j.done, j.total) });
	}

	function stop(j: Job) {
		manage.cancel(j).catch(ui.fail);
	}
</script>

{#if jobs.length}
	<div class="section">
		<ul class="group" aria-live="polite">
			{#each jobs as j (j.id)}
				<li>
					<div class="cell job">
						<span class="grow">
							<span class="b strong clip">{jobLabel(j)}</span>
							<span
								class="bar"
								class:idle={j.state === 'queued' || j.waiting}
								role="progressbar"
								aria-label={jobLabel(j)}
								aria-valuemin="0"
								aria-valuemax={Math.max(1, j.total)}
								aria-valuenow={j.done}
							>
								<span style:transform="translateX({(j.total > 0 ? Math.min(1, j.done / j.total) : 0) * 100 - 100}%)"></span>
							</span>
							<span class="b t-foot t-2 live" use:steady>{detail(j)}</span>
						</span>
						<button class="cell-pill" onclick={() => stop(j)}>{t('manage.stop')}</button>
					</div>
				</li>
			{/each}
		</ul>
	</div>
{/if}

<style>
	/* numbers that run: digits of one width (and use:steady), so the row keeps its height */
	.live {
		font-variant-numeric: tabular-nums;
	}
	.job {
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.strong {
		font-weight: 500;
	}
	.bar {
		display: block;
		height: 6px;
		margin: 8px 0 6px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.bar span {
		display: block;
		height: 100%;
		min-width: 6px;
		border-radius: 999px;
		background: var(--accent);
		width: 100%;
		transition: transform 600ms var(--ease);
	}
	.bar.idle span {
		background: var(--label-3);
	}
	@media (prefers-reduced-motion: reduce) {
		.bar span {
			transition: none;
		}
	}
</style>
