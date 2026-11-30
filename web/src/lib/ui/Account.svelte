<script lang="ts">
	import { goto } from '$app/navigation';
	import { about, loadAbout } from '#lib/about.svelte.ts';
	import { put } from '#lib/api.ts';
	import { app } from '#lib/state.svelte.ts';
	import type { User } from '#lib/types.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import ExtrasCells from './extras/ExtrasCells.svelte';
	import Glyph from './Glyph.svelte';
	import { ManageCell } from './manage/index.ts';
	import Segmented from './Segmented.svelte';
	import Sheet from './Sheet.svelte';
	import SheetBar from './SheetBar.svelte';
	import SteamAccounts from './steam/SteamAccounts.svelte';
	import ThemePicker from './ThemePicker.svelte';
	import PrefillSettingsCell from './prefill/SettingsCell.svelte';
	import { i18n, t, type LangPref } from './i18n.svelte.ts';
	import ImportCell from './import/ImportCell.svelte';
	import { ago, ui, userHue } from './ui.svelte.ts';

	// Your account: profile, appearance, language, password. Admins also manage users and see updates.
	const me = $derived(app.user);
	let name = $state('');
	$effect(() => {
		if (!ui.accountOpen) return;
		name = app.user?.display_name ?? '';
		loadAbout();
		if (app.user?.is_admin) updates.load();
	});

	async function checkUpdate() {
		if (updates.state?.available) return updates.open(about.source);
		try {
			await updates.check();
			if (updates.state && !updates.state.available && !updates.state.error) ui.say(t('update.upToDate'));
		} catch (e) {
			ui.fail(e);
		}
	}
	const upd = $derived(updates.state);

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
</script>

<Sheet bind:open={ui.accountOpen} label={t('account.title')}>
	{#snippet header()}
		<SheetBar title={t('account.title')} confirm={{ label: t('common.done'), run: () => (ui.accountOpen = false) }} />
	{/snippet}
	{#if me}
		<div class="acc">
			<div class="me">
				<span class="avatar uav" aria-hidden="true" style:--uh={userHue(me.id)}>{(me.display_name || '?').charAt(0).toUpperCase()}</span>
				<div class="who">
					<input class="name t-title3" bind:value={name} onblur={saveName} onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} maxlength="60" aria-label={t('account.name')} />
					<p class="t-sub t-2">@{me.username} · {me.is_admin ? t('users.admin') : t('users.user')}</p>
				</div>
			</div>

			<SteamAccounts />

			<div class="section">
				<div class="section-head"><span class="caps">{t('account.appearance')}</span></div>
				<div class="group"><ThemePicker /></div>
				<p class="section-foot">{t('account.appearanceHint')}</p>
			</div>

			<div class="section">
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
			</div>

			{#if me.is_admin}
				<div class="section">
					<div class="section-head"><span class="caps">{t('account.admin')}</span></div>
					<div class="group">
						<button class="cell" style:--inset="56px" onclick={() => (ui.usersOpen = true)}>
							<span class="tile-icon" style:background="var(--tile-cyan)"><Glyph name="users" size={19} weight={2.1} /></span>
							<span class="grow">{t('users.title')}</span>
							<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
						</button>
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
						<ImportCell />
						<!-- (keep these comment lines between the markers: parallel edits then merge cleanly) -->
						<PrefillSettingsCell />
						<!-- (spacer) -->
						<ManageCell />
						<!-- (spacer) -->
						<ExtrasCells />
					</div>
				</div>
			{/if}

			<div class="section">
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
			</div>

			<p class="about t-foot t-2">
				Gamestash {about.version} ·
				<a href={about.source} target="_blank" rel="noopener noreferrer">{t('about.source')}</a>
			</p>
		</div>
	{/if}
</Sheet>

<style>
	.acc {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.me {
		display: flex;
		align-items: center;
		gap: 16px;
		padding: 4px 24px 24px;
	}
	.avatar {
		display: grid;
		place-items: center;
		flex: none;
		width: 64px;
		height: 64px;
		border-radius: 50%;
		font-size: 1.7rem;
		font-weight: 600;
		box-shadow: 0 10px 24px -10px rgb(0 0 0 / 0.35);
	}
	.who {
		flex: 1;
		min-width: 0;
	}
	.name {
		width: 100%;
		padding: 2px 0;
		border: 0;
		outline: none;
		background: none;
		color: var(--label);
		font-weight: 500;
	}
	.name:focus {
		box-shadow: 0 1.5px 0 var(--accent);
	}
	.pad {
		padding: 10px;
	}
	.about {
		padding: 4px 24px 0;
		text-align: center;
	}
	.about a {
		color: inherit;
		text-decoration: underline;
		text-underline-offset: 2px;
	}
</style>
