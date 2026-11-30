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
	import ThemePicker from '../ThemePicker.svelte';
	import UsersPanel from '../UsersPanel.svelte';
	import { i18n, t, type Key, type LangPref } from '../i18n.svelte.ts';
	import { ago, nav, ui, userHue } from '../ui.svelte.ts';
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
	import Requests from '../steam/Requests.svelte';
	import SteamAccounts from '../steam/SteamAccounts.svelte';
	import SteamDefaults from '../steam/SteamDefaults.svelte';
	import { steamSettings } from '../steam/settings.svelte.ts';
	import { steam } from '../steam/steam.svelte.ts';

	// Settings like a system settings app: a list of areas, each with its own page (and URL).
	// Desktop: the list on the left, the open area beside it. Phone: the list, then the area.
	type Area = { id: string; label: Key; lead?: Key; icon: GlyphName; tile: string; admin?: boolean };
	const AREAS: Area[] = [
		{ id: 'profile', label: 'set.cat.profile', icon: 'user', tile: '--tile-slate' },
		{ id: 'accounts', label: 'set.cat.accounts', lead: 'set.steam.accountsLead', icon: 'games', tile: '--tile-blue' },
		{ id: 'look', label: 'set.cat.look', icon: 'sparkle', tile: '--tile-violet' },
		{ id: 'updates', label: 'set.cat.updates', lead: 'set.updates.lead', icon: 'refresh', tile: '--accent', admin: true },
		{ id: 'internet', label: 'set.cat.internet', lead: 'set.internet.lead', icon: 'clock', tile: '--tile-indigo', admin: true },
		{ id: 'people', label: 'set.cat.people', lead: 'set.people.lead', icon: 'users', tile: '--tile-cyan', admin: true },
		{ id: 'storage', label: 'set.cat.storage', lead: 'set.storage.lead', icon: 'disk', tile: '--tile-grey', admin: true },
		{ id: 'import', label: 'set.cat.import', lead: 'import.intro', icon: 'stash', tile: '--tile-violet', admin: true },
		{ id: 'network', label: 'set.cat.network', lead: 'extras.d.intro', icon: 'globe', tile: '--tile-green', admin: true },
		{ id: 'notify', label: 'set.cat.notify', lead: 'extras.n.intro', icon: 'bell', tile: '--tile-red', admin: true },
		{ id: 'home', label: 'set.cat.home', lead: 'extras.h.intro', icon: 'home', tile: '--tile-orange', admin: true },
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

	$effect(() => {
		if (!onTab) return;
		loadAbout();
		steam.loadAccounts();
		if (admin) updates.load();
	});
	$effect(() => {
		if (onTab && admin && (current?.id === 'updates' || current?.id === 'people' || current?.id === 'network')) steamSettings.load();
	});

	// small hints in the list: what needs a look
	const steamWarn = $derived((steam.accounts ?? []).some((a) => a.mine && a.state === 'signin'));
	const badge = (id: string) => (id === 'accounts' && steamWarn) || (id === 'about' && admin && updates.fresh);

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

	// ------------------------------------------------------------ look
	let lang = $state<LangPref>(i18n.pref);
	$effect(() => {
		if (lang !== i18n.pref) ui.setLang(lang);
	});

	// ------------------------------------------------------------ updates: one platform at a time
	type Plat = 'steam' | 'epicgames' | 'blizzard';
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

{#snippet area(a: Area)}
	{#if a.id === 'profile' && me}
		<div class="flow">
			<section class="section">
				<div class="group">
					<div class="cell me">
						<span class="avatar uav" aria-hidden="true" style:--uh={userHue(me.id)}>{(me.display_name || '?').charAt(0).toUpperCase()}</span>
						<span class="grow">
							<input class="name" bind:value={name} onblur={saveName} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} maxlength="60" aria-label={t('account.name')} />
							<span class="b t-foot t-2">@{me.username} · {me.is_admin ? t('users.admin') : t('users.user')}</span>
						</span>
					</div>
				</div>
				<p class="section-foot">{t('set.you.foot')}</p>
			</section>
			<section class="section">
				<div class="group">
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
		</div>
	{:else if a.id === 'accounts'}
		<div class="flow"><SteamAccounts active={onTab} /></div>
	{:else if a.id === 'look'}
		<div class="flow">
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.appearance')}</span></div>
				<div class="group"><ThemePicker /></div>
				<p class="section-foot">{t('account.appearanceHint')}</p>
			</section>
			<section class="section">
				<div class="section-head"><span class="caps">{t('account.language')}</span></div>
				<div class="group pad">
					<Segmented
						bind:value={lang}
						label={t('account.language')}
						options={[
							{ value: 'system', label: t('lang.system') },
							{ value: 'de', label: 'Deutsch' },
							{ value: 'en', label: 'English' }
						]}
					/>
				</div>
				<p class="section-foot">{t('account.languageHint', { lang: i18n.system === 'de' ? 'Deutsch' : 'English' })}</p>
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
					{ value: 'blizzard', label: t('plat.name.blizzard') }
				]}
			/>
		</div>
		<div class="flow">
			{#if plat === 'steam'}<SteamDefaults />
			{:else}{#key plat}<PlatformDefaults service={plat} active={onTab} />{/key}{/if}
		</div>
	{:else if a.id === 'internet'}
		<div class="flow"><PrefillSettings active={onTab} /></div>
	{:else if a.id === 'people'}
		<div class="flow">
			<UsersPanel active={onTab} />
			<Requests />
		</div>
	{:else if a.id === 'storage'}
		<div class="flow"><StoragePanel active={onTab} /></div>
	{:else if a.id === 'import'}
		<div class="flow"><ImportPanel active={onTab} /></div>
	{:else if a.id === 'network'}
		<div class="flow">
			<DnsPanel active={onTab} />
			<CdnServers />
		</div>
	{:else if a.id === 'notify'}
		<div class="flow"><NotifyPanel active={onTab} /></div>
	{:else if a.id === 'home'}
		<div class="flow">
			<HaPanel active={onTab} />
			<ApiKeys active={onTab} />
		</div>
	{:else if a.id === 'about'}
		<div class="flow">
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
>
	{#if ui.phone}
		{#if current}
			{#if current.lead}<p class="lead phone">{t(current.lead)}</p>{/if}
			<div class="pane">{#key current.id}{@render area(current)}{/key}</div>
		{:else}
			<div class="list phone">{@render list()}</div>
		{/if}
	{:else}
		<div class="split">
			<nav class="list" aria-label={t('tab.settings')}>{@render list()}</nav>
			{#if current}
				<div class="pane">
					<header class="pane-head">
						<h2>{t(current.label)}</h2>
						{#if current.lead}<p class="lead">{t(current.lead)}</p>{/if}
					</header>
					{#key current.id}{@render area(current)}{/key}
				</div>
			{/if}
		</div>
	{/if}
</Page>

<style>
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
		grid-template-columns: 280px minmax(0, 1fr);
		gap: 32px;
		align-items: start;
		margin: 0 32px;
		max-width: var(--content-max);
	}
	.split .list {
		position: sticky;
		/* counted from below the scroller's top padding (the bar) */
		top: 16px;
	}
	.split .areas .cell {
		min-height: 46px;
		padding-top: 7px;
		padding-bottom: 7px;
	}
	.split .areas .chev {
		display: none;
	}
	.pane-head {
		margin: 0 0 20px;
		padding: 0 4px;
	}
	.pane-head h2 {
		font-size: var(--f-t2);
		font-weight: 600;
		letter-spacing: var(--tr-t2);
	}
	.lead {
		max-width: 70ch;
		margin-top: 6px;
		font-size: var(--f-sub);
		line-height: 1.45;
		color: var(--label-2);
	}
	.lead.phone {
		margin: -8px 20px 20px;
	}
	.plat {
		max-width: 420px;
		margin: 0 0 24px;
	}
	@media (max-width: 720px) {
		.pane {
			margin: 0 16px;
		}
	}

	/* ------------------------------------------------ profile, look */
	.me {
		gap: 14px;
		padding-top: 14px;
		padding-bottom: 14px;
	}
	.avatar {
		display: grid;
		place-items: center;
		flex: none;
		width: 48px;
		height: 48px;
		border-radius: 50%;
		font-size: 1.3rem;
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
		font-size: var(--f-t3);
		font-weight: 600;
	}
	.name:focus {
		box-shadow: 0 1.5px 0 var(--accent);
	}
	.pad {
		padding: 10px;
	}
</style>
