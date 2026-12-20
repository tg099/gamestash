<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes, num, percent, serviceName } from '#lib/format.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import StorageNotice from '../StorageNotice.svelte';
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import JobList from './JobList.svelte';
	import { diskSpeed, groupLabel, LAN, manage, since, type Health, type Removal, type Tidy } from './manage.svelte.ts';

	let { active }: { active: boolean } = $props();

	// Admin: what is on the disk and what can be done about it. Platforms lead to their games; checks,
	// devices, the size limit and the history of what was removed live here too.
	$effect(() => {
		if (!active) return;
		// only opening loads; the loaders read state that must not become a dependency
		untrack(() => {
			manage.open = true;
			manage.loadStorage().catch(ui.fail);
			manage.loadJobs().catch(() => {});
		});
		return () => (manage.open = false);
	});

	const corrupt = $derived(manage.storageError === 'corrupt' || cache.summaryError === 'corrupt');
	const s = $derived(manage.storage);
	const st = $derived(manage.settings);
	const h = $derived(manage.health);
	const fill = $derived(st && st.limit_bytes > 0 ? st.used_bytes / st.limit_bytes : 0);
	const checking = $derived(manage.running.some((j) => j.kind !== 'delete'));
	const clearing = $derived(manage.running.some((j) => j.kind === 'delete' && !j.service));
	const tidying = $derived(manage.running.some((j) => j.kind === 'tidy'));
	const stray = $derived(h && !h.cleaned ? h.orphans + h.temp_files : 0);

	const limitMode = $derived(!st ? '' : st.limit_override > 0 ? t('manage.limitFixedShort') : st.env_limit > 0 ? t('manage.limitEnvShort') : t('manage.limitAuto'));

	function healthText(r: Health | null) {
		if (!r) return t('manage.healthNever');
		const fixed = r.missing + r.wrong_size;
		const parts: string[] = [];
		if (fixed) parts.push(t('manage.healthFixed', { n: num(fixed), size: bytes(r.missing_bytes + r.wrong_size_bytes) }));
		if (!r.cleaned && r.orphans + r.temp_files) parts.push(t('manage.healthStray', { n: num(r.orphans + r.temp_files), size: bytes(r.orphan_bytes + r.temp_bytes) }));
		if (!parts.length) parts.push(t('manage.healthFine', { n: num(r.checked_slices) }));
		return `${parts.join(' · ')} · ${ago(r.finished_at)}`;
	}

	function speedText() {
		const sp = s?.speed;
		if (!sp?.measured) return t('manage.speedNever');
		if (sp.slow) return t('manage.speedSlowSummary', { n: sp.slow, of: sp.measured, ago: ago(sp.last_at) });
		return t('manage.speedFineSummary', { n: sp.measured, speed: diskSpeed(sp.slowest ?? 0), ago: ago(sp.last_at) });
	}

	function tidyText(td: Tidy) {
		const l = td.last;
		if (!l) return t('manage.tidy.never');
		const freed = l.freed + l.other;
		return freed > 0 ? t('manage.tidy.last', { size: bytes(freed), ago: ago(l.at) }) : t('manage.tidy.lastNothing', { ago: ago(l.at) });
	}

	function setAuto(on: boolean) {
		manage.setTidyAuto(on).catch((e) => {
			ui.fail(e);
			manage.loadStorage().catch(() => {});
		});
	}

	function removalWhy(r: Removal) {
		if (r.reason === 'limit') return t('manage.removedFull');
		if (r.reason === 'old') return t('manage.removedOld');
		return r.user_name ? t('manage.removedBy', { name: r.user_name }) : t('manage.removedManual');
	}

	function removalWhat(r: Removal) {
		const g = groupLabel(r.service, r.group);
		return r.game_name ? `${r.game_name} · ${g}` : g;
	}

	function clean() {
		if (!h) return;
		ui.ask = {
			title: t('manage.cleanQ'),
			message: t('manage.cleanMsg', { n: num(h.orphans + h.temp_files), size: bytes(h.orphan_bytes + h.temp_bytes) }),
			label: t('manage.clean'),
			run: () => manage.healthCheck(true)
		};
	}
