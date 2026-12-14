<script lang="ts">
	import { steady } from '../steady.ts';
	import { bytes, num, speed } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import ActionSheet, { type Action } from '../ActionSheet.svelte';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, nav, ui } from '../ui.svelte.ts';
	import { steam } from '../steam/steam.svelte.ts';
	import ManualSheet from './ManualSheet.svelte';
	import { hintText, prefill, progress, statusText, when, type Job } from './prefill.svelte.ts';

	// Downloads tab, top: what Gamestash loads ahead from the internet, in the order it does it.
	$effect(() => prefill.use(nav.tab === 'downloads'));
	const d = $derived(prefill.data);
	const served = $derived(d?.jobs ?? []);
	// after a drop the new order shows at once, until the server's list has caught up
	let pending = $state<number[] | null>(null);
	const jobs = $derived.by(() => {
		if (!pending) return served;
		const by = new Map(served.map((j) => [j.id, j]));
		const list = pending.map((id) => by.get(id)).filter((j): j is Job => !!j);
		return [...list, ...served.filter((j) => !pending!.includes(j.id))];
	});
	const finished = $derived(d?.finished ?? []);
	const admin = $derived(!!app.user?.is_admin);
	let manualOpen = $state(false);
	let showAll = $state(false);

	const STATUS_ICON: Record<string, GlyphName> = { running: 'downloads', starting: 'downloads', idle: 'check', paused: 'pause' };
	const statusIcon = $derived<GlyphName>(d?.status.reason === 'game_mode' ? 'games' : d?.status.reason === 'window' ? 'clock' : (STATUS_ICON[d?.status.state ?? 'idle'] ?? 'pause'));
	const statusTile = $derived(d?.status.state === 'running' || d?.status.state === 'starting' ? 'var(--accent)' : d?.status.state === 'idle' ? 'var(--tile-green)' : 'var(--tile-orange)');

	type BlockingGame = { appId: number; name: string };
	const blockingGames = $derived.by<BlockingGame[]>(() => {
		if (d?.status.reason !== 'game_mode') return [];
		const seen = new Set<number>();
		const list: BlockingGame[] = [];
		for (const s of d.game_mode.sources) {
			if (!s.id.startsWith('steam:') || !s.game_id || !/^\d+$/.test(s.game_id)) continue;
			const appId = Number(s.game_id);
			if (!Number.isSafeInteger(appId) || appId <= 0 || seen.has(appId)) continue;
			seen.add(appId);
			list.push({ appId, name: s.reason?.trim() || t('steam.gm.appFallback', { id: appId }) });
		}
		return list;
	});
	let ignoring = $state(false);
	let ignoreMenuOpen = $state(false);
	$effect(() => {
		if (ignoreMenuOpen && blockingGames.length === 0) ignoreMenuOpen = false;
	});
	const ignoreActions = $derived<Action[]>(
		blockingGames.map((g) => ({
			label: g.name,
			run: () => ignoreBlocking(g)
		}))
	);

	async function ignoreBlocking(g: BlockingGame) {
		if (ignoring) return;
		ignoring = true;
		try {
			await steam.ignoreGameMode(g.appId, true);
			await Promise.all([prefill.load(), steam.load()]);
			ui.say(t('prefill.gm.ignoredToast', { game: g.name }), 'check', 'good', async () => {
				try {
					await steam.ignoreGameMode(g.appId, false);
					await Promise.all([prefill.load(), steam.load()]);
				} catch (e) {
					ui.fail(e);
				}
			});
		} catch (e) {
			ui.fail(e);
		} finally {
			ignoring = false;
		}
	}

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
		const parts: string[] = [];
		if (j.state === 'paused') parts.push(t('prefill.job.paused'));
		else {
			const what = j.state === 'running' && d?.status.state === 'running' ? t('prefill.job.running') : t('prefill.job.waiting');
			parts.push(what, j.eta ? t('prefill.eta', { when: when(j.eta) }) : t('prefill.job.etaUnknown'));
		}
		if (j.requested_by && j.reason === 'request') parts.push(t('prefill.job.by', { name: j.requested_by }));
		const hint = hintText(j);
		if (hint) parts.push(hint);
		return parts.join(' · ');
	}

	const placed = $derived(admin && !!d?.smart_order && jobs.some((j) => j.placed));
	async function autoOrder() {
		try {
			await prefill.autoOrder();
			ui.say(t('prefill.queue.autoToast'), 'check');
		} catch (e) {
			ui.fail(e);
		}
	}

	function finishedLine(j: Job): string {
		const at = ago(j.finished_at);
		if (j.state === 'cancelled') return t('prefill.done.cancelled', { ago: at });
		if (j.state === 'failed') return t('prefill.done.failed', { ago: at });
		const base = t('prefill.done.done', { ago: at, size: bytes(j.bytes_fetched) });
		return j.items_failed > 0 ? `${base} · ${t('prefill.done.someFailed', { n: num(j.items_failed) })}` : base;
	}

	let busyJobs = $state<Record<number, boolean>>({});

	async function act(j: Job, what: 'pause' | 'resume' | 'top' | 'cancel') {
		if (busyJobs[j.id]) return;
		busyJobs = { ...busyJobs, [j.id]: true };
		try {
			await prefill.act(j, what);
			if (what === 'cancel') ui.say(t('prefill.job.cancelledToast', { title: j.title }), 'trash');
			if (what === 'top') ui.say(t('prefill.job.topToast', { title: j.title }), 'arrowUp');
		} catch (e) {
			ui.fail(e);
		} finally {
			const next = { ...busyJobs };
			delete next[j.id];
			busyJobs = next;
		}
	}

	// ---------------------------------------------------------------- reordering
	// Admins drag a job by its handle (mouse or finger); the others make room as it passes. Arrow keys on
	// the handle move it one place.
	const canOrder = $derived(admin && jobs.length > 1);
	let rows = $state<HTMLElement[]>([]);
	let drag = $state<{ id: number; from: number; to: number; dy: number; startY: number; rects: DOMRect[] } | null>(null);

	function grab(e: PointerEvent, i: number) {
		if (e.button !== 0) return;
		e.preventDefault();
		(e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
		drag = { id: jobs[i].id, from: i, to: i, dy: 0, startY: e.clientY, rects: jobs.map((_, k) => rows[k].getBoundingClientRect()) };
	}

	function move(e: PointerEvent) {
		if (!drag) return;
		const r = drag.rects;
		const top = r[0].top - r[drag.from].top;
		const bottom = r[r.length - 1].bottom - r[drag.from].bottom;
		const dy = Math.max(top, Math.min(bottom, e.clientY - drag.startY));
		const center = r[drag.from].top + r[drag.from].height / 2 + dy;
		let to = drag.from;
		for (let k = drag.from + 1; k < r.length; k++) if (center > r[k].top + r[k].height / 2) to = k;
		for (let k = drag.from - 1; k >= 0; k--) if (center < r[k].top + r[k].height / 2) to = k;
		drag.dy = dy;
		drag.to = to;
	}

	function drop() {
		if (!drag) return;
		const { id, from, to } = drag;
		drag = null;
		if (from === to) return;
		// the list may have changed under the finger (a job finished, the next poll): move the job that
		// was grabbed, not whatever sits at its old place now
		const now = jobs.findIndex((j) => j.id === id);
		if (now >= 0) place(now, Math.min(to, jobs.length - 1));
	}

	/** how far a row moves aside while another is dragged past it */
	function shift(k: number): number {
		if (!drag || k === drag.from) return 0;
		const h = drag.rects[drag.from].height;
		if (drag.from < drag.to && k > drag.from && k <= drag.to) return -h;
		if (drag.to < drag.from && k >= drag.to && k < drag.from) return h;
		return 0;
	}

	function key(e: KeyboardEvent, i: number) {
		const to = e.key === 'ArrowUp' ? i - 1 : e.key === 'ArrowDown' ? i + 1 : -1;
		if (to < 0 || to >= jobs.length) return;
		e.preventDefault();
		place(i, to);
		// the handle keeps the focus where the job went
		requestAnimationFrame(() => rows[to]?.querySelector<HTMLElement>('.grip')?.focus());
	}

	async function place(from: number, to: number) {
		const ids = jobs.map((j) => j.id);
		const [id] = ids.splice(from, 1);
		ids.splice(to, 0, id);
		pending = ids;
		try {
			await prefill.reorder(ids, id);
		} catch (e) {
			ui.fail(e);
		} finally {
			// the server's list counts from here on (unless another move is already on its way)
			if (pending === ids) pending = null;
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
						<!-- the second line stays while there are jobs, and both only grow: the speed and what
						     is left change every few seconds, the cell keeps its height -->
						<span class="b strong live" use:steady>{statusText(d, speed)}</span>
						{#if jobs.length}
							<span class="b t-foot t-2 live" use:steady>
								{#if d.total.bytes_needed > 0}{t('prefill.queue.left', { size: bytes(d.total.bytes_needed), n: jobs.length })}{d.total.eta ? ` · ${t('prefill.eta', { when: when(d.total.eta) })}` : ''}{:else}{t('prefill.job.allCached').replace(/^./, (c) => c.toUpperCase())}{/if}
							</span>
						{:else}
							<span class="b t-foot t-2">{t('prefill.queue.emptyText')}</span>
						{/if}
					</span>
					{#if d.status.state === 'running' && d.status.limit}
						<span class="tag">{t('prefill.queue.cap', { speed: speed(d.status.limit) })}</span>
					{:else if admin && blockingGames.length}
						<button
							type="button"
							class="cell-pill"
							disabled={ignoring}
							onclick={() => (blockingGames.length === 1 ? ignoreBlocking(blockingGames[0]) : (ignoreMenuOpen = true))}
						>{t('prefill.gm.ignore')}</button>
					{/if}
				</div>
			</li>
			{#each jobs as j, i (j.id)}
				{@const p = progress(j)}
				<li
					bind:this={rows[i]}
					class="row"
					class:lifted={drag?.id === j.id}
					class:moving={!!drag}
					style:transform={drag ? `translateY(${drag.id === j.id ? drag.dy : shift(i)}px)` : undefined}
				>
					<div class="cell job" class:paused={j.state === 'paused'} style:--inset={canOrder ? '52px' : '16px'}>
						{#if canOrder}
							<button
								class="grip"
								aria-label={t('prefill.job.drag', { title: j.title })}
								title={t('prefill.job.drag', { title: j.title })}
								onpointerdown={(e) => grab(e, i)}
								onpointermove={move}
								onpointerup={drop}
								onpointercancel={drop}
								onkeydown={(e) => key(e, i)}
							>
								<Glyph name="grip" size={20} weight={2.2} />
							</button>
						{/if}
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
							<span class="b t-foot t-2 live" use:steady>{line(j)}</span>
							<span class="b t-foot t-2 live" use:steady>{stateLine(j)}</span>
						</span>
						{#if j.can_manage}
							<span class="acts">
								{#if j.state === 'paused'}
									<button class="gbtn round glass lq" disabled={!!busyJobs[j.id]} onclick={() => act(j, 'resume')} aria-label={t('prefill.job.resume')} title={t('prefill.job.resume')}>
										<Glyph name="play" size={16} />
									</button>
								{:else}
									<button class="gbtn round glass lq" disabled={!!busyJobs[j.id]} onclick={() => act(j, 'pause')} aria-label={t('prefill.job.pause')} title={t('prefill.job.pause')}>
										<Glyph name="pause" size={16} />
									</button>
								{/if}
								<button class="gbtn round glass lq" disabled={!!busyJobs[j.id]} onclick={() => (menuFor = j)} aria-label={t('prefill.job.more', { title: j.title })} title={t('prefill.job.moreShort')}>
									<Glyph name="more" size={18} weight={2.4} />
								</button>
							</span>
						{/if}
					</div>
				</li>
			{/each}
			{#if placed}
				<li>
					<button class="cell center" onclick={autoOrder}>
						<span class="grow tintc">{t('prefill.queue.auto')}</span>
					</button>
				</li>
			{/if}
		</ul>
		{#if jobs.length > 1}
			<p class="section-foot">
				{d.smart_order ? t(canOrder ? 'prefill.queue.footSmartDrag' : 'prefill.queue.footSmart') : t(canOrder ? 'prefill.queue.footDrag' : 'prefill.queue.foot')}
			</p>
		{/if}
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
<ActionSheet
	bind:open={ignoreMenuOpen}
	title={t('prefill.gm.ignorePickTitle')}
	message={t('prefill.gm.ignorePickMsg')}
	actions={ignoreActions}
/>

<style>
	.live {
		font-variant-numeric: tabular-nums;
	}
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
	.row {
		position: relative;
	}
	.row.moving:not(.lifted) {
		transition: transform 200ms var(--ease);
	}
	.row.lifted {
		z-index: 2;
		background: var(--sheet-solid);
		box-shadow: 0 10px 28px -10px rgb(0 0 0 / 0.35);
	}
	/* the hairline above a row would travel with it */
	.row.moving > .cell::before {
		opacity: 0;
	}
	.grip {
		flex: none;
		display: grid;
		place-items: center;
		width: 28px;
		height: 44px;
		margin: -4px 0 -4px -4px;
		border-radius: 8px;
		color: var(--label-3);
		cursor: grab;
		touch-action: none;
	}
	.row.lifted .grip {
		cursor: grabbing;
		color: var(--label-2);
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
		.bar span,
		.row.moving:not(.lifted) {
			transition: none;
		}
	}
</style>
