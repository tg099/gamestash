<script lang="ts">
	import { bytes } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { jobLine, progress, when, type Job } from '../prefill/prefill.svelte.ts';
	import { steady } from '../steady.ts';
	import Cover from '../steam/Cover.svelte';
	import type { Tone } from '../steam/status.ts';
	import type { Action } from './game.ts';

	// Top of a game page: artwork, name, how much of it is in the cache, and the one thing to do now.
	// A download that is queued or running takes the place of the buttons and leads to the queue.
	let {
		cover,
		name,
		sub = '',
		tags = [],
		status,
		size,
		cached,
		job = null,
		onjob,
		actions = [],
		note = '',
		noteAction,
		nameEl = $bindable()
	}: {
		cover: { name: string; capsule: string | null; header_image: string | null };
		name: string;
		sub?: string;
		tags?: { text: string; cls: string }[];
		status: { text: string; tone: Tone };
		size: number;
		cached: number;
		job?: Job | null;
		onjob?: () => void;
		actions?: Action[];
		/** one line under the buttons: why they are there, or what happens next */
		note?: string;
		noteAction?: { label: string; run: () => void };
		nameEl?: HTMLElement;
	} = $props();
</script>

<header class="hero">
	<div class="art"><Cover game={cover} wide /></div>
	<div class="info">
		<div class="who" bind:this={nameEl}>
			<h1 class="name">{name}</h1>
			{#if sub || tags.length}
				<p class="sub t-sub t-2">
					{#each tags as x (x.text)}<span class="tag {x.cls}">{x.text}</span>{/each}
					{sub}
				</p>
			{/if}
		</div>

		<div class="state">
			<p class="status {status.tone}">{status.text}</p>
			{#if size > 0 && status.tone !== 'empty'}
				<span class="meter {status.tone}" role="meter" aria-valuemin="0" aria-valuemax={size} aria-valuenow={cached} aria-valuetext={status.text} aria-label={t('steam.g.inCache')} title={status.text}>
					<span style:transform="scaleX({Math.min(1, cached / size)})"></span>
				</span>
			{/if}
		</div>

		{#if job}
			<div class="acts">
				<button class="job" onclick={onjob}>
					<span class="fill" class:idle={job.state !== 'running'} style:transform="scaleX({progress(job)})"></span>
					<span class="what">{jobLine(job)}</span>
					<Glyph name="chevronRight" size={18} weight={2.4} />
				</button>
			</div>
			<p class="note t-foot t-2 num" use:steady>
				{t('prefill.job.of', { done: bytes(job.bytes_done), total: bytes(job.bytes_total) })}
				{#if job.state !== 'paused'}· {job.eta ? t('prefill.eta', { when: when(job.eta) }) : t('prefill.job.etaUnknown')}{/if}
			</p>
		{:else}
			{#if actions.length}
				<div class="acts">
					{#each actions as a (a.label)}
						<button class="pb {a.fill ? 'pb-fill' : 'pb-gray'}" onclick={a.run} disabled={a.disabled}>{a.label}</button>
					{/each}
				</div>
			{/if}
			{#if note || noteAction}
				<p class="note t-foot t-2">
					{note}
					{#if noteAction}<button class="text-btn link" onclick={noteAction.run}>{noteAction.label}</button>{/if}
				</p>
			{/if}
		{/if}
	</div>
</header>

<style>
	.hero {
		display: grid;
		gap: 20px;
		margin: 0 16px 32px;
	}
	.art :global(.cover) {
		border-radius: 18px;
		box-shadow: 0 16px 34px -18px rgb(0 0 0 / 0.55);
	}
	.info {
		display: grid;
		gap: 16px;
		align-content: start;
		min-width: 0;
	}
	.who {
		display: grid;
		gap: 4px;
	}
	.name {
		font-size: var(--f-t1);
		font-weight: 700;
		letter-spacing: var(--tr-t1);
		line-height: 1.15;
		overflow-wrap: anywhere;
	}
	.sub {
		line-height: 1.4;
	}
	.sub .tag {
		margin-right: 6px;
	}
	.state {
		display: grid;
		gap: 8px;
	}
	.status {
		font-size: var(--f-body);
		font-weight: 600;
		font-variant-numeric: tabular-nums;
	}
	.status.good {
		color: var(--green-text);
	}
	.status.empty {
		color: var(--label-2);
	}
	.meter {
		display: block;
		height: 6px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
		transform-origin: left;
		transition: transform 600ms var(--ease);
	}
	.meter.good span {
		background: var(--green);
	}
	.acts {
		display: grid;
		gap: 10px;
	}
	.acts .pb {
		width: 100%;
	}
	/* the running download: a button that fills up as it goes */
	.job {
		position: relative;
		display: flex;
		align-items: center;
		gap: 8px;
		width: 100%;
		min-height: 48px;
		padding: 0 18px 0 24px;
		border-radius: 999px;
		overflow: hidden;
		isolation: isolate;
		background: var(--ctl);
		box-shadow: var(--ctl-shadow);
		color: var(--label);
		font-size: var(--f-body);
		font-weight: 600;
		text-align: left;
	}
	.job:active {
		opacity: 0.7;
	}
	.job .fill {
		position: absolute;
		inset: 0;
		z-index: -1;
		background: color-mix(in srgb, var(--accent) 22%, transparent);
		transform-origin: left;
		transition: transform 600ms var(--ease);
	}
	.job .fill.idle {
		background: var(--fill-3);
	}
	.what {
		flex: 1;
		min-width: 0;
		font-variant-numeric: tabular-nums;
	}
	.job :global(svg) {
		color: var(--label-3);
	}
	.note {
		line-height: 1.4;
		margin-top: -6px;
	}
	.num {
		font-variant-numeric: tabular-nums;
	}
	.link {
		display: inline;
		min-height: 0;
		padding: 0;
		font-size: inherit;
		font-weight: 600;
	}

	/* wide enough: artwork on the left, everything else next to it */
	@container game (min-width: 600px) {
		.hero {
			grid-template-columns: minmax(0, 46%) minmax(0, 1fr);
			gap: 28px;
			align-items: start;
		}
		.acts {
			display: flex;
			flex-wrap: wrap;
		}
		.acts .pb,
		.job {
			width: auto;
			min-width: 220px;
		}
		.job {
			width: 100%;
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.meter span,
		.job .fill {
			transition: none;
		}
	}
</style>
