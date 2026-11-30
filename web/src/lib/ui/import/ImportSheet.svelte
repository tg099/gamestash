<script lang="ts">
	import { bytes, num, speed, waited } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import PlatformBars from '../PlatformBars.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { importer, type Report } from './importer.svelte.ts';

	// Admin: take over the old LanCache cache in place. Explains what happens, shows the folder, the check,
	// the run while it goes, and what came of it.
	$effect(() => {
		if (importer.open) importer.load().catch(ui.fail);
	});

	const st = $derived(importer.status);
	const job = $derived(st?.job ?? null);
	const check = $derived(st?.check ?? null);
	const result = $derived(st?.result ?? null);
	// the newer of check and import is what's worth showing first
	const latest = $derived<Report | null>(
		[check, result].filter((r): r is Report => !!r).sort((a, b) => (b.finished_at ?? 0) - (a.finished_at ?? 0))[0] ?? null
	);
	const usable = $derived(!!st?.dir && st.dir_exists);
	// what the folder looked like at the last look; after a finished takeover only a new run says something new
	const seen = $derived(job ?? (st?.completed_at ? null : latest));
	const warnRecent = $derived(seen?.recent ?? 0);
	const blocked = $derived(seen ? seen.blocked_dirs + skippedOf(seen, 'permission') + (seen.read_only ? 1 : 0) : 0);
	const total = $derived(check && check.finished_at && !check.cancelled ? check.files : 0);
	const progress = $derived(job && total > 0 ? Math.min(1, job.files / total) : null);

	function skippedOf(r: Report | null, name: string) {
		return r?.skipped.find((s) => s.name === name)?.files ?? 0;
	}
	const reason = (name: string) => t(`import.reason.${name}` as Key);
	const asBars = (r: Report) => r.services.map((s) => ({ service: s.name, bytes: s.bytes, objects: s.files }));

	async function run(what: 'check' | 'start') {
		try {
			await (what === 'check' ? importer.check() : importer.start());
		} catch (e) {
			ui.fail(e);
		}
	}
	function start() {
		ui.ask = {
			title: t('import.confirmTitle'),
			message: t('import.confirmText'),
			label: st?.resumable ? t('import.resume') : t('import.start'),
			run: () => run('start')
		};
	}
	async function cancel() {
		try {
			await importer.cancel();
		} catch (e) {
			ui.fail(e);
		}
	}
</script>

