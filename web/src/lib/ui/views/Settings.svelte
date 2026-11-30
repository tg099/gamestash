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
	import { i18n, t, type LangPref } from '../i18n.svelte.ts';
	import { ago, nav, ui, userHue } from '../ui.svelte.ts';
	import { users } from '../users.svelte.ts';
	import DnsSheet from '../extras/DnsSheet.svelte';
	import HaSheet from '../extras/HaSheet.svelte';
	import NotifySheet from '../extras/NotifySheet.svelte';
	import { CHANNEL_NAMES, extras, reviewYear } from '../extras/extras.svelte.ts';
	import ImportSheet from '../import/ImportSheet.svelte';
	import { importer } from '../import/importer.svelte.ts';
	import { manage } from '../manage/manage.svelte.ts';
	import PlatformDefaults from '../platforms/PlatformDefaults.svelte';
	import ApiKeys from '../prefill/ApiKeys.svelte';
	import PrefillSettings from '../prefill/PrefillSettings.svelte';
	import CdnServers from '../steam/CdnServers.svelte';
	import Requests from '../steam/Requests.svelte';
	import SteamAccounts from '../steam/SteamAccounts.svelte';
	import SteamDefaults from '../steam/SteamDefaults.svelte';
	import { steamSettings } from '../steam/settings.svelte.ts';

	// Everything that can be set, on one page: first what belongs to you (profile, Steam accounts,
	// look), then, for admins, what applies to the whole household, grouped by the question it answers.
	const me = $derived(app.user);
	const admin = $derived(!!me?.is_admin);
	const active = $derived(nav.tab === 'settings');

	$effect(() => {
		if (!active) return;
		loadAbout();
		if (!admin) return;
		updates.load();
		steamSettings.load();
		extras.loadSummary();
		users.load().catch(() => {});
		importer.load().catch(() => {});
	});

	// ------------------------------------------------------------ you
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

	let lang = $state<LangPref>(i18n.pref);
	$effect(() => {
		if (lang !== i18n.pref) ui.setLang(lang);
	});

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

	// ------------------------------------------------------------ household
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

	const channels = $derived.by(() => {
		const n = extras.notify;
		if (!n) return '';
		const on = [n.ntfy.enabled && 'ntfy', n.discord.enabled && 'discord', n.telegram.enabled && 'telegram'].filter(Boolean) as string[];
		return on.length ? on.map((c) => CHANNEL_NAMES[c]).join(', ') : t('extras.notifyOff');
	});
	const haLine = $derived.by(() => {
		const h = extras.ha;
		if (!h) return '';
		if (!h.enabled) return t('extras.haOff');
		return h.status.status === 'connected' ? t('extras.h.status.connected') : h.status.status === 'error' ? t('extras.h.status.error') : t('extras.h.status.connecting');
	});
	const imp = $derived(importer.status);
</script>

