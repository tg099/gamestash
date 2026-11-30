<script lang="ts">
	import { bytes, num, speed } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import ActionSheet, { type Action } from '../ActionSheet.svelte';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, nav, ui } from '../ui.svelte.ts';
	import ManualSheet from './ManualSheet.svelte';
	import { prefill, progress, statusText, when, type Job } from './prefill.svelte.ts';

	// Downloads tab, top: what Gamestash loads ahead from the internet, in the order it does it.
	$effect(() => prefill.use(nav.tab === 'downloads'));
	const d = $derived(prefill.data);
	const jobs = $derived(d?.jobs ?? []);
	const finished = $derived(d?.finished ?? []);
	const admin = $derived(!!app.user?.is_admin);
	let manualOpen = $state(false);
	let showAll = $state(false);

	const STATUS_ICON: Record<string, GlyphName> = { running: 'downloads', starting: 'downloads', idle: 'check', paused: 'pause' };
	const statusIcon = $derived<GlyphName>(d?.status.reason === 'game_mode' ? 'games' : d?.status.reason === 'window' ? 'clock' : (STATUS_ICON[d?.status.state ?? 'idle'] ?? 'pause'));
	const statusTile = $derived(d?.status.state === 'running' || d?.status.state === 'starting' ? 'var(--accent)' : d?.status.state === 'idle' ? 'var(--tile-green)' : 'var(--tile-orange)');

	const reasonKey = (j: Job) => `prefill.reason.${j.reason}` as Key;

	function line(j: Job): string {
		const parts: string[] = [];
		if (j.bytes_total > 0 && j.bytes_done === 0) parts.push(bytes(j.bytes_total));
		else if (j.bytes_total > 0) parts.push(t('prefill.job.of', { done: bytes(j.bytes_done), total: bytes(j.bytes_total) }));
		else parts.push(t('prefill.job.files', { done: num(j.items_done), total: num(j.items_total) }));
		if (j.bytes_needed > 0) parts.push(t('prefill.job.needed', { size: bytes(j.bytes_needed) }));
		else if (j.state !== 'paused' && j.bytes_total > 0) parts.push(t('prefill.job.allCached'));
		return parts.join(' · ');
	}

	function stateLine(j: Job): string {
		if (j.state === 'paused') return t('prefill.job.paused');
		const eta = j.eta ? t('prefill.eta', { when: when(j.eta) }) : t('prefill.job.etaUnknown');
		const what = j.state === 'running' && d?.status.state === 'running' ? t('prefill.job.running') : t('prefill.job.waiting');
		return `${what} · ${eta}`;
	}

	function finishedLine(j: Job): string {
		const at = ago(j.finished_at);
		if (j.state === 'cancelled') return t('prefill.done.cancelled', { ago: at });
		if (j.state === 'failed') return t('prefill.done.failed', { ago: at });
		const base = t('prefill.done.done', { ago: at, size: bytes(j.bytes_fetched) });
		return j.items_failed > 0 ? `${base} · ${t('prefill.done.someFailed', { n: num(j.items_failed) })}` : base;
	}

	async function act(j: Job, what: 'pause' | 'resume' | 'top' | 'cancel') {
		try {
			await prefill.act(j, what);
			if (what === 'cancel') ui.say(t('prefill.job.cancelledToast', { title: j.title }), 'trash');
			if (what === 'top') ui.say(t('prefill.job.topToast', { title: j.title }), 'arrowUp');
		} catch (e) {
			ui.fail(e);
		}
	}

	// more actions for a job: an action sheet, the same on phone and desktop
	let menuFor = $state<Job | null>(null);
	const menu = $derived.by<Action[]>(() => {
		const j = menuFor;
		if (!j) return [];
		return [
			...(jobs[0]?.id !== j.id ? [{ label: t('prefill.job.top'), run: () => act(j, 'top') }] : []),
			{ label: t('prefill.job.cancel'), role: 'destructive' as const, run: () => act(j, 'cancel') }
		];
	});

	function clear() {
		ui.ask = {
			title: t('prefill.done.clearQ'),
			message: t('prefill.done.clearMsg'),
			label: t('prefill.done.clear'),
			run: () => prefill.clearFinished().catch(ui.fail)
		};
	}
</script>