<Sheet bind:open={importer.open} label={t('import.title')}>
	{#snippet header()}
		<SheetBar title={t('import.title')} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (importer.open = false) }} />
	{/snippet}
	<div class="wrap">
		<p class="intro">{t('import.intro')}</p>

		<div class="section">
			<div class="section-head"><span class="caps">{t('import.folder')}</span></div>
			<div class="group">
				<div class="cell">
					<span class="grow">
						<span class="b">{t('import.source')}</span>
						{#if st?.dir}<span class="b t-foot t-2 mono path">{st.dir}</span>{/if}
					</span>
					{#if st}
						{#if !st.dir}<span class="tag">{t('import.notSet')}</span>
						{:else if !st.dir_exists}<span class="tag bad">{t('import.missing')}</span>
						{:else}<span class="tag good">{t('import.found')}</span>{/if}
					{/if}
				</div>
			</div>
			{#if st && !st.dir}<p class="section-foot">{t('import.notSetHint')}</p>
			{:else if st && !st.dir_exists}<p class="section-foot warn">{t('import.missingHint')}</p>
			{:else if st?.writable === false}<p class="section-foot warn">{t('import.readonlyHint')}</p>
			{:else if st}<p class="section-foot">{t('import.folderHint')}</p>{/if}
		</div>

		{#if !st?.completed_at && !job}
			<div class="section">
				<div class="section-head"><span class="caps">{t('import.how')}</span></div>
				<ol class="group">
					{#each [1, 2, 3, 4] as n (n)}
						<li>
							<div class="cell step" style:--inset="60px">
								<span class="num" aria-hidden="true">{n}</span>
								<span class="grow">
									<span class="b strong">{t(`import.step${n}` as Key)}</span>
									<span class="b t-foot t-2">{t(`import.step${n}Text` as Key)}</span>
								</span>
							</div>
						</li>
					{/each}
				</ol>
				<p class="section-foot warn">{t('import.noWayBack')}</p>
			</div>
		{/if}

		{#if warnRecent > 0 || blocked > 0}
			<div class="section">
				<div class="group notes">
					{#if warnRecent > 0}
						<div class="cell note">
							<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="alert" size={18} weight={2.2} /></span>
							<span class="grow t-sub">{t('import.recent', { n: num(warnRecent) })}</span>
						</div>
					{/if}
					{#if blocked > 0}
						<div class="cell note">
							<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="shield" size={18} weight={2.2} /></span>
							<span class="grow t-sub">{t('import.blocked', { n: num(blocked) })}</span>
						</div>
					{/if}
				</div>
			</div>
		{/if}

		{#if job}
			<div class="section" aria-live="polite">
				<div class="section-head"><span class="caps">{job.mode === 'check' ? t('import.checking') : t('import.importing')}</span></div>
				<div class="group">
					<div class="cell run">
						<span class="grow">
							<span class="b strong">
								{progress !== null ? t('import.filesOf', { done: num(job.files), total: num(total) }) : t('import.filesSeen', { done: num(job.files) })}
							</span>
							<span
								class="meter"
								class:busy={progress === null}
								role="progressbar"
								aria-label={job.mode === 'check' ? t('import.checking') : t('import.importing')}
								aria-valuemin="0"
								aria-valuemax="100"
								aria-valuenow={progress !== null ? Math.round(progress * 100) : undefined}
							>
								<span style:transform={progress !== null ? `translateX(${Math.max(2, progress * 100) - 100}%)` : undefined}></span>
							</span>
						</span>
					</div>
					<div class="cell">
						<span class="grow">{job.mode === 'check' ? t('import.usable') : t('import.taken')}</span>
						<span class="value">{bytes(job.mode === 'check' ? job.found_bytes : job.imported_bytes)}</span>
					</div>
					<div class="cell">
						<span class="grow">{t('import.read')}</span>
						<span class="value">{bytes(job.bytes)}</span>
					</div>
					{#if st?.rate}
						<div class="cell">
							<span class="grow">{t('import.rate')}</span>
							<span class="value">{t('import.rateValue', { speed: speed(st.rate), files: num(Math.round(st.file_rate ?? 0)) })}</span>
						</div>
					{/if}
					{#if st?.eta_seconds != null}
						<div class="cell">
							<span class="grow">{t('import.eta')}</span>
							<span class="value">{t('import.etaValue', { d: waited(st.eta_seconds) })}</span>
						</div>
					{/if}
				</div>
				<p class="section-foot">{t('import.runHint')}</p>
				<div class="actions">
					<button class="pb pb-gray" onclick={cancel}>{t('import.cancel')}</button>
				</div>
			</div>
		{:else}
			{#if latest}
				{@render report(latest)}
			{/if}
			{#if usable}
				<div class="section">
					<div class="actions">
						<button class="pb pb-gray" onclick={() => run('check')}>{check ? t('import.checkAgain') : t('import.check')}</button>
						<button class="pb pb-fill" onclick={start} disabled={st?.writable === false || (!check && !st?.resumable && !st?.completed_at)}>
							{st?.resumable ? t('import.resume') : t('import.start')}
						</button>
					</div>
					{#if st?.resumable}<p class="section-foot center">{t('import.resumeHint')}</p>
					{:else if !check && !st?.completed_at}<p class="section-foot center">{t('import.checkFirst')}</p>{/if}
				</div>
			{/if}
		{/if}
	</div>
</Sheet>

{#snippet report(r: Report)}
	{@const isCheck = r.mode === 'check'}
	{@const size = isCheck ? r.found_bytes : r.imported_bytes}
	{@const files = isCheck ? r.found : r.imported}
	<div class="section">
		<div class="section-head">
			<span class="caps">{isCheck ? t('import.checkResult') : t('import.importResult')}</span>
			<span class="t-foot t-2 when">{ago(r.finished_at)}</span>
		</div>
		<div class="group">
			<div class="cell sum">
				<span class="grow">
					<span class="b t-sub t-2">{isCheck ? t('import.usable') : t('import.imported')}</span>
					<span class="b big">{bytes(size)}</span>
					<span class="b t-foot t-2">{t('import.usableValue', { files: num(files) })}</span>
				</span>
			</div>
		</div>
		{#if r.error}<p class="section-foot warn">{t(`import.error.${r.error}` as Key)}</p>
		{:else if r.cancelled}<p class="section-foot warn">{isCheck ? t('import.checkCancelled') : t('import.cancelled')}</p>
		{:else if !isCheck && st?.completed_at}<p class="section-foot">{t('import.doneFoot', { ago: ago(st.completed_at) })}</p>
		{:else if isCheck && r.found === 0}<p class="section-foot warn">{t('import.nothing')}</p>{/if}
	</div>

	{#if r.services.length}
		<div class="section">
			<div class="section-head"><span class="caps">{t('import.perPlatform')}</span></div>
			<PlatformBars services={asBars(r)} total={size} />
		</div>
	{/if}

	{#if r.skipped.length}
		<div class="section">
			<div class="section-head"><span class="caps">{t('import.skipped')}</span></div>
			<ul class="group">
				{#each r.skipped as s (s.name)}
					<li>
						<div class="cell">
							<span class="grow shrink">{reason(s.name)}</span>
							<span class="value nowrap">{t('import.skippedValue', { files: num(s.files), n: s.files, size: bytes(s.bytes) })}</span>
						</div>
					</li>
				{/each}
			</ul>
			<p class="section-foot">{t('import.skippedFoot')}</p>
		</div>
	{/if}
{/snippet}

<style>
	.wrap {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.intro {
		margin: 0 24px 24px;
		font-size: var(--f-body);
		line-height: 1.4;
		color: var(--label);
		text-wrap: pretty;
	}
	.path {
		overflow-wrap: anywhere;
	}
	.strong {
		font-weight: 500;
	}
	.step {
		align-items: flex-start;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.num {
		display: grid;
		place-items: center;
		flex: none;
		width: 30px;
		height: 30px;
		border-radius: 50%;
		background: var(--fill-3);
		color: var(--label-2);
		font-size: var(--f-sub);
		font-weight: 600;
		font-variant-numeric: tabular-nums;
	}
	ol.group,
	ul.group {
		list-style: none;
	}
	.note {
		align-items: flex-start;
	}
	.note .grow {
		line-height: 1.38;
		padding-top: 4px;
	}
	.run {
		padding-top: 16px;
		padding-bottom: 16px;
	}
	.meter {
		display: block;
		height: 8px;
		margin-top: 10px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
		width: 100%;
		transition: transform 600ms var(--ease);
	}
	/* no total known yet: a short bar that travels */
	.meter.busy span {
		width: 28%;
		animation: travel 1.6s ease-in-out infinite alternate;
	}
	@keyframes travel {
		from {
			transform: translateX(-10%);
		}
		to {
			transform: translateX(270%);
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.meter span {
			transition: none;
		}
		.meter.busy span {
			animation: none;
			width: 100%;
			opacity: 0.45;
		}
	}
	.value {
		font-variant-numeric: tabular-nums;
	}
	/* the label wraps, the figures stay on one line */
	.nowrap {
		flex: none;
		white-space: nowrap;
	}
	.cell > .grow.shrink {
		flex: 1 1 auto;
		max-width: none;
	}
	.sum {
		padding-top: 16px;
		padding-bottom: 16px;
	}
	.big {
		margin: 2px 0;
		font-size: var(--f-t1);
		font-weight: 600;
		letter-spacing: var(--tr-t1);
		font-variant-numeric: tabular-nums;
	}
	.when {
		padding: 0 16px;
	}
	.actions {
		display: flex;
		flex-wrap: wrap;
		justify-content: center;
		gap: 12px;
	}
	.actions .pb {
		flex: 1 1 160px;
		max-width: 260px;
	}
	.center {
		text-align: center;
	}
</style>
