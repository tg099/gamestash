<script lang="ts">
	import { onDestroy, onMount } from 'svelte';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, num } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import EmptyState from '../EmptyState.svelte';
	import Glyph from '../Glyph.svelte';
	import Page from '../Page.svelte';
	import PlatformBars from '../PlatformBars.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { nav, ui } from '../ui.svelte.ts';
	import Cover from '../steam/Cover.svelte';
	import GameSheet from '../steam/GameSheet.svelte';
	import LibrarySheet from '../steam/LibrarySheet.svelte';
	import { share, steam, type Game } from '../steam/steam.svelte.ts';
	import { cacheStatus, statusLine } from '../steam/status.ts';
	import Segmented from '../Segmented.svelte';
	import PlatformLibrary from '../platforms/PlatformLibrary.svelte';
	import { platforms } from '../platforms/platforms.svelte.ts';
	import { manage } from '../manage/index.ts';
	import { jobLine, openJob, prefill, progress } from '../prefill/prefill.svelte.ts';

	// The library: every game of the linked Steam accounts, what of it is in the cache, what Gamestash
	// keeps up to date. Filters for the usual questions; a sheet per game.
	onMount(() => {
		steam.start();
		// the cache was emptied or a game deleted somewhere: the numbers here follow
		const reload = () => {
			steam.load();
			if (platform !== 'steam') platforms.load(platform);
		};
		manage.ondeleted.push(reload);
		return () => {
			const idx = manage.ondeleted.indexOf(reload);
			if (idx >= 0) manage.ondeleted.splice(idx, 1);
		};
	});
	onDestroy(() => steam.stop());

	// the games' downloads: quickly while one runs and the library is on screen, else now and then
	const running = $derived(!!prefill.data?.jobs.some((j) => j.state === 'running'));
	$effect(() => prefill.use(nav.tab === 'games' && running));

	type Filter = 'all' | 'cache' | 'follow' | 'new' | 'requests';
	let filter = $state<Filter>('all');
	let query = $state('');
	let layout = $state<'grid' | 'list'>(readLayout());
	const viewLayout = $derived(ui.phone ? 'grid' : layout);
	type Platform = 'steam' | 'epicgames' | 'uplay' | 'blizzard' | 'riot';
	let platform = $state<Platform>(readPlatform());
	const PLATFORMS: { value: Platform; label: string }[] = $derived([
		{ value: 'steam', label: t('plat.name.steam') },
		{ value: 'epicgames', label: t('plat.name.epicgames') },
		{ value: 'uplay', label: t('plat.name.uplay') },
		{ value: 'blizzard', label: t('plat.name.blizzard') },
		{ value: 'riot', label: t('plat.name.riot') }
	]);

	function readPlatform(): Platform {
		try {
			const v = localStorage.getItem('gamestash.games.platform');
			return v === 'epicgames' || v === 'uplay' || v === 'blizzard' || v === 'riot' ? v : 'steam';
		} catch {
			return 'steam';
		}
	}
	$effect(() => {
		try {
			localStorage.setItem('gamestash.games.platform', platform);
		} catch {
			/* only a convenience */
		}
	});

	function readLayout(): 'grid' | 'list' {
		try {
			return localStorage.getItem('gamestash.games.layout') === 'list' ? 'list' : 'grid';
		} catch {
			return 'grid';
		}
	}
	function setLayout(l: 'grid' | 'list') {
		layout = l;
		try {
			localStorage.setItem('gamestash.games.layout', l);
		} catch {
			/* only a convenience */
		}
	}

	let libraryOpen = $state(false);
	const lib = $derived(steam.library);
	const games = $derived(lib?.games ?? []);
	const admin = $derived(!!app.user?.is_admin);
	const isNew = (g: Game) => g.mark === 'new' || g.mark === 'suggested';
	const counts = $derived({
		all: games.length,
		cache: games.filter((g) => g.cached > 0).length,
		follow: games.filter((g) => g.follow).length,
		new: games.filter(isNew).length,
		requests: games.filter((g) => g.requested && !g.follow).length
	});
	const pending = $derived(games.filter((g) => g.pending));

	// No Steam connection: only worth a word when it lasts (a reconnect takes seconds) or needs someone
	let now = $state(Date.now() / 1000);
	$effect(() => {
		const id = setInterval(() => (now = Date.now() / 1000), 15000);
		return () => clearInterval(id);
	});
	const offline = $derived.by((): 'signin' | 'replaced' | 'down' | null => {
		const o = lib?.offline;
		if (!o) return null;
		if (o.reason === 'signin') return 'signin';
		if (o.since && now - o.since < 120) return null;
		return o.reason === 'replaced' ? 'replaced' : 'down';
	});
	const blocking = $derived(games.filter((g) => g.blocking));
	let ignoringId = $state<number | null>(null);

	async function ignoreGame(g: Game) {
		if (ignoringId === g.app_id) return;
		ignoringId = g.app_id;
		try {
			await steam.ignoreGameMode(g.app_id, true);
			await Promise.all([steam.load(), prefill.load()]);
			ui.say(t('steam.gm.ignoredToast', { game: g.name }), 'check', 'good', async () => {
				try {
					await steam.ignoreGameMode(g.app_id, false);
					await Promise.all([steam.load(), prefill.load()]);
				} catch (e) {
					ui.fail(e);
				}
			});
		} catch (e) {
			ui.fail(e);
		} finally {
			if (ignoringId === g.app_id) ignoringId = null;
		}
	}

	const shown = $derived.by(() => {
		const q = query.trim().toLowerCase();
		return games.filter((g) => {
			if (q && !g.name.toLowerCase().includes(q)) return false;
			switch (filter) {
				case 'cache':
					return g.cached > 0;
				case 'follow':
					return g.follow;
				case 'new':
					return isNew(g);
				case 'requests':
					return !!g.requested && !g.follow;
				default:
					return true;
			}
		});
	});

	const FILTERS: { id: Filter; label: Key }[] = [
		{ id: 'all', label: 'steam.f.all' },
		{ id: 'cache', label: 'steam.f.cache' },
		{ id: 'follow', label: 'steam.f.follow' },
		{ id: 'new', label: 'steam.f.new' },
		{ id: 'requests', label: 'steam.f.requests' }
	];

	function badge(g: Game): { text: string; cls: string } | null {
		if (g.blocking) return { text: t('steam.b.playing'), cls: 'accent' };
		if (g.pending) return { text: t('steam.b.update'), cls: 'warn' };
		if (g.mark === 'new') return { text: t('steam.b.new'), cls: 'accent' };
		if (g.mark === 'suggested') return { text: t('steam.b.suggested'), cls: 'accent' };
		if (g.preload) return { text: t('steam.b.preload'), cls: 'accent' };
		if (g.requested && !g.follow) return { text: g.requested.approved ? t('steam.b.approved') : t('steam.b.requested'), cls: '' };
		return null;
	}