{#if d}
	<div class="section">
		<div class="section-head">
			<h2>{t('prefill.queue.title')}</h2>
			{#if admin}<button class="gbtn glass lq" onclick={() => (manualOpen = true)}><Glyph name="plus" size={16} weight={2.6} />{t('prefill.manual.short')}</button>{/if}
		</div>
		<ul class="group">
			<li>
				<div class="cell status" style:--inset="60px">
					<span class="tile-icon" style:background={statusTile}><Glyph name={statusIcon} size={18} weight={2.2} /></span>
					<span class="grow">
						<span class="b strong">{statusText(d, speed)}</span>
						{#if jobs.length && d.total.bytes_needed > 0}
							<span class="b t-foot t-2">
								{t('prefill.queue.left', { size: bytes(d.total.bytes_needed), n: jobs.length })}{d.total.eta ? ` · ${t('prefill.eta', { when: when(d.total.eta) })}` : ''}
							</span>
						{:else if !jobs.length}
							<span class="b t-foot t-2">{t('prefill.queue.emptyText')}</span>
						{/if}
					</span>
					{#if d.status.state === 'running' && d.status.limit}
						<span class="tag">{t('prefill.queue.cap', { speed: speed(d.status.limit) })}</span>
					{/if}
				</div>
			</li>
			{#each jobs as j, i (j.id)}
				{@const p = progress(j)}
				<li>
					<div class="cell job" class:paused={j.state === 'paused'} style:--inset="16px">
						<span class="grow">
							<span class="b head">
								<span class="strong clip">{j.title}</span>
								<span class="tag" class:accent={i === 0 && j.state !== 'paused'}>{t(reasonKey(j))}</span>
							</span>
							<span
								class="bar"
								role="progressbar"
								aria-label={j.title}
								aria-valuemin="0"
								aria-valuemax="100"
								aria-valuenow={Math.round(p * 100)}
							><span style:transform="translateX({(p - 1) * 100}%)"></span></span>
							<span class="b t-foot t-2">{line(j)}</span>
							<span class="b t-foot t-2">{stateLine(j)}{j.requested_by && j.reason === 'request' ? ` · ${t('prefill.job.by', { name: j.requested_by })}` : ''}</span>
						</span>
						{#if j.can_manage}
							<span class="acts">
								{#if j.state === 'paused'}
									<button class="gbtn round glass lq" onclick={() => act(j, 'resume')} aria-label={t('prefill.job.resume')} title={t('prefill.job.resume')}>
										<Glyph name="play" size={16} />
									</button>
								{:else}
									<button class="gbtn round glass lq" onclick={() => act(j, 'pause')} aria-label={t('prefill.job.pause')} title={t('prefill.job.pause')}>
										<Glyph name="pause" size={16} />
									</button>
								{/if}
								<button class="gbtn round glass lq" onclick={() => (menuFor = j)} aria-label={t('prefill.job.more', { title: j.title })} title={t('prefill.job.moreShort')}>
									<Glyph name="more" size={18} weight={2.4} />
								</button>
							</span>
						{/if}
					</div>
				</li>
			{/each}
		</ul>
		{#if jobs.length > 1}<p class="section-foot">{t('prefill.queue.foot')}</p>{/if}
	</div>

	{#if finished.length}
		{@const shown = showAll ? finished : finished.slice(0, 3)}
		<div class="section">
			<div class="section-head">
				<h2>{t('prefill.done.title')}</h2>
				{#if admin}<button class="gbtn glass lq" onclick={clear}>{t('prefill.done.clear')}</button>{/if}
			</div>
			<ul class="group">
				{#each shown as j (j.id)}
					<li>
						<div class="cell" style:--inset="60px">
							<span class="tile-icon" style:background={j.state === 'done' ? 'var(--tile-green)' : j.state === 'failed' ? 'var(--tile-red)' : 'var(--tile-grey)'}>
								<Glyph name={j.state === 'done' ? 'check' : j.state === 'failed' ? 'alert' : 'x'} size={17} weight={2.6} />
							</span>
							<span class="grow">
								<span class="b clip">{j.title}</span>
								<span class="b t-foot t-2">{finishedLine(j)}</span>
							</span>
						</div>
					</li>
				{/each}
				{#if finished.length > 3}
					<li>
						<button class="cell center" onclick={() => (showAll = !showAll)}>
							<span class="grow tintc">{showAll ? t('prefill.done.less') : t('prefill.done.all', { n: finished.length })}</span>
						</button>
					</li>
				{/if}
			</ul>
		</div>
	{/if}
{/if}

<ManualSheet bind:open={manualOpen} />
<ActionSheet
	bind:open={() => !!menuFor, (v) => !v && (menuFor = null)}
	title={menuFor?.title ?? ''}
	message={t('prefill.job.menuMsg')}
	actions={menu}
/>

<style>
	.strong {
		font-weight: 500;
	}
	.head {
		display: flex;
		align-items: center;
		gap: 8px;
		min-width: 0;
	}
	.head .tag {
		flex: none;
	}
	.job {
		align-items: center;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.job.paused .bar span {
		background: var(--label-3);
	}
	.bar {
		display: block;
		height: 6px;
		margin: 8px 0 8px;
		max-width: 520px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 15%, transparent);
		overflow: hidden;
	}
	.bar span {
		display: block;
		height: 100%;
		min-width: 6px;
		border-radius: 999px;
		background: var(--accent);
		width: 100%;
		transition: transform 800ms var(--ease);
	}
	.acts {
		display: flex;
		flex: none;
		gap: 6px;
	}
	.acts .gbtn {
		width: 38px;
		min-width: 38px;
		height: 38px;
	}
	.status .tag {
		flex: none;
	}
	.section-head .gbtn {
		gap: 4px;
	}
	@media (prefers-reduced-motion: reduce) {
		.bar span {
			transition: none;
		}
	}
</style>
