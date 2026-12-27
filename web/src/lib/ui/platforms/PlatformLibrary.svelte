<script lang="ts">
	import { onDestroy } from 'svelte';
	import { bytes, serviceName } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import EmptyState from '../EmptyState.svelte';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import LibraryTools, { filteredGames, type Filter } from '../game/LibraryTools.svelte';
	import Cover from '../steam/Cover.svelte';
	import { cacheStatus, statusLine } from '../steam/status.ts';
	import BlizzardSheet from './BlizzardSheet.svelte';
	import EpicLinkSheet from './EpicLinkSheet.svelte';
	import UbisoftLinkSheet from './UbisoftLinkSheet.svelte';
	import PlatformGameSheet from './PlatformGameSheet.svelte';
	import { coverOf, platforms, pshare, type PGame, type Service } from './platforms.svelte.ts';
	import { jobLine, openJob, prefill, progress } from '../prefill/prefill.svelte.ts';
	import { nav, ui } from '../ui.svelte.ts';

	// One platform's games (Epic or Battle.net): what of each is cached, what Gamestash keeps up to
	// date, and the way games get here (linked Epic accounts, or Battle.net games picked by hand).
	let { service, layout = $bindable(), onlayout }: { service: Service; layout: 'grid' | 'list'; onlayout: (l: 'grid' | 'list') => void } = $props();
	const viewLayout = $derived(ui.phone ? 'grid' : layout);

	$effect(() => {
		platforms.start(service);
	});
	onDestroy(() => platforms.stop());

	// the games' downloads: quickly while one runs and the library is on screen, else now and then
	const running = $derived(!!prefill.data?.jobs.some((j) => j.state === 'running'));
	$effect(() => prefill.use(nav.tab === 'games' && running));

	let filter = $state<Filter>('all');
	let query = $state('');

	const lib = $derived(platforms.libraries[service]);
	const games = $derived(lib?.games ?? []);
	const admin = $derived(!!app.user?.is_admin);
	const epic = $derived(service === 'epicgames');
	const bnet = $derived(service === 'blizzard');
	const ubi = $derived(service === 'uplay');
	// platforms with accounts to link: the empty state and the error note lead to the link sheet
	const linked = $derived(epic || ubi);
	const pending = $derived(games.filter((g) => g.pending));
	const accounts = $derived(epic ? platforms.epicAccounts : ubi ? platforms.ubisoftAccounts : null);
	const accountsError = $derived(epic ? platforms.epicAccountsError : ubi ? platforms.ubisoftAccountsError : null);
	const libError = $derived(platforms.libraryErrors[service]);
	const accountsReady = $derived(!linked || accounts !== null);
	const empty = $derived(linked ? accounts !== null && accounts.length === 0 : lib !== null && games.length === 0);
	const loading = $derived(!lib || (!accountsReady && games.length === 0));
	const failed = $derived((!lib && !!libError) || (!accountsReady && games.length === 0 && !!accountsError));

	const shown = $derived(filteredGames(games, filter, query));

	function line(g: PGame): string {
		if (g.size <= 0 && g.cached <= 0) return t('plat.st.unknown');
		return g.size > 0 ? statusLine(g) : bytes(g.cached);
	}
	function badge(g: PGame): { text: string; cls: string } | null {
		if (g.staged) return { text: t('plat.b.staged'), cls: 'accent' };
		if (g.pending) return { text: t('plat.b.update'), cls: 'warn' };
		if (g.mark === 'new') return { text: t('plat.b.new'), cls: 'accent' };
		if (g.gone) return { text: t('plat.b.gone'), cls: '' };
		return null;
	}
	const errorText = $derived(
		!lib?.error ? null : lib.error === 'epic_signin' ? t('plat.error.epic_signin') : lib.error === 'ubisoft_signin' ? t('plat.error.ubisoft_signin') : t('plat.error', { platform: serviceName(service) })
	);
</script>