{#snippet link(icon: GlyphName, tile: string, title: string, sub: string, run: () => void, warn = false)}
	<button class="cell" style:--inset="56px" onclick={run}>
		<span class="tile-icon" style:background="var({tile})"><Glyph name={icon} size={18} weight={2.2} /></span>
		<span class="grow">
			<span class="b">{title}</span>
			{#if sub}<span class="b t-foot" class:t-2={!warn} class:warn-text={warn}>{sub}</span>{/if}
		</span>
		<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
	</button>
{/snippet}

<Page title={t('tab.settings')}>
	{#if me}
		<h2 class="area">{t('set.area.you')}</h2>
		<div class="flow cards">
			<section class="section">
				<div class="section-head"><h2>{t('set.you.title')}</h2></div>
				<div class="group">
					<div class="cell me">
						<span class="avatar uav" aria-hidden="true" style:--uh={userHue(me.id)}>{(me.display_name || '?').charAt(0).toUpperCase()}</span>
						<span class="grow">
							<input class="name" bind:value={name} onblur={saveName} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} maxlength="60" aria-label={t('account.name')} />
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
				<p class="section-foot">{t('set.you.foot')}</p>
			</section>

			<section class="section">
				<div class="section-head"><h2>{t('set.steam.accounts')}</h2></div>
				<p class="section-lead">{t('set.steam.accountsLead')}</p>
				<SteamAccounts {active} />
			</section>

			<section class="section">
				<div class="section-head"><h2>{t('account.appearance')}</h2></div>
				<div class="group"><ThemePicker /></div>
				<p class="section-foot">{t('account.appearanceHint')}</p>
				<h3 class="sub-head">{t('account.language')}</h3>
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

		{#if admin}
			<h2 class="area">{t('set.area.house')}</h2>
			<p class="area-lead">{t('set.area.houseLead')}</p>
			<div class="flow cards">
				<section class="section">
					<div class="section-head"><h2>{t('set.updates.title')}</h2></div>
					<p class="section-lead">{t('set.updates.lead')}</p>
					<SteamDefaults />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.internet.title')}</h2></div>
					<p class="section-lead">{t('set.internet.lead')}</p>
					<PrefillSettings {active} />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.other.title')}</h2></div>
					<p class="section-lead">{t('set.other.lead')}</p>
					<h3 class="sub-head">{t('plat.name.epicgames')}</h3>
					<PlatformDefaults service="epicgames" {active} />
					<h3 class="sub-head">{t('plat.name.blizzard')}</h3>
					<PlatformDefaults service="blizzard" {active} />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.people.title')}</h2></div>
					<p class="section-lead">{t('set.people.lead')}</p>
					<div class="group">
						{@render link('users', '--tile-cyan', t('set.people.manage'), users.list.length ? t('set.people.count', { n: users.list.length }) : '', () => (ui.usersOpen = true))}
					</div>
					<h3 class="sub-head">{t('steam.set.requests')}</h3>
					<Requests />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.storage.title')}</h2></div>
					<p class="section-lead">{t('set.storage.lead')}</p>
					<div class="group">
						{@render link('disk', '--tile-indigo', t('manage.title'), t('set.storage.manageSub'), () => (manage.open = true))}
						{@render link(
							'stash',
							'--tile-violet',
							t('import.title'),
							imp?.running ? t('import.cellRunning') : imp?.completed_at ? t('import.cellDone') : t('set.storage.importSub'),
							() => (importer.open = true)
						)}
					</div>
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.net.title')}</h2></div>
					<p class="section-lead">{t('set.net.lead')}</p>
					<div class="group">
						{@render link('globe', '--tile-green', t('extras.dns'), t('extras.dnsSub'), () => (extras.dnsOpen = true))}
					</div>
					<h3 class="sub-head">{t('steam.set.cdn')}</h3>
					<CdnServers />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.smart.title')}</h2></div>
					<p class="section-lead">{t('set.smart.lead')}</p>
					<div class="group">
						{@render link('bell', '--tile-red', t('extras.notify'), channels, () => (extras.notifyOpen = true))}
						{@render link('home', '--tile-blue', t('set.smart.mqtt'), haLine, () => (extras.haOpen = true), extras.ha?.status.status === 'error')}
					</div>
					<h3 class="sub-head">{t('prefill.keys.title')}</h3>
					<ApiKeys {active} />
				</section>

				<section class="section">
					<div class="section-head"><h2>{t('set.about.title')}</h2></div>
					<div class="group">
						{#if upd}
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
						{/if}
						{@render link('sparkle', '--tile-violet', t('extras.review', { year: reviewYear() }), t('extras.reviewSub'), () => (extras.reviewOpen = true))}
					</div>
					<p class="section-foot">
						Gamestash {about.version} · <a href={about.source} target="_blank" rel="noopener noreferrer">{t('about.source')}</a>
					</p>
				</section>
			</div>

			<NotifySheet />
			<HaSheet />
			<DnsSheet />
			<ImportSheet />
		{:else}
			<p class="about t-foot t-2">
				Gamestash {about.version} · <a href={about.source} target="_blank" rel="noopener noreferrer">{t('about.source')}</a>
			</p>
		{/if}
	{/if}
</Page>

<style>
	.area {
		margin: 8px 16px 16px;
		font-size: var(--f-t2);
		font-weight: 600;
		letter-spacing: var(--tr-t2);
	}
	.area-lead {
		margin: -10px 16px 20px;
		font-size: var(--f-sub);
		color: var(--label-2);
	}
	.area + .flow,
	.area-lead + .flow {
		margin-top: 0;
	}
	.flow + .area {
		margin-top: 24px;
	}
	@media (min-width: 721px) {
		.area,
		.area-lead {
			margin-left: 32px;
			margin-right: 32px;
		}
	}
	.cards {
		columns: 3 400px;
	}
	.cards .section-head {
		padding-left: 4px;
	}
	.cards h2 {
		font-size: var(--f-t3);
	}
	.cards .section-lead {
		padding: 0 4px;
	}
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
	.section-foot a,
	.about a {
		color: inherit;
		text-decoration: underline;
		text-underline-offset: 2px;
	}
	.about {
		margin: 0 16px;
	}
	@media (min-width: 721px) {
		.about {
			margin: 0 32px;
		}
	}
</style>
