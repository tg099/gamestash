<script lang="ts">
	import { steady } from '../steady.ts';
	import { cache, type Session } from '#lib/cache.svelte.ts';
	import { bytes, percent, serviceName, speed } from '#lib/format.ts';
	import EmptyState from '../EmptyState.svelte';
	import Page from '../Page.svelte';
	import { t } from '../i18n.svelte.ts';
	import Queue from '../prefill/Queue.svelte';
	import ReverseBuilding from '../steam/ReverseBuilding.svelte';
	import ReverseProgress from '../steam/ReverseProgress.svelte';
	import { reverse } from '../steam/reverse.svelte.ts';
	import { manage } from '../manage/index.ts';
	import { prefill } from '../prefill/prefill.svelte.ts';
	import { ago } from '../ui.svelte.ts';

	// The queue of what Gamestash loads ahead, then live: one row per PC and download (Steam's thousands
	// of chunk requests become one row per depot). Gamestash's own prefill shows up as its own row.
	const live = $derived(cache.live);
	const sessions = $derived(live?.sessions ?? []);
	const recent = $derived(live?.recent ?? []);
	const hitNow = $derived(sessions.reduce((a, s) => a + s.hit_speed, 0));
	const queued = $derived(!!prefill.data && (prefill.data.jobs.length > 0 || prefill.data.finished.length > 0));

	const PREFILL = 'prefill';
	const what = (s: Session) => (s.service === 'steam' && /^\d+$/.test(s.group) ? t('downloads.depot', { id: s.group }) : s.host);
	const who = (s: Session) => (s.client === PREFILL ? t('prefill.live.who') : (manage.deviceName(s.client) !== s.client ? manage.deviceName(s.client) : t('downloads.from', { client: s.client })));
</script>

{#snippet row(s: Session, now: boolean)}
	{@const total = s.bytes_hit + s.bytes_miss}
	{@const meta = `${who(s)} · ${bytes(total)}${s.client === PREFILL ? '' : ` · ${t('downloads.cached', { share: percent(s.bytes_hit, total) })}`}${now ? '' : ` · ${ago(s.last_seen)}`}`}
	<li class="cell dl" class:ahead={s.client === PREFILL}>
		<span class="grow">
			<span class="b head"><span class="strong">{serviceName(s.service)}</span><span class="t-2 clip">{what(s)}</span></span>
			<!-- steady, and the bar always there: a row keeps its height while its numbers run -->
			<span class="b t-foot t-2 meta" use:steady>{meta}</span>
			<span class="split" aria-hidden="true">
				<span class="hit" style:flex-grow={s.bytes_hit}></span><span class="miss" style:flex-grow={s.bytes_miss}></span>
			</span>
		</span>
		{#if now}
			<span class="rate">
				<span class="b strong">{speed(s.hit_speed + s.miss_speed)}</span>
				{#if s.miss_speed > 1000 && s.client !== PREFILL}<span class="b t-foot t-2">{t('downloads.internet', { speed: speed(s.miss_speed) })}</span>{/if}
			</span>
		{/if}
	</li>
{/snippet}

<Page title={t('tab.downloads')} avatar>
	<div class="flow">
		<ReverseProgress title={t('rev.sideTitle')} onclear={() => reverse.reset()} />
		<ReverseBuilding />
		<Queue />

		{#if sessions.length}
			<div class="section">
				<div class="section-head">
					<h2>{t('downloads.now')}</h2>
					<span class="t-sub t-2 totals" use:steady>{t('downloads.totals', { hit: speed(hitNow), miss: speed(live?.internet_speed ?? 0) })}</span>
				</div>
				<ul class="group">
					{#each sessions as s (s.client + s.service + s.group)}{@render row(s, true)}{/each}
				</ul>
				<p class="section-foot legend"><span class="sw hit"></span>{t('downloads.legendHit')} <span class="sw miss"></span>{t('downloads.legendMiss')}</p>
			</div>
		{:else if queued}
			<div class="section">
				<div class="section-head"><h2>{t('downloads.now')}</h2></div>
				<p class="quiet t-sub t-2">{t('prefill.live.none')}</p>
			</div>
		{:else}
			<div class="section"><EmptyState icon="downloads" title={t('downloads.empty')} text={t('downloads.emptyText')} /></div>
		{/if}

		{#if recent.length}
			<div class="section" class:gap={!sessions.length && !queued}>
				<div class="section-head"><h2>{t('downloads.recent')}</h2></div>
				<ul class="group">
					{#each recent as s, i (i)}{@render row(s, false)}{/each}
				</ul>
			</div>
		{/if}
	</div>
</Page>

<style>
	.dl {
		align-items: flex-start;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	.head {
		display: flex;
		gap: 8px;
		align-items: baseline;
		min-width: 0;
	}
	.strong {
		font-weight: 500;
		white-space: nowrap;
	}
	.meta,
	.totals {
		font-variant-numeric: tabular-nums;
	}
	/* takes the room beside the heading, so its width stays put while the numbers change and
	   use:steady can hold its height */
	.totals {
		flex: 1;
		min-width: 0;
		text-align: right;
	}
	/* phone: the totals get a line of their own under the heading, instead of wrapping beside it
	   into one line or two as the numbers change */
	@media (max-width: 720px) {
		.section-head:has(.totals) {
			flex-wrap: wrap;
			row-gap: 4px;
		}
		.totals {
			flex-basis: 100%;
			text-align: left;
		}
	}
	.rate {
		flex: none;
		text-align: right;
		font-variant-numeric: tabular-nums;
	}
	/* where the bytes came from: one thin bar, cache in the accent, internet in a quiet grey */
	.split {
		display: flex;
		gap: 2px;
		height: 6px;
		margin-top: 8px;
		max-width: 420px;
	}
	.split span {
		min-width: 0;
		border-radius: 999px;
	}
	.hit {
		background: var(--accent);
	}
	.miss {
		background: var(--label-3);
	}
	/* Gamestash loading ahead: what it fetches goes into the cache, drawn striped to set it apart from a PC */
	.ahead .miss {
		background: repeating-linear-gradient(-45deg, var(--accent) 0 4px, color-mix(in srgb, var(--accent) 45%, transparent) 4px 8px);
	}
	.legend {
		display: flex;
		align-items: center;
		gap: 6px;
	}
	.sw {
		display: inline-block;
		width: 10px;
		height: 10px;
		border-radius: 3px;
	}
	.sw.miss {
		margin-left: 10px;
	}
	.gap {
		margin-top: 32px;
	}
	.quiet {
		padding: 0 2px;
	}
</style>
