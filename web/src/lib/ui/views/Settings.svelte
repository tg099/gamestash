<script lang="ts">
	import { goto } from '$app/navigation';
	import { about, loadAbout } from '#lib/about.svelte.ts';
	import { put } from '#lib/api.ts';
	import { app } from '#lib/state.svelte.ts';
	import type { User } from '#lib/types.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import Page from '../Page.svelte';
	import Segmented from '../Segmented.svelte';
	import Settle from '../Settle.svelte';
	import AccentPicker from '../AccentPicker.svelte';
	import LookPicker from '../LookPicker.svelte';
	import { LOOKS, LOOK_LIST } from '#lib/themes/looks.ts';
	import ThemePicker from '../ThemePicker.svelte';
	import UsersPanel from '../UsersPanel.svelte';
	import { i18n, t, type Key } from '../i18n.svelte.ts';
	import { ago, nav, pages, ui, userHue } from '../ui.svelte.ts';
	import DnsPanel from '../extras/DnsPanel.svelte';
	import HaPanel from '../extras/HaPanel.svelte';
	import NotifyPanel from '../extras/NotifyPanel.svelte';
	import { extras, reviewYear } from '../extras/extras.svelte.ts';
	import ImportPanel from '../import/ImportPanel.svelte';
	import StoragePanel from '../manage/StoragePanel.svelte';
	import PlatformDefaults from '../platforms/PlatformDefaults.svelte';
	import ApiKeys from '../prefill/ApiKeys.svelte';
	import PrefillSettings from '../prefill/PrefillSettings.svelte';
	import CdnServers from '../steam/CdnServers.svelte';
	import GameModeIgnored from '../steam/GameModeIgnored.svelte';
	import Requests from '../steam/Requests.svelte';
	import SteamAccounts from '../steam/SteamAccounts.svelte';
	import SteamDefaults from '../steam/SteamDefaults.svelte';
	import { steamSettings } from '../steam/settings.svelte.ts';
	import { steam } from '../steam/steam.svelte.ts';

	// Settings like a system settings app: a list of areas, each with its own page (and URL).
	// Desktop: the list on the left, the open area beside it. Phone: the list, then the area.
	type Area = { id: string; label: Key; icon: GlyphName; tile: string; admin?: boolean };
	const AREAS: Area[] = [
		{ id: 'profile', label: 'set.cat.profile', icon: 'user', tile: '--tile-slate' },
		{ id: 'accounts', label: 'set.cat.accounts', icon: 'games', tile: '--tile-blue' },
		{ id: 'look', label: 'set.cat.look', icon: 'sparkle', tile: '--tile-violet' },
		{ id: 'themes', label: 'set.cat.themes', icon: 'grid', tile: '--tile-pink' },
		{ id: 'updates', label: 'set.cat.updates', icon: 'refresh', tile: '--accent', admin: true },
		{ id: 'internet', label: 'set.cat.internet', icon: 'clock', tile: '--tile-indigo', admin: true },
		{ id: 'people', label: 'set.cat.people', icon: 'users', tile: '--tile-cyan', admin: true },
		{ id: 'storage', label: 'set.cat.storage', icon: 'disk', tile: '--tile-grey', admin: true },
		{ id: 'import', label: 'set.cat.import', icon: 'stash', tile: '--tile-violet', admin: true },
		{ id: 'network', label: 'set.cat.network', icon: 'globe', tile: '--tile-green', admin: true },
		{ id: 'notify', label: 'set.cat.notify', icon: 'bell', tile: '--tile-red', admin: true },
		{ id: 'home', label: 'set.cat.home', icon: 'home', tile: '--tile-orange', admin: true },
		{ id: 'about', label: 'set.cat.about', icon: 'shield', tile: '--tile-grey' }
	];

	const me = $derived(app.user);
	const admin = $derived(!!me?.is_admin);
	const shown = $derived(AREAS.filter((a) => !a.admin || admin));
	const groups = $derived([
		{ label: 'set.group.you' as Key, areas: shown.filter((a) => !a.admin && a.id !== 'about') },
		...(admin ? [{ label: 'set.group.house' as Key, areas: shown.filter((a) => a.admin) }] : []),
		{ label: 'set.group.more' as Key, areas: shown.filter((a) => a.id === 'about') }
	]);

	const onTab = $derived(nav.tab === 'settings');
	// desktop always shows an area; the phone shows the list until one is picked
	const current = $derived(shown.find((a) => a.id === nav.sub) ?? (ui.phone ? null : shown[0]));

	// pages opened from an area name it in their path ("Personen › Alex")
	$effect(() => {
		nav.areaLabel = current ? t(current.label) : t('tab.settings');
	});

	$effect(() => {
		if (!onTab) return;
		loadAbout();
		steam.loadAccounts();
		if (admin) updates.load();
	});
	$effect(() => {
		if (onTab && admin && (current?.id === 'updates' || current?.id === 'people' || current?.id === 'network')) steamSettings.load();
	});

	// another area starts at its top, not wherever the last one was scrolled to (which also made
	// the page jump when the new area was shorter)
	let root: HTMLElement | undefined = $state();
	let shownId: string | null | undefined = undefined;
	let started = false;
	$effect(() => {
		const id = current?.id ?? null;
		if (started && id !== shownId) root?.closest('.scroller')?.scrollTo({ top: 0 });
		started = !!root;
		shownId = id;
	});

	// Desktop: an area's first box sits level with the list's first box, and a heading it starts with
	// level with the list's first heading. What comes first only shows once a panel has loaded.
	let pane: HTMLElement | undefined = $state();
	let listEl: HTMLElement | undefined = $state();
	let headRoom = $state(0);
	$effect(() => {
		const p = pane;
		const l = listEl;
		if (!p || !l) return;
		const fit = () => {
			const first = p.querySelector('.section-head, .group, .plat');
			const box = l.querySelector('.areas');
			// offsetTop: the list is sticky (so the offset parent) and may be scrolled itself
			headRoom = first && !first.matches('.section-head') && box instanceof HTMLElement ? box.offsetTop - (parseFloat(getComputedStyle(l).paddingTop) || 0) : 0;
		};
		fit();
		const mo = new MutationObserver(fit);
		mo.observe(p, { childList: true, subtree: true });
		return () => mo.disconnect();
	});

	// Desktop: the list never moves while the area scrolls. It sticks right where it sits at rest (at
	// top 0 it slid up by the large title's height first), and it is never taller than the room below
	// that – a sticky box that does not fit gets pushed up anyway; in a low window it scrolls itself.
	// Measured from the grid, which never sticks, so the values are the same at any scroll position.
	let split: HTMLElement | undefined = $state();
	let stick = $state(0);
	let listMax = $state(0);
	$effect(() => {
		const el = split;
		const l = listEl;
		const sc = el?.closest<HTMLElement>('.scroller');
		if (!el || !l || !sc) return;
		const fit = () => {
			const cs = getComputedStyle(sc);
			const padTop = parseFloat(cs.paddingTop) || 0;
			const padBottom = parseFloat(cs.paddingBottom) || 0;
			const rest = el.getBoundingClientRect().top - sc.getBoundingClientRect().top + sc.scrollTop - padTop;
			stick = Math.max(0, Math.floor(rest + (parseFloat(getComputedStyle(l).marginTop) || 0)));
			listMax = Math.max(160, sc.clientHeight - padTop - padBottom - stick);
		};
		let raf = 0;
		const schedule = () => {
			if (raf) return;
			raf = requestAnimationFrame(() => {
				raf = 0;
				fit();
			});
		};
		fit();
		const ro = new ResizeObserver(schedule);
		ro.observe(sc);
		const head = sc.querySelector('.large');
		if (head) ro.observe(head);
		return () => {
			if (raf) cancelAnimationFrame(raf);
			ro.disconnect();
		};
	});

	// small hints in the list: what needs a look
	const steamWarn = $derived((steam.accounts ?? []).some((a) => a.mine && a.state === 'signin'));
	const badge = (id: string) => (id === 'accounts' && steamWarn) || (id === 'about' && admin && updates.fresh);

	const currentLook = $derived(ui.look === 'standard' ? t('look.standard') : (LOOKS[ui.look]?.name ?? t('look.standard')));

	// ------------------------------------------------------------ profile
	let name = $state('');
	$effect(() => {
		name = app.user?.display_name ?? '';
	});
	async function saveName() {
		const n = name.trim();
		if (!n || n === me?.display_name) return (name = me?.display_name ?? '');
		try {
			const r = await put<{ user: User }>('/api/auth/me', { display_name: n });
			app.user = r.user;
			ui.say(t('toast.saved'));
		} catch (e) {
			ui.fail(e);
		}
	}
	function signOut() {
		ui.ask = {
			title: t('account.signoutQ'),
			label: t('account.signout'),
			run: async () => {
				await app.signOut();
				goto('/login');
			}
		};
	}

	// ------------------------------------------------------------ updates: one platform at a time
	type Plat = 'steam' | 'epicgames' | 'uplay' | 'blizzard' | 'riot';
	let plat = $state<Plat>('steam');

	// ------------------------------------------------------------ about
	const upd = $derived(updates.state);
	async function checkUpdate() {
		if (updates.state?.available) return updates.open(about.source);
		try {
			await updates.check();
			if (updates.state && !updates.state.available && !updates.state.error) ui.say(t('update.upToDate'));
		} catch (e) {
			ui.fail(e);
		}
	}