</script>

	<div class="wrap">
		<JobList />
		{#if corrupt || manage.storageError}
			<StorageNotice {corrupt} retry={() => manage.loadStorage()} />
		{/if}

		{#if st}
			<div class="section">
				<div class="group">
					<div class="usage">
						<p class="used">
							<span class="value">{bytes(st.used_bytes)}</span>
							<span class="t-sub t-2">{t('manage.ofLimit', { limit: bytes(st.limit_bytes) })}</span>
						</p>
						<div class="meter" class:warn={fill > 0.9} role="meter" aria-valuemin="0" aria-valuemax={st.limit_bytes} aria-valuenow={st.used_bytes} aria-label={t('manage.ofLimit', { limit: bytes(st.limit_bytes) })} title={percent(st.used_bytes, st.limit_bytes)}>
							<span style:width={fill > 0 ? `max(4px, ${Math.min(100, fill * 100)}%)` : '0'}></span>
						</div>
						<p class="t-foot t-2">{t('manage.disk', { free: bytes(st.disk_free), total: bytes(st.disk_total) })}</p>
					</div>
					<button class="cell" disabled={corrupt} onclick={() => (manage.limitOpen = true)}>
						<span class="grow">
							<span class="b">{t('manage.limit')}</span>
							<span class="b t-foot t-2">{limitMode}</span>
						</span>
						<span class="value">{bytes(st.limit_bytes)}</span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
					<div class="cell">
						<span class="grow">{t('manage.folder')}</span>
						<span class="value mono path" title={st.cache_dir}><span dir="ltr">{st.cache_dir}</span></span>
					</div>
				</div>
				<p class="section-foot">{t('manage.limitFoot')}</p>
			</div>

			{#if st.tidy && !corrupt}
				<div class="section">
					<div class="section-head"><span class="caps">{t('manage.tidy.head')}</span></div>
					<div class="group">
						<div class="cell">
							<span class="grow">{t('manage.tidy.auto')}</span>
							<Switch bind:checked={() => st.tidy.auto, setAuto} label={t('manage.tidy.auto')} />
						</div>
						<button class="cell" onclick={() => manage.tidyNow()} disabled={tidying}>
							<span class="grow">
								<span class="b">{t('manage.tidy.now')}</span>
								<span class="b t-foot t-2">{tidyText(st.tidy)}</span>
							</span>
							<span class="cell-pill">{t('manage.start')}</span>
						</button>
					</div>
					<p class="section-foot">{t('manage.tidy.foot', { days: st.tidy.grace_days })}</p>
				</div>
			{/if}
		{/if}

		{#if s}
			<div class="section">
				<div class="section-head"><span class="caps">{t('manage.platforms')}</span></div>
				{#if s.platforms.length}
					<ul class="group">
						{#each s.platforms as p (p.service)}
							<li>
								<button class="cell" onclick={() => manage.openPlatform(p.service)}>
									<span class="grow">
										<span class="b strong">{serviceName(p.service)}</span>
										<span class="b t-foot t-2">{t(p.service === 'steam' ? 'manage.depots' : 'manage.sources', { n: num(p.groups) })} · {t('manage.files', { n: num(p.files) })} · {t('manage.used', { ago: since(p.last_used) })}</span>
									</span>
									<span class="value fig">{bytes(p.bytes)}</span>
									<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
								</button>
							</li>
						{/each}
					</ul>
				{:else}
					<div class="group"><p class="cell t-2">{t('manage.empty')}</p></div>
				{/if}
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('manage.checks')}</span></div>
				<div class="group">
					<button class="cell" style:--inset="60px" onclick={() => manage.speedCheck()} disabled={corrupt || checking || !s.platforms.length}>
						<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="bolt" size={18} weight={2.2} /></span>
						<span class="grow">
							<span class="b">{t('manage.speedAll')}</span>
							<span class="b t-foot t-2" class:warn-text={s.speed?.slow}>{speedText()}</span>
						</span>
						<span class="cell-pill">{t('manage.start')}</span>
					</button>
					<button class="cell" style:--inset="60px" onclick={() => manage.healthCheck()} disabled={corrupt || checking}>
						<span class="tile-icon" style:background="var(--tile-green)"><Glyph name="shield" size={18} weight={2.2} /></span>
						<span class="grow">
							<span class="b">{t('manage.health')}</span>
							<span class="b t-foot t-2">{healthText(h)}</span>
						</span>
						<span class="cell-pill">{t('manage.start')}</span>
					</button>
					{#if stray && h && !corrupt}
						<button class="cell" style:--inset="60px" onclick={clean} disabled={checking}>
							<span class="tile-icon" style:background="var(--tile-red)"><Glyph name="trash" size={18} weight={2.2} /></span>
							<span class="grow danger">{t('manage.cleanStray', { size: bytes(h.orphan_bytes + h.temp_bytes) })}</span>
						</button>
					{/if}
				</div>
				<p class="section-foot">{t('manage.checksFoot', { lan: diskSpeed(s.lan_speed || LAN) })}</p>
			</div>

			<div class="section">
				<div class="group">
					<button class="cell" style:--inset="60px" onclick={() => (manage.devicesOpen = true)}>
						<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="monitor" size={18} weight={2.2} /></span>
						<span class="grow">{t('manage.devices')}</span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
				</div>
			</div>

			<div class="section">
				<div class="group">
					<button class="cell" style:--inset="60px" onclick={() => manage.confirmClear()} disabled={corrupt || clearing || !st?.used_bytes}>
						<span class="tile-icon" style:background="var(--tile-red)"><Glyph name="trash" size={18} weight={2.2} /></span>
						<span class="grow">
							<span class="b danger">{t('manage.clearCell')}</span>
							<span class="b t-foot t-2">{t('manage.clearCellText')}</span>
						</span>
					</button>
				</div>
			</div>
		{/if}

		{#if st?.removals.length}
			<div class="section">
				<div class="section-head"><span class="caps">{t('manage.removed')}</span></div>
				<ul class="group">
					{#each st.removals.slice(0, 8) as r, i (i)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip">{removalWhat(r)} <span class="t-2">· {serviceName(r.service)}</span></span>
									<span class="b t-foot t-2">
										{bytes(r.bytes)} · {removalWhy(r)} · {ago(r.at)}
									</span>
								</span>
							</div>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('manage.removedFoot')}</p>
			</div>
		{/if}
	</div>

<style>
	/* the sections flow straight into the settings page's columns */
	.wrap {
		display: contents;
	}
	.usage {
		display: grid;
		gap: 8px;
		padding: 16px 16px 16px;
	}
	.used {
		display: flex;
		align-items: baseline;
		flex-wrap: wrap;
		gap: 4px 10px;
	}
	.used .value {
		font-size: var(--f-t2);
		font-weight: 600;
		letter-spacing: var(--tr-t2);
		font-variant-numeric: tabular-nums;
	}
	.meter {
		height: 8px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
	}
	.meter.warn {
		background: color-mix(in srgb, var(--orange) 18%, transparent);
	}
	.meter.warn span {
		background: var(--orange);
	}
	/* the hairline between the usage block and the first cell */
	.usage + .cell::before {
		content: '';
		position: absolute;
		top: 0;
		right: 16px;
		left: 16px;
		border-top: 0.5px solid var(--sep);
	}
	.path {
		font-size: var(--f-sub);
		overflow: hidden;
		text-overflow: ellipsis;
		white-space: nowrap;
		direction: rtl;
	}
	.strong {
		font-weight: 500;
	}
	.fig {
		font-variant-numeric: tabular-nums;
	}
</style>