{#if empty}
	<EmptyState icon="games" title={t(epic ? 'plat.epic.empty.title' : ubi ? 'plat.ubi.empty.title' : bnet ? 'plat.bnet.empty.title' : 'plat.riot.empty.title')} text={t(epic ? 'plat.epic.empty.text' : ubi ? 'plat.ubi.empty.text' : bnet ? 'plat.bnet.empty.text' : 'plat.riot.empty.text')}>
		{#if linked}
			<button class="pb pb-fill start" onclick={() => (platforms.linkOpen = true)}><Glyph name="link" size={18} weight={2.2} />{t(ubi ? 'plat.ubi.link' : 'plat.epic.link')}</button>
		{/if}
	</EmptyState>
{:else if failed}
	<div class="section">
		<div class="note glass">
			<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="alert" size={18} weight={2.2} /></span>
			<span class="grow"><span class="b t-foot">{libError ?? accountsError ?? t('err.generic')}</span></span>
			<button class="pb pb-gray" onclick={() => platforms.start(service)}>{t('steam.link.again')}</button>
		</div>
	</div>
{:else if loading}
	<div class="section"><p class="t-sub t-2 loading">{t('plat.loading')}</p></div>
{:else}
	{#if errorText}
		<div class="section">
			<button class="note glass press" onclick={() => linked && (platforms.linkOpen = true)}>
				<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="alert" size={18} weight={2.2} /></span>
				<span class="grow"><span class="b t-foot">{errorText}</span></span>
				{#if linked}<Glyph name="chevronRight" size={18} weight={2.4} />{/if}
			</button>
		</div>
	{/if}

	{#if admin && pending.length}
		<div class="section">
			<ul class="group notes">
				{#each pending as g (g.id)}
					<li>
						<button class="cell" style:--inset="56px" onclick={() => platforms.open(service, g.id)}>
							<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="downloads" size={18} weight={2.2} /></span>
							<span class="grow"><span class="b clip">{t('steam.now.update', { game: g.name })}</span><span class="b t-foot t-2">{t('steam.now.updateText', { size: bytes(g.pending!.bytes) })}</span></span>
							<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
						</button>
					</li>
				{/each}
			</ul>
		</div>
	{/if}

	<LibraryTools {games} bind:query bind:filter {layout} {onlayout} />

	{#if shown.length === 0}
		<div class="section"><p class="t-sub t-2 nothing">{query.trim() ? t('plat.noMatch', { q: query.trim() }) : t('plat.noneHere')}</p></div>
	{:else if viewLayout === 'grid'}
		<div class="section wide">
			<ul class="grid">
				{#each shown as g (g.id)}
					{@const st = cacheStatus(g)}
					{@const b = badge(g)}
					{@const job = openJob(service, g.id)}
					<li>
						<button class="card press" onclick={() => platforms.open(service, g.id)} aria-label="{g.name}, {job ? jobLine(job) : line(g)}">
							<span class="art">
								<Cover game={coverOf(g)} />
								{#if b}<span class="tag {b.cls} on-art">{b.text}</span>{/if}
								{#if g.follow}<span class="kept" title={t('steam.b.follow')}><Glyph name="refresh" size={13} weight={2.6} /></span>{/if}
							</span>
							{#if job}
								<span class="meter" class:idle={job.state !== 'running'} aria-hidden="true"><span style:width="{progress(job) * 100}%"></span></span>
								<span class="name clip">{g.name}</span>
								<span class="sub clip busy">{jobLine(job)}</span>
							{:else}
								<span class="meter {st.tone}" aria-hidden="true"><span style:width="{pshare(g) * 100}%"></span></span>
								<span class="name clip">{g.name}</span>
								<span class="sub clip" class:quiet={g.size <= 0}>{line(g)}</span>
							{/if}
						</button>
					</li>
				{/each}
			</ul>
		</div>
	{:else}
		<div class="section">
			<ul class="group rows">
				{#each shown as g (g.id)}
					{@const st = cacheStatus(g)}
					{@const b = badge(g)}
					{@const job = openJob(service, g.id)}
					<li>
						<button class="cell" style:--inset="126px" onclick={() => platforms.open(service, g.id)}>
							<span class="thumb"><Cover game={coverOf(g)} wide /></span>
							<span class="grow">
								<span class="b clip strong">{g.name}</span>
								<span class="b t-foot t-2 clip">
									{#if g.follow}<Glyph name="refresh" size={11} weight={2.6} />{/if}
									{job ? jobLine(job) : line(g)}
								</span>
							</span>
							{#if b}<span class="tag {b.cls}">{b.text}</span>{/if}
							{#if job}
								<span class="ring" class:idle={job.state !== 'running'} style:--p={progress(job)} aria-hidden="true"></span>
							{:else}
								<span class="ring {st.tone}" style:--p={pshare(g)} aria-hidden="true"></span>
							{/if}
						</button>
					</li>
				{/each}
			</ul>
		</div>
	{/if}
{/if}

<PlatformGameSheet />
{#if epic}<EpicLinkSheet />{:else if ubi}<UbisoftLinkSheet />{:else if admin && bnet}<BlizzardSheet />{/if}

<style>
	.loading,
	.nothing {
		padding: 8px 2px;
	}
	.start {
		margin-top: 16px;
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
</style>
