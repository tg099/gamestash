<script lang="ts">
	import { del, post } from '#lib/api.ts';
	import Field from '../Field.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { platforms } from './platforms.svelte.ts';

	// Linking a Ubisoft account: e-mail and password once, then the code of the second factor if the
	// account has one. Gamestash keeps only Ubisoft's remember-me ticket, never the password.
	// Below, the accounts already linked (own ones; an admin sees everyone's).
	let email = $state('');
	let password = $state('');
	let code = $state('');
	let pending = $state<string | null>(null);
	let busy = $state(false);
	let error = $state('');

	$effect(() => {
		if (!platforms.linkOpen) return;
		email = '';
		password = '';
		code = '';
		pending = null;
		error = '';
		platforms.loadUbisoftAccounts();
	});

	function linked(name: string) {
		ui.say(t('plat.ubi.linked', { name }));
		email = '';
		password = '';
		code = '';
		pending = null;
		platforms.loadUbisoftAccounts();
		platforms.load('uplay');
	}

	async function link() {
		busy = true;
		error = '';
		try {
			const r = await post<{ id?: number; display_name?: string; pending?: string }>('/api/ubisoft/accounts', { email, password });
			password = '';
			if (r.pending) pending = r.pending;
			else linked(r.display_name ?? '');
		} catch (e) {
			error = (e as Error).message;
		} finally {
			busy = false;
		}
	}

	async function confirm() {
		busy = true;
		error = '';
		try {
			const r = await post<{ id: number; display_name: string }>('/api/ubisoft/accounts/confirm', { pending, code });
			linked(r.display_name);
		} catch (e) {
			error = (e as Error).message;
		} finally {
			busy = false;
		}
	}

	function unlink(id: number, name: string) {
		ui.ask = {
			title: t('plat.epic.unlinkQ', { name }),
			message: t('plat.ubi.unlinkMsg'),
			label: t('plat.epic.unlink'),
			run: async () => {
				try {
					await del(`/api/ubisoft/accounts/${id}`);
					platforms.loadUbisoftAccounts();
					platforms.load('uplay');
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}
</script>

<Sheet bind:open={platforms.linkOpen} label={t('plat.ubi.linkTitle')}>
	{#snippet header()}
		<SheetBar title={t('plat.ubi.linkTitle')} />
	{/snippet}
	<div class="body">
		<div class="section">
			{#if pending}
				<form class="form" onsubmit={(e) => (e.preventDefault(), confirm())}>
					<p class="t-sub">{t('plat.ubi.codeText')}</p>
					<Field label={t('plat.ubi.code')} bind:value={code} mono autocomplete="one-time-code" {error} />
					<button class="pb pb-fill" type="submit" disabled={busy || code.trim().length < 4}>{t('plat.epic.go')}</button>
				</form>
			{:else}
				<form class="form" onsubmit={(e) => (e.preventDefault(), link())}>
					<Field label={t('plat.ubi.email')} bind:value={email} type="email" autocomplete="username" />
					<Field label={t('plat.ubi.password')} bind:value={password} type="password" autocomplete="current-password" {error} />
					<button class="pb pb-fill" type="submit" disabled={busy || !email.trim() || !password}>{t('plat.epic.go')}</button>
				</form>
			{/if}
			<p class="section-foot">{t('plat.ubi.note')}</p>
		</div>

		{#if platforms.ubisoftAccounts?.length}
			<div class="section">
				<div class="section-head"><span class="caps">{t('plat.epic.accounts')}</span></div>
				<ul class="group">
					{#each platforms.ubisoftAccounts as a (a.id)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip">{a.display_name}</span>
									<span class="b t-foot t-2 clip" class:warn-text={a.state === 'signin'}>
										{a.state === 'signin' ? t('plat.epic.signin') : t('plat.epic.games', { n: a.games })}{!a.mine && a.user_name ? ` · ${t('plat.epic.of', { name: a.user_name })}` : ''}{a.synced_at ? ` · ${ago(a.synced_at)}` : ''}
									</span>
								</span>
								<button class="cell-pill" onclick={() => unlink(a.id, a.display_name)}>{t('plat.epic.unlink')}</button>
							</div>
						</li>
					{/each}
				</ul>
			</div>
		{/if}
	</div>
</Sheet>

<style>
	.body {
		padding: 2px 0 8px;
	}
	.section {
		margin-bottom: 24px;
	}
	.form {
		display: grid;
		gap: 12px;
		margin: 0 16px;
	}
</style>