</script>

{#snippet list()}
	{#each groups as g (g.label)}
		{#if g.areas.length}
			<p class="list-head">{t(g.label)}</p>
			<ul class="group areas">
				{#each g.areas as a (a.id)}
					<li>
						<button class="cell" style:--inset="56px" aria-current={current?.id === a.id ? 'page' : undefined} onclick={() => nav.openSettings(a.id)}>
							<span class="tile-icon" style:background="var({a.tile})"><Glyph name={a.icon} size={18} weight={2.2} /></span>
							<span class="grow clip">{t(a.label)}</span>
							{#if badge(a.id)}<span class="dot" title={t('set.needsLook')}></span>{/if}
							<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
						</button>
					</li>
				{/each}
			</ul>
		{/if}
	{/each}
{/snippet}

<!-- desktop: a second sidebar beside the first, in its style – no boxes, no coloured tiles -->
{#snippet sideList()}
	{#each groups as g (g.label)}
		{#if g.areas.length}
			<p class="list-head">{t(g.label)}</p>
			<ul class="areas">
				{#each g.areas as a (a.id)}
					<li>
						<button class="area" aria-current={current?.id === a.id ? 'page' : undefined} onclick={() => nav.openSettings(a.id)}>
							<Glyph name={a.icon} size={18} weight={2} />
							<span class="grow clip">{t(a.label)}</span>
							{#if badge(a.id)}<span class="dot" title={t('set.needsLook')}></span>{/if}
						</button>
					</li>
				{/each}
			</ul>
		{/if}
	{/each}
{/snippet}

{#snippet area(a: Area)}
	{#if a.id === 'profile' && me}
		<section class="section">
			<div class="group">
				<div class="cell me">
					<span class="avatar uav" aria-hidden="true" style:--uh={userHue(me.id)}>{(me.display_name.trim() || '?').charAt(0).toUpperCase()}</span>
					<span class="grow">
						<input class="name" bind:value={name} onblur={saveName} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} maxlength="60" aria-label={t('account.name')} title={t('set.you.rename')} />
						<span class="b t-foot t-2">@{me.username} · {me.is_admin ? t('users.admin') : t('users.user')}</span>
					</span>
				</div>
				<button class="cell" style:--inset="56px" onclick={() => (ui.passwordOpen = true)}>
					<span class="tile-icon" style:background="var(--tile-slate)"><Glyph name="key" size={18} weight={2.2} /></span>
					<span class="grow">{t('account.password')}</span>
					<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
				</button>
				<button class="cell" style:--inset="56px" onclick={signOut}>
					<span class="tile-icon" style:background="var(--tile-red)"><Glyph name="logout" size={18} weight={2.2} /></span>
					<span class="grow danger">{t('account.signout')}</span>
				</button>
			</div>
		</section>
	{:else if a.id === 'themes'}
		<div class="stack"><LookPicker /></div>
	{:else if a.id === 'accounts'}
		<div class="stack"><SteamAccounts active={onTab} /></div>
	{:else if a.id === 'look'}
		<div class="stack">
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.appearance')}</span></div>
				<div class="group"><ThemePicker /></div>
				<p class="section-foot">{t('account.appearanceHint')}</p>
			</section>
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.look')}</span></div>
				<div class="group">
					<button class="cell" style:--inset="56px" onclick={() => nav.openSettings('themes')}>
						<span class="tile-icon" style:background="var(--tile-pink)"><Glyph name="grid" size={18} weight={2.2} /></span>
						<span class="grow">{currentLook}</span>
						<span class="value">{t('look.count', { n: LOOK_LIST.length })}</span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
				</div>
			</section>
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.accent')}</span></div>
				<div class="group"><AccentPicker /></div>
				{#if ui.look !== 'standard'}<p class="section-foot">{t('account.accentLocked')}</p>{/if}
			</section>
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.language')}</span></div>
				<div class="group pad">
					<Segmented
						bind:value={() => i18n.pref, (v) => ui.setLang(v)}
						label={t('account.language')}
						options={[
							{ value: 'system', label: t('lang.system') },
							{ value: 'de', label: 'Deutsch' },
							{ value: 'en', label: 'English' }
						]}
					/>
				</div>
			</section>
		</div>
	{:else if a.id === 'updates'}
		<div class="plat">
			<Segmented
				bind:value={plat}
				label={t('plat.switch')}
				options={[
					{ value: 'steam', label: t('plat.name.steam') },
					{ value: 'epicgames', label: t('plat.name.epicgames') },
					{ value: 'uplay', label: t('plat.name.uplay') },
					{ value: 'blizzard', label: t('plat.name.blizzard') },
					{ value: 'riot', label: t('plat.name.riot') }
				]}
			/>
		</div>
		<div class="stack">
			{#if plat === 'steam'}<SteamDefaults />
			{:else}{#key plat}<PlatformDefaults service={plat} active={onTab} />{/key}{/if}
		</div>
	{:else if a.id === 'internet'}
		<div class="stack">
			<PrefillSettings active={onTab} />
			<GameModeIgnored active={onTab} />
		</div>
	{:else if a.id === 'people'}
		<div class="stack">
			<UsersPanel active={onTab} />
			<Requests />
		</div>
	{:else if a.id === 'storage'}
		<div class="stack"><StoragePanel active={onTab} /></div>
	{:else if a.id === 'import'}
		<div class="stack"><ImportPanel active={onTab} /></div>
	{:else if a.id === 'network'}
		<div class="stack">
			<section class="section">
				<div class="group">
					<button class="cell" style:--inset="56px" onclick={() => (extras.dnsSetupOpen = true)}>
						<span class="tile-icon" style:background="var(--tile-green)"><Glyph name="globe" size={18} weight={2.2} /></span>
						<span class="grow">
							<span class="b">{t('dns.open')}</span>
							<span class="b t-foot t-2">{extras.dnsKind ? t(`dns.kind.${extras.dnsKind}` as Key) : t('dns.openNone')}</span>
						</span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
				</div>
			</section>
			<DnsPanel active={onTab} />
			<CdnServers />
		</div>
	{:else if a.id === 'notify'}
		<div class="stack"><NotifyPanel active={onTab} /></div>
	{:else if a.id === 'home'}
		<div class="stack">
			<HaPanel active={onTab} />
			<ApiKeys active={onTab} />
		</div>
	{:else if a.id === 'about'}
		<div class="stack">
			<section class="section">
				<div class="group">
					{#if admin && upd}
						<button class="cell" style:--inset="56px" onclick={checkUpdate} disabled={updates.checking || (!upd.enabled && !upd.available)}>
							<span class="tile-icon" style:background={upd.available ? 'var(--accent)' : 'var(--tile-grey)'}><Glyph name={upd.available ? 'sparkle' : 'refresh'} size={18} weight={2.2} /></span>
							<span class="grow">
								{#if upd.available}
									<span class="b">{t('update.available', { version: (upd.latest ?? '').toUpperCase() })}</span>
									<span class="b t-foot t-2">{t('update.current', { version: upd.current.toUpperCase() })} · {t('update.whatsNew')}</span>
								{:else}
									<span class="b">{t('update.current', { version: upd.current.toUpperCase() })}</span>
									<span class="b t-foot t-2">
										{#if !upd.enabled}{upd.current === 'dev' ? t('update.dev') : t('update.off')}
										{:else if updates.checking}{t('update.checking')}
										{:else if upd.error}{t('update.failed')}
										{:else}{t('update.upToDate')}{upd.checked_at ? ` · ${t('update.checked', { ago: ago(upd.checked_at) })}` : ''}{/if}
									</span>
								{/if}
							</span>
							{#if upd.available}<span class="chev"><Glyph name="external" size={17} weight={2.2} /></span>
							{:else if upd.enabled}<span class="cell-pill">{t('update.check')}</span>{/if}
						</button>
					{:else}
						<div class="cell" style:--inset="56px">
							<span class="tile-icon" style:background="var(--tile-grey)"><Glyph name="shield" size={18} weight={2.2} /></span>
							<span class="grow">{t('update.current', { version: about.version.toUpperCase() })}</span>
						</div>
					{/if}
					<button class="cell" style:--inset="56px" onclick={() => (extras.reviewOpen = true)}>
						<span class="tile-icon" style:background="var(--tile-violet)"><Glyph name="sparkle" size={18} weight={2.2} /></span>
						<span class="grow"><span class="b">{t('extras.review', { year: reviewYear() })}</span><span class="b t-foot t-2">{t('extras.reviewSub')}</span></span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
					<a class="cell" style:--inset="56px" href={about.source} target="_blank" rel="noopener noreferrer">
						<span class="tile-icon" style:background="var(--tile-slate)"><Glyph name="external" size={17} weight={2.2} /></span>
						<span class="grow">{t('about.source')}</span>
					</a>
				</div>
			</section>
		</div>
	{/if}
{/snippet}

<Page
	title={ui.phone && current ? t(current.label) : t('tab.settings')}
	back={ui.phone && current ? { label: t('tab.settings'), run: () => nav.openSettings(null) } : undefined}
	pin={ui.phone ? undefined : '328px'}
>
	<div class="root" bind:this={root}>
		{#if ui.phone}
			{#if current}
				<div class="pane">{#key current.id}<Settle>{@render area(current)}</Settle>{/key}</div>
			{:else}
				<div class="list phone">{@render list()}</div>
			{/if}
		{:else}
			<div class="split" bind:this={split}>
				<nav class="list" aria-label={t('tab.settings')} bind:this={listEl} style:top="{stick}px" style:max-height={listMax ? `${listMax}px` : undefined}>{@render sideList()}</nav>
				{#if current}
					<!-- a page opened from the area covers it (the shell puts it there); the list stays -->
					<div class="pane" bind:this={pane} style:padding-top="{headRoom}px" inert={pages.depth > 0}>
						{#key current.id}<Settle>{@render area(current)}</Settle>{/key}
					</div>
				{/if}
			</div>
		{/if}
	</div>
</Page>

<style>
	.root {
		display: contents;
	}

	/* ------------------------------------------------ the list of areas */
	.list-head {
		padding: 0 16px 8px;
		font-size: var(--f-sub);
		font-weight: 600;
		color: var(--label-2);
	}
	.areas {
		margin-bottom: 24px;
	}
	.areas .cell[aria-current='page'] {
		background: color-mix(in srgb, var(--accent) 14%, transparent);
	}
	.areas .cell[aria-current='page'] .grow {
		font-weight: 600;
	}
	.dot {
		flex: none;
		width: 8px;
		height: 8px;
		border-radius: 50%;
		background: var(--orange);
	}
	.list.phone {
		margin: 0 16px;
	}

	/* ------------------------------------------------ desktop: list beside the open area */
	.split {
		display: grid;
		/* the page's pin (where the scroll edge starts) sits in the middle of the gap: 32 + 280 + 16 */
		grid-template-columns: 280px minmax(0, 1fr);
		gap: 32px;
		align-items: start;
		margin: 0 32px;
		max-width: var(--content-max);
	}
	.split .list {
		/* top and max-height come from the script: where it sits at rest, and the room below that */
		position: sticky;
		overflow-y: auto;
		overscroll-behavior: contain;
		scrollbar-width: thin;
		/* room for the focus ring, which the scrolling box would otherwise cut off */
		margin: -6px;
		padding: 6px;
	}
	.split .list-head {
		padding: 0 12px 6px;
		font-size: var(--f-foot);
	}
	.split .areas {
		display: grid;
		gap: 2px;
		margin: 0 0 20px;
		padding: 0;
		list-style: none;
	}
	.area {
		display: flex;
		align-items: center;
		gap: 10px;
		width: 100%;
		min-height: 36px;
		padding: 0 12px;
		border-radius: 999px;
		color: var(--label);
		font-size: var(--f-sub);
		text-align: left;
		transition: background 160ms var(--ease);
	}
	.area :global(.glyph) {
		flex: none;
		color: var(--label-2);
	}
	.area:hover {
		background: var(--fill-3);
	}
	.area[aria-current='page'] {
		background: var(--fill-2);
		font-weight: 500;
	}
	.area[aria-current='page'] :global(.glyph) {
		color: var(--accent-text);
	}
	/* one width for every area: rows stay readable, boxes line up from area to area */
	.pane {
		max-width: 920px;
	}
	.plat {
		margin: 0 0 24px;
	}
	@media (max-width: 720px) {
		.pane {
			margin: 8px 16px 0;
		}
		.plat :global(.segc button) {
			padding: 0 2px;
			font-size: var(--f-foot);
		}
	}

	/* ------------------------------------------------ profile, look */
	.me {
		gap: 12px;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.avatar {
		display: grid;
		place-items: center;
		flex: none;
		width: 44px;
		height: 44px;
		border-radius: 50%;
		font-size: 1.2rem;
		font-weight: 600;
	}
	.name {
		display: block;
		width: 100%;
		padding: 2px 0;
		border: 0;
		outline: none;
		background: none;
		color: var(--label);
		font: inherit;
		font-size: var(--f-body);
		font-weight: 600;
	}
	.name:focus {
		box-shadow: 0 1.5px 0 var(--accent);
	}
	.pad {
		padding: 10px;
	}
</style>
