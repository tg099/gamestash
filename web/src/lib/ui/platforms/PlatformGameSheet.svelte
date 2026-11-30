<script lang="ts">
	import { api, del, post, put } from '#lib/api.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import DownloadState from '../prefill/DownloadState.svelte';
	import { bytes, percent, serviceName } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { manage } from '../manage/index.ts';
	import Cover from '../steam/Cover.svelte';
	import ModePicker from '../steam/ModePicker.svelte';
	import type { Mode } from '../steam/steam.svelte.ts';
	import { cacheStatus, when } from '../steam/status.ts';
	import { coverOf, platforms, pshare, type PDetail, type POverride, type PPreview } from './platforms.svelte.ts';

	// One Epic or Battle.net game: how much of its current version is cached, what Gamestash does with
	// it, its own settings. Loading always shows first what it costs.
	let d = $state<PDetail | null>(null);
	let preview = $state<PPreview | null>(null);
	let previewFor = $state<'follow' | 'once' | 'pending' | null>(null);
	let busy = $state(false);
	let checking = $state(false);
	const admin = $derived(!!app.user?.is_admin);
	const service = $derived(platforms.service);
	const base = $derived(`/api/platforms/${service}/games/${encodeURIComponent(platforms.gameId ?? '')}`);

	/** `quiet`: a reload in the background, which says nothing when it fails (the next one tries again) */
	async function load(quiet = false) {
		const url = base;
		try {
			const next = await api<PDetail>(url);
			// the sheet moved on to another game meanwhile
			if (url !== base) return;
			d = next;
		} catch (e) {
			if (!quiet) ui.fail(e);
		}
	}

	// while open, the numbers follow downloads, deletes and new versions as they happen
	$effect(() => {
		if (!platforms.gameOpen) return;
		return cache.onChange(['games', 'jobs'], () => {
			if (platforms.gameOpen && platforms.gameId !== null) load(true);
		});
	});

	$effect(() => {
		if (!platforms.gameOpen || platforms.gameId === null) return;
		d = null;
		preview = null;
		previewFor = null;
		load();
	});

	const g = $derived(d?.game);
	const st = $derived(g ? cacheStatus(g) : null);
	const custom = $derived(!!d?.override);
	const known = $derived(!!g && (g.size > 0 || !!d?.checked));
	const MODES: Mode[] = $derived(service === 'blizzard' ? ['auto', 'ask', 'never'] : ['auto', 'played', 'ask', 'never']);
	const modeText = (m: Mode) => t(`steam.mode.${m}` as Key);
	const textOf = (m: Mode) => (m === 'auto' || m === 'played' ? `plat.mode.${m}Text` : `steam.mode.${m}Text`) as Key;

	async function refresh() {
		await load();
		platforms.load(service);
	}

	async function check() {
		checking = true;
		try {
			await post(`${base}/check`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			checking = false;
		}
	}

	async function askPreview(kind: 'follow' | 'once' | 'pending') {
		previewFor = kind;
		preview = null;
		busy = true;
		try {
			preview = await api<PPreview>(`${base}/preview`);
			await load();
		} catch (e) {
			ui.fail(e);
			previewFor = null;
		} finally {
			busy = false;
		}
	}

	async function go() {
		if (!g || !previewFor) return;
		busy = true;
		try {
			const r =
				previewFor === 'pending'
					? await post<{ job: number | null; staged: boolean }>(`${base}/pending`)
					: await post<{ job: number | null; staged: boolean }>(`${base}/load`, { follow: previewFor === 'follow' });
			ui.say(r.staged ? t('plat.g.stagedNow') : r.job === null ? t('steam.g.alreadyThere') : t('steam.g.queued', { game: g.name }));
			previewFor = null;
			preview = null;
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	async function setFollow(on: boolean) {
		if (on) return askPreview('follow');
		try {
			const r = await put<{ cancelled: number }>(`${base}/follow`, { follow: false });
			ui.say(r?.cancelled ? t('steam.g.unfollowedStopped') : t('steam.g.unfollowed'));
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function skipPending() {
		try {
			await del(`${base}/pending`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function dismiss() {
		try {
			await post(`${base}/dismiss`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function save(o: POverride | null) {
		try {
			await put(`${base}/settings`, o ?? {});
			await refresh();
		} catch (e) {
			ui.fail(e);
			await refresh();
		}
	}
	function toggleCustom(on: boolean) {
		if (!d) return;
		const s = d.settings;
		save(on ? { update_mode: s.update_mode, played_days: s.played_days, choices: s.choices ?? null } : null);
	}
	const patch = (p: POverride) => (d?.override ? save({ ...d.override, ...p }) : save({ ...p }));

	function toggleOption(id: string) {
		if (!d?.options) return;
		const cur = d.options.filter((o) => o.selected).map((o) => o.id);
		const next = cur.includes(id) ? cur.filter((x) => x !== id) : [...cur, id];
		patch({ choices: next });
	}

	async function drop() {
		if (!g) return;
		try {
			await del(`/api/blizzard/products/${encodeURIComponent(g.id)}`);
			platforms.gameOpen = false;
			platforms.load(service);
		} catch (e) {
			ui.fail(e);
		}
	}

	let scrollY = $state(0);
	let whoEl: HTMLElement | undefined = $state();
</script>

<Sheet bind:open={platforms.gameOpen} bind:scrollY label={g?.name ?? t('tab.games')}>
	{#snippet header()}
		<SheetBar title={g?.name ?? ''} titleShown={!whoEl || scrollY > whoEl.offsetTop + whoEl.offsetHeight - 60} confirm={{ label: t('common.done'), run: () => (platforms.gameOpen = false) }} />
	{/snippet}
	{#if d && g && st}
		<div class="game">
			<div class="hero">
				<Cover game={coverOf(g)} wide />
				<div class="who" bind:this={whoEl}>
					<p class="t-title2">{g.name}</p>
					<p class="t-sub t-2">{serviceName(service)}{g.owners.length ? ` · ${t('plat.g.owners', { names: g.owners.join(', ') })}` : ''}</p>
				</div>
			</div>

			{#if g.gone}<div class="section"><p class="section-foot first">{t('plat.g.gone')}</p></div>{/if}

			<div class="section">
				<div class="group pad status">
					{#if known}
						<div class="big">
							<span class="t-title1 {st.tone}">{st.text}</span>
							{#if g.size > 0}<span class="t-sub t-2">{g.cached > 0 ? t('steam.g.ofSize', { cached: bytes(g.cached), size: bytes(g.size) }) : bytes(g.size)}</span>{/if}
						</div>
						<div class="meter {st.tone}" role="meter" aria-valuemin="0" aria-valuemax={g.size} aria-valuenow={g.cached} aria-label={t('steam.g.inCache')} title={percent(g.cached, g.size)}>
							<span style:width="{pshare(g) * 100}%"></span>
						</div>
						<p class="t-foot t-2 line">
							{g.exact ? t('steam.g.exact') : t('steam.g.estimate')}
							{#if g.checked_at}· {t('steam.g.updated', { when: when(g.checked_at) })}{/if}
						</p>
					{:else}
						<p class="t-title3">{t('plat.st.unknown')}</p>
						<p class="t-foot t-2 line">{t('plat.g.checkFirst')}</p>
					{/if}
					<button class="text-btn check" onclick={check} disabled={checking}>
						<Glyph name="refresh" size={16} weight={2.4} />{checking ? t('steam.g.checking') : known ? t('plat.g.recheck') : t('plat.g.check')}
					</button>
				</div>
			</div>

			<DownloadState {service} gameId={g.id} onopen={() => (platforms.gameOpen = false)} />

			{#if g.staged}
				<div class="section">
					<div class="group pad">
						<p class="strong">{t('plat.g.staged')}</p>
						<p class="t-sub t-2">{t('plat.g.stagedText')}</p>
					</div>
				</div>
			{/if}

			{#if admin && g.pending && previewFor !== 'pending'}
				<div class="section">
					<div class="group pad">
						<p class="strong">{t('steam.g.pending', { size: bytes(g.pending.bytes) })}</p>
						<p class="t-sub t-2">{t('steam.g.pendingText', { ago: ago(g.pending.detected_at) })}</p>
						<div class="btns">
							<button class="pb pb-fill pb-small" onclick={() => askPreview('pending')}>{t('steam.g.loadUpdate')}</button>
							<button class="pb pb-gray pb-small" onclick={skipPending}>{t('steam.g.skipUpdate')}</button>
						</div>
					</div>
				</div>
			{/if}

			{#if previewFor}
				<div class="section">
					<div class="section-head"><span class="caps">{previewFor === 'follow' ? t('steam.g.previewFollow') : previewFor === 'pending' ? t('steam.g.previewUpdate') : t('steam.g.previewOnce')}</span></div>
					<div class="group">
						{#if !preview}
							<div class="cell"><span class="grow t-2">{t('steam.g.previewing')}</span></div>
						{:else}
							<div class="cell"><span class="grow">{t('steam.g.fromInternet')}</span><span class="value strong-v">{bytes(preview.download)}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.fromCache')}</span><span class="value">{bytes(preview.cached)}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.finish')}</span><span class="value">{preview.download <= 0 ? t('steam.g.now') : preview.finish ? when(preview.finish) : t('steam.g.unknown')}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.freeAfter')}</span><span class="value" class:warn-text={preview.free_after < 0}>{preview.free_after < 0 ? t('steam.g.tooBig') : bytes(preview.free_after)}</span></div>
						{/if}
					</div>
					{#if preview?.staged}<p class="section-foot">{t('plat.g.stagedText')}</p>{/if}
					{#if previewFor === 'follow'}<p class="section-foot">{t('steam.g.followText', { mode: modeText(d.settings.update_mode) })}</p>{/if}
					<div class="btns">
						<button class="pb pb-fill" onclick={go} disabled={busy || !preview}>{previewFor === 'follow' ? t('steam.g.followGo') : t('steam.g.loadGo')}</button>
						<button class="pb pb-gray" onclick={() => (previewFor = null)}>{t('common.cancel')}</button>
					</div>
				</div>
			{:else if admin}
				<div class="section">
					<div class="group">
						<div class="cell">
							<span class="grow">
								<span class="b">{t('steam.g.follow')}</span>
								<span class="b t-foot t-2">{g.follow ? t('steam.g.followOn', { mode: modeText(d.settings.update_mode) }) : t('steam.g.followOff')}</span>
							</span>
							<Switch checked={g.follow} label={t('steam.g.follow')} onchange={setFollow} />
						</div>
						{#if st.tone !== 'good' || !known}
							<button class="cell" onclick={() => askPreview('once')}>
								<span class="grow tintc">{t('steam.g.loadOnce')}</span>
								<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
							</button>
						{/if}
						{#if g.mark === 'new'}
							<button class="cell" onclick={dismiss}>
								<span class="grow">
									<span class="b tintc">{t('steam.g.dismiss')}</span>
									<span class="b t-foot t-2">{t('steam.g.newText')}</span>
								</span>
							</button>
						{/if}
					</div>
				</div>
			{:else if g.follow}
				<div class="section">
					<div class="group"><div class="cell"><Glyph name="check" size={18} weight={2.6} /><span class="grow">{t('steam.g.keptForAll')}</span></div></div>
				</div>
			{/if}

			{#if admin}
				<div class="section">
					<div class="section-head"><span class="caps">{t('steam.g.settings')}</span></div>
					<div class="group">
						<div class="cell">
							<span class="grow">
								<span class="b">{t('steam.g.custom')}</span>
								<span class="b t-foot t-2">{custom ? t('steam.g.customOn') : t('plat.g.customOff')}</span>
							</span>
							<Switch checked={custom} label={t('steam.g.custom')} onchange={toggleCustom} />
						</div>
					</div>
				</div>
				{#if custom}
					<div class="section">
						<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
						<ModePicker mode={d.settings.update_mode} days={d.settings.played_days} modes={MODES} {textOf} onchange={(m, n) => patch({ update_mode: m, played_days: n })} />
					</div>
				{/if}

				{#if d.options && d.options.length}
					<div class="section">
						<div class="section-head"><span class="caps">{t(`plat.g.options.${service}` as Key)}</span></div>
						<ul class="group">
							{#each d.options as o (o.id)}
								<li>
									<button class="cell" role="checkbox" aria-checked={o.selected} onclick={() => toggleOption(o.id)}>
										<span class="grow">
											<span class="b clip">{o.label}</span>
											{#if o.size > 0}<span class="b t-foot t-2">{bytes(o.size)}</span>{/if}
										</span>
										{#if o.selected}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
									</button>
								</li>
							{/each}
						</ul>
						<p class="section-foot">{t(`plat.g.optionsFoot.${service}` as Key)}</p>
					</div>
				{/if}
			{/if}

			<div class="section">
				{#if d.parts && d.parts.length}
					<details class="group parts">
						<summary class="cell">
							<span class="grow">{t('plat.g.parts')}</span>
							<span class="value">{bytes(d.parts.reduce((a, x) => a + x.size, 0))}</span>
							<span class="chev"><Glyph name="chevronDown" size={18} weight={2.4} /></span>
						</summary>
						<ul class="plain-list">
							{#each d.parts as p, i (i)}
								<li class="cell"><span class="grow clip">{p.name}</span><span class="value t-sub">{bytes(p.size)}</span></li>
							{/each}
						</ul>
					</details>
				{:else if admin}
					<p class="section-foot first">{t('plat.g.unplanned')}</p>
				{/if}
				{#if g.last_played}<p class="section-foot">{t('steam.g.lastPlayed', { ago: ago(g.last_played) })}</p>{/if}
			</div>

			{#if admin && (g.cached > 0 || service === 'blizzard')}
				<div class="section">
					<div class="group">
						{#if g.cached > 0}
							<button class="cell center" onclick={() => manage.confirmDelete({ service, game: g.id }, g.name, { done: () => refresh() })}>
								<span class="grow danger">{t('steam.g.remove')}</span>
							</button>
						{/if}
						{#if service === 'blizzard'}
							<button class="cell center" onclick={drop}><span class="grow danger">{t('plat.g.drop')}</span></button>
						{/if}
					</div>
					{#if g.follow && g.cached > 0}<p class="section-foot">{t('steam.g.removeFollow')}</p>{/if}
				</div>
			{/if}
		</div>
	{:else}
		<div class="game"><p class="t-sub t-2 wait">{t('plat.loading')}</p></div>
	{/if}
</Sheet>

<style>
	.game {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
	}
	.wait {
		padding: 24px;
		text-align: center;
	}
	.hero {
		display: grid;
		gap: 12px;
		margin: 0 16px 24px;
	}
	.hero :global(.cover) {
		border-radius: 18px;
		box-shadow: 0 16px 34px -18px rgb(0 0 0 / 0.55);
	}
	.who {
		display: grid;
		gap: 2px;
		padding: 0 4px;
	}
	.section {
		margin-bottom: 24px;
	}
	.first {
		margin-top: 0;
	}
	.pad {
		display: grid;
		gap: 6px;
		padding: 16px 20px;
	}
	.status {
		gap: 10px;
	}
	.big {
		display: flex;
		flex-wrap: wrap;
		align-items: baseline;
		gap: 4px 12px;
	}
	.big .good {
		color: var(--green-text);
	}
	.big .empty {
		color: var(--label-2);
	}
	.meter {
		height: 8px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
	}
	.meter.good span {
		background: var(--green);
	}
	.line {
		line-height: 1.4;
	}
	.check {
		justify-self: start;
		gap: 6px;
		min-height: 36px;
		font-size: var(--f-sub);
		font-weight: 600;
	}
	.strong {
		font-weight: 500;
	}
	.strong-v {
		color: var(--label);
		font-weight: 500;
	}
	.btns {
		display: flex;
		flex-wrap: wrap;
		gap: 10px;
		margin-top: 16px;
	}
	.pad .btns {
		margin-top: 8px;
	}
	.btns .pb:not(.pb-small) {
		flex: 1 1 140px;
	}
	.tick {
		color: var(--accent-text);
	}
	.parts summary {
		list-style: none;
		cursor: pointer;
	}
	.parts summary::-webkit-details-marker {
		display: none;
	}
	.parts[open] .chev {
		transform: rotate(180deg);
	}
	.plain-list {
		margin: 0;
		padding: 0;
		list-style: none;
	}
	.plain-list .cell::before {
		content: '';
		position: absolute;
		top: 0;
		right: 16px;
		left: 16px;
		border-top: 0.5px solid var(--sep);
	}
</style>