</script>

<Page title={t('tab.games')} avatar inline>
	{#snippet actions()}
		{#if platform === 'steam' && admin && lib && lib.accounts > 0}
			<button class="gbtn round glass lq" onclick={() => (libraryOpen = true)} aria-label={t('rev.lib.cell')} title={t('rev.lib.cell')}>
				<Glyph name="monitor" size={20} weight={2.1} />
			</button>
		{/if}
		{#if platform !== 'steam'}
			{#if platform === 'epicgames' || platform === 'uplay'}
				<button class="gbtn round glass lq" onclick={() => (platforms.linkOpen = true)} aria-label={t(platform === 'uplay' ? 'plat.ubi.accountsBtn' : 'plat.epic.accountsBtn')} title={t(platform === 'uplay' ? 'plat.ubi.accountsBtn' : 'plat.epic.accountsBtn')}>
					<Glyph name="link" size={20} weight={2.2} />
				</button>
			{:else if admin && platform === 'blizzard'}
				<button class="gbtn round glass lq" onclick={() => (platforms.pickOpen = true)} aria-label={t('plat.bnet.pick')} title={t('plat.bnet.pick')}>
					<Glyph name="plus" size={20} weight={2.4} />
				</button>
			{/if}
			{#if admin}
				<button class="gbtn round glass lq" onclick={() => platforms.sync(platform as Exclude<Platform, 'steam'>).catch(ui.fail)} disabled={platforms.syncing} aria-label={t('plat.set.sync')} title={t('plat.set.sync')}>
					<Glyph name="refresh" size={20} weight={2.2} />
				</button>
			{/if}
		{/if}
	{/snippet}

	<div class="section switch">
		<Segmented bind:value={platform} options={PLATFORMS} label={t('plat.switch')} />
	</div>

	{#if platform !== 'steam'}
		{#key platform}
			<PlatformLibrary service={platform} bind:layout onlayout={setLayout} />
		{/key}
	{:else if !lib}
		<div class="section"><p class="t-sub t-2 loading">{t('steam.loading')}</p></div>
	{:else if lib.accounts === 0}
		<EmptyState icon="games" title={t('steam.empty.title')} text={t('steam.empty.text')}>
			<button class="pb pb-fill start" onclick={() => (steam.linkOpen = true)}><Glyph name="link" size={18} weight={2.2} />{t('steam.acc.link')}</button>
		</EmptyState>
		{#if cache.summary && cache.summary.services.length}
			<div class="section later">
				<div class="section-head"><h2>{t('steam.byPlatform')}</h2></div>
				<PlatformBars services={cache.summary.services} total={cache.summary.used_bytes} />
			</div>
		{/if}
	{:else}
		{#if offline}
			<div class="section">
				<button class="note glass press" onclick={() => nav.openSettings('accounts')}>
					<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="alert" size={18} weight={2.2} /></span>
					<span class="grow"><span class="b strong">{t(`steam.offline.${offline}.title`)}</span><span class="b t-foot t-2">{t(`steam.offline.${offline}.text`)}</span></span>
					<Glyph name="chevronRight" size={18} weight={2.4} />
				</button>
			</div>
		{/if}

		{#if blocking.length || (admin && pending.length)}
			<div class="section">
				<ul class="group notes">
					{#each blocking as g (g.app_id)}
						<li>
							<div class="cell playing-row" style:--inset="56px">
								<button type="button" class="row-open" onclick={() => steam.open(g.app_id)}>
									<span class="tile-icon" style:background="var(--accent)"><Glyph name="play" size={16} /></span>
									<span class="grow"><span class="b clip">{t('steam.now.playing', { game: g.name })}</span><span class="b t-foot t-2">{t('steam.now.playingText')}</span></span>
								</button>
								{#if admin}
									<button type="button" class="cell-pill" disabled={ignoringId === g.app_id} onclick={() => ignoreGame(g)}>{t('steam.gm.ignore')}</button>
								{/if}
							</div>
						</li>
					{/each}
					{#each admin ? pending : [] as g (g.app_id)}
						<li>
							<button class="cell" style:--inset="56px" onclick={() => steam.open(g.app_id)}>
								<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="downloads" size={18} weight={2.2} /></span>
								<span class="grow"><span class="b clip">{t('steam.now.update', { game: g.name })}</span><span class="b t-foot t-2">{t('steam.now.updateText', { size: bytes(g.pending!.bytes) })}</span></span>
								<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
							</button>
						</li>
					{/each}
				</ul>
			</div>
		{/if}

		<div class="section tools" class:wide={viewLayout === 'grid'}>
			<label class="field search">
				<Glyph name="search" size={18} weight={2.2} />
				<input type="search" bind:value={query} placeholder={t('steam.search')} aria-label={t('steam.search')} />
			</label>
			<div class="chips" role="radiogroup" aria-label={t('steam.f.label')}>
				{#each FILTERS as f (f.id)}
					{#if f.id === 'all' || counts[f.id] > 0 || filter === f.id}
						<button class="chip" role="radio" aria-checked={filter === f.id} onclick={() => (filter = f.id)}>
							{t(f.label)} <span class="n">{num(counts[f.id])}</span>
						</button>
					{/if}
				{/each}
			</div>
			<div class="layout" role="radiogroup" aria-label={t('steam.layout')}>
				<button class="icon-btn" role="radio" aria-checked={layout === 'grid'} onclick={() => setLayout('grid')} aria-label={t('steam.layout.grid')} title={t('steam.layout.grid')}><Glyph name="grid" size={19} weight={2} /></button>
				<button class="icon-btn" role="radio" aria-checked={layout === 'list'} onclick={() => setLayout('list')} aria-label={t('steam.layout.list')} title={t('steam.layout.list')}><Glyph name="list" size={19} weight={2} /></button>
			</div>
		</div>

		{#if shown.length === 0}
			<div class="section"><p class="t-sub t-2 nothing">{query.trim() ? t('steam.noMatch', { q: query.trim() }) : t('steam.noneHere')}</p></div>
		{:else if viewLayout === 'grid'}
			<div class="section wide">
				<ul class="grid">
					{#each shown as g (g.app_id)}
						{@const st = cacheStatus(g)}
						{@const b = badge(g)}
						{@const job = openJob('steam', g.app_id)}
						<li>
							<button class="card press" onclick={() => steam.open(g.app_id)} aria-label="{g.name}, {job ? jobLine(job) : statusLine(g)}">
								<span class="art">
									<Cover game={g} />
									{#if b}<span class="tag {b.cls} on-art">{b.text}</span>{/if}
									{#if g.follow}<span class="kept" title={t('steam.b.follow')}><Glyph name="refresh" size={13} weight={2.6} /></span>{/if}
								</span>
								{#if job}
									<span class="meter" class:idle={job.state !== 'running'} aria-hidden="true"><span style:width="{progress(job) * 100}%"></span></span>
									<span class="name clip">{g.name}</span>
									<span class="sub clip busy">{jobLine(job)}</span>
								{:else}
									<span class="meter {st.tone}" aria-hidden="true"><span style:width="{share(g) * 100}%"></span></span>
									<span class="name clip">{g.name}</span>
									<span class="sub clip" class:quiet={st.tone === 'empty'}>{st.tone === 'empty' && g.size > 0 ? bytes(g.size) : statusLine(g)}</span>
								{/if}
							</button>
						</li>
					{/each}
				</ul>
			</div>
		{:else}
			<div class="section">
				<ul class="group rows">
					{#each shown as g (g.app_id)}
						{@const st = cacheStatus(g)}
						{@const b = badge(g)}
						{@const job = openJob('steam', g.app_id)}
						<li>
							<button class="cell" style:--inset="126px" onclick={() => steam.open(g.app_id)}>
								<span class="thumb"><Cover game={g} wide /></span>
								<span class="grow">
									<span class="b clip strong">{g.name}</span>
									<span class="b t-foot t-2 clip">
										{#if g.follow}<Glyph name="refresh" size={11} weight={2.6} />{/if}
										{job ? jobLine(job) : statusLine(g)}
									</span>
								</span>
								{#if b}<span class="tag {b.cls}">{b.text}</span>{/if}
								{#if job}
									<span class="ring" class:idle={job.state !== 'running'} style:--p={progress(job)} aria-hidden="true"></span>
								{:else}
									<span class="ring {st.tone}" style:--p={share(g)} aria-hidden="true"></span>
								{/if}
							</button>
						</li>
					{/each}
				</ul>
			</div>
		{/if}

		{#if !admin && lib.quota > 0}
			<p class="section-foot quota">{t('steam.quota.mine', { used: bytes(lib.quota_used), max: bytes(lib.quota) })}</p>
		{/if}

		<GameSheet />
		<LibrarySheet bind:open={libraryOpen} />
	{/if}
</Page>

<style>
	.loading,
	.nothing {
		padding: 8px 2px;
	}
	/* five platforms: wide enough that "Battle.net" fits; on a phone the segments give up some padding */
	.switch {
		max-width: 540px;
	}
	@media (max-width: 720px) {
		.switch :global(.segc button) {
			padding: 0 2px;
			font-size: var(--f-foot);
		}
	}
	.start {
		margin-top: 16px;
	}
	.later {
		margin-top: 48px;
	}
	.strong {
		font-weight: 500;
	}
	.note {
		display: flex;
		align-items: center;
		gap: 12px;
		width: 100%;
		padding: 16px;
		border-radius: var(--r-group);
		text-align: left;
	}
	.note .grow {
		flex: 1;
		min-width: 0;
	}
	.playing-row {
		padding: 0 16px 0 0;
	}
	.row-open {
		display: flex;
		align-items: center;
		gap: 12px;
		flex: 1;
		min-width: 0;
		min-height: 52px;
		padding: 12px 0 12px 16px;
		text-align: left;
	}
	.row-open:active {
		opacity: 0.6;
	}
	.row-open:focus-visible {
		outline-offset: -3px;
		border-radius: calc(var(--r-group) - 4px);
	}
	.tools {
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 12px;
	}
	.search {
		flex: 0 1 300px;
		min-width: 200px;
	}
	.chips {
		display: flex;
		gap: 6px;
		overflow-x: auto;
		scrollbar-width: none;
		flex: 1 1 auto;
		min-width: 0;
	}
	.chips::-webkit-scrollbar {
		display: none;
	}
	.chip {
		flex: none;
		height: 34px;
		padding: 0 16px;
		border-radius: 999px;
		background: var(--ctl);
		box-shadow: var(--ctl-shadow);
		font-size: var(--f-sub);
		font-weight: 500;
		color: var(--label);
	}
	.chip .n {
		margin-left: 2px;
		color: var(--label-2);
		font-weight: 500;
		font-variant-numeric: tabular-nums;
	}
	.chip[aria-checked='true'] {
		background: var(--tint-fill);
		color: var(--on-tint);
		box-shadow: var(--fill-shadow);
	}
	.chip[aria-checked='true'] .n {
		color: inherit;
		opacity: 0.7;
	}
	.layout {
		display: flex;
		margin-left: auto;
	}
	.layout .icon-btn {
		width: 38px;
		height: 38px;
		color: var(--label-3);
	}
	.layout .icon-btn[aria-checked='true'] {
		color: var(--label);
		background: var(--fill-3);
	}
	@media (max-width: 720px) {
		.search {
			flex: 1 1 100%;
		}
		.chips {
			margin: 0 -16px;
			padding: 0 16px;
			flex: 1 1 0;
		}
		.layout {
			display: none;
		}
	}

	/* ---------------------------------------------------------------- grid */
	.grid {
		display: grid;
		grid-template-columns: repeat(auto-fill, minmax(150px, 1fr));
		gap: 24px 16px;
		margin: 0;
		padding: 0;
		list-style: none;
	}
	@media (max-width: 720px) {
		.grid {
			grid-template-columns: repeat(auto-fill, minmax(140px, 1fr));
			gap: 16px 12px;
		}
	}
	.card {
		display: grid;
		gap: 4px;
		width: 100%;
		text-align: left;
	}
	.art {
		position: relative;
		display: block;
		margin-bottom: 4px;
		box-shadow: 0 10px 22px -14px rgb(0 0 0 / 0.5);
		border-radius: 14px;
	}
	.on-art {
		position: absolute;
		left: 8px;
		bottom: 8px;
		max-width: calc(100% - 16px);
		background: color-mix(in srgb, var(--sheet-solid) 88%, transparent);
		-webkit-backdrop-filter: blur(10px);
		backdrop-filter: blur(10px);
		box-shadow: 0 1px 4px rgb(0 0 0 / 0.2);
	}
	.kept {
		position: absolute;
		top: 8px;
		right: 8px;
		display: grid;
		place-items: center;
		width: 24px;
		height: 24px;
		border-radius: 50%;
		background: var(--accent);
		color: #fff;
		box-shadow: 0 1px 4px rgb(0 0 0 / 0.3);
	}
	.name {
		font-size: var(--f-sub);
		font-weight: 500;
	}
	.sub {
		font-size: var(--f-foot);
		color: var(--label-2);
		font-variant-numeric: tabular-nums;
	}
	.sub.quiet {
		color: var(--label-3);
	}
	.meter {
		display: block;
		height: 4px;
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
	.meter.idle span {
		background: var(--label-3);
	}
	.sub.busy {
		color: var(--accent-text);
	}

	/* ---------------------------------------------------------------- list */
	.thumb {
		flex: none;
		width: 96px;
	}
	.rows .t-foot :global(.glyph) {
		display: inline-block;
		margin-right: 3px;
		vertical-align: -1px;
		color: var(--accent-text);
	}
	.ring {
		flex: none;
		width: 22px;
		height: 22px;
		border-radius: 50%;
		background: conic-gradient(var(--accent) calc(var(--p) * 360deg), var(--fill-2) 0);
		-webkit-mask: radial-gradient(circle, transparent 6.5px, #000 7px);
		mask: radial-gradient(circle, transparent 6.5px, #000 7px);
	}
	.ring.good {
		background: var(--green);
	}
	.ring.idle {
		background: conic-gradient(var(--label-3) calc(var(--p) * 360deg), var(--fill-2) 0);
	}
	.quota {
		margin: -16px 16px 32px;
	}
	@media (min-width: 721px) {
		.quota {
			margin-left: 36px;
		}
	}
</style>
