<script lang="ts">
	import { untrack } from 'svelte';
	import { del, post, put } from '#lib/api.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from './Glyph.svelte';
	import Sheet from './Sheet.svelte';
	import SheetBar from './SheetBar.svelte';
	import Switch from './Switch.svelte';
	import { t } from './i18n.svelte.ts';
	import { ago, copyText, ui, userHue } from './ui.svelte.ts';
	import { users } from './users.svelte.ts';

	// Create or manage one user (admins only). The server makes up the start password; it is shown
	// once, and the person has to replace it when they first sign in.
	const slug = (s: string) =>
		s
			.toLocaleLowerCase('de')
			.normalize('NFD')
			.replace(/\p{M}/gu, '')
			.replace(/ß/g, 'ss')
			.replace(/[^a-z0-9]+/g, '.')
			.replace(/^\.+|\.+$/g, '')
			.slice(0, 32);

	const editing = $derived(ui.userEditing);
	const user = $derived(editing ? users.list.find((u) => u.id === editing) : undefined);
	const isNew = $derived(editing === 0);
	const isMe = $derived(!!user && user.id === app.user?.id);

	let name = $state('');
	let username = $state('');
	let userTouched = $state(false);
	let admin = $state(false);
	/** a start password the server just made (new user or reset) */
	let startPw = $state<string | null>(null);
	let busy = $state(false);
	let tried = $state(false);
	let loadedFor: number | null = null;

	// closed: what was still being typed is kept, and the next opening starts from the stored
	// values again, even for the same person
	$effect(() => {
		if (ui.userOpen) return;
		untrack(() => {
			if (loadedFor) saveEdit();
		});
		loadedFor = null;
	});
	$effect(() => {
		if (!ui.userOpen || editing === null || loadedFor === editing) return;
		loadedFor = editing;
		name = user?.display_name ?? '';
		username = user?.username ?? '';
		userTouched = !!user;
		admin = user?.is_admin ?? false;
		startPw = null;
		tried = false;
	});
	$effect(() => {
		if (!userTouched && isNew && !startPw) username = slug(name);
	});

	const lastAdmin = $derived(!!user?.is_admin && users.list.filter((u) => u.is_admin).length === 1);
	const nameErr = $derived(name.trim() ? '' : t('users.err.name'));
	const userErr = $derived(
		!username
			? t('users.err.userMissing')
			: !/^[A-Za-z0-9._-]{2,32}$/.test(username)
				? t('users.err.userChars')
				: users.list.some((u) => u.username.toLowerCase() === username.toLowerCase() && u.id !== user?.id)
					? t('users.err.userTaken', { username })
					: ''
	);
	const valid = $derived(!nameErr && !userErr);
	const dirty = $derived(!user || name.trim() !== user.display_name || username !== user.username || admin !== user.is_admin);

	/** a new person: created with "Anlegen" (the start password comes back once) */
	async function create() {
		tried = true;
		if (!valid || busy) return;
		if (startPw) return done(); // created already, this is "Done"
		busy = true;
		try {
			const r = await post<{ id: number; password: string }>('/api/admin/users', { display_name: name.trim(), username, is_admin: admin });
			startPw = r.password;
			await users.load();
			ui.say(t('users.created', { name: name.trim() }), 'users');
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	/** someone who exists: every change is kept as it is made (a field when it is left, Admin at once) */
	async function saveEdit() {
		const u = user;
		if (!app.user || !u || isNew || busy || !dirty) return;
		tried = true;
		if (!valid) {
			admin = u.is_admin;
			return;
		}
		busy = true;
		try {
			if (name.trim() !== u.display_name || username !== u.username) await put(`/api/admin/users/${u.id}`, { display_name: name.trim(), username });
			if (admin !== u.is_admin && !lastAdmin && !isMe) await put(`/api/admin/users/${u.id}/admin`, { is_admin: admin });
			await users.load();
			if (isMe && app.user) {
				const fresh = users.list.find((x) => x.id === u.id);
				app.user = { ...app.user, display_name: fresh?.display_name ?? name.trim(), username: fresh?.username ?? username };
			}
			ui.say(t('toast.saved'));
		} catch (e) {
			ui.fail(e);
			name = u.display_name;
			username = u.username;
			admin = u.is_admin;
		} finally {
			busy = false;
		}
	}
	const leave = (e: KeyboardEvent) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur();
	function reset() {
		if (!user || isMe) return;
		const u = user;
		ui.ask = {
			title: t('users.resetQ', { name: u.display_name }),
			message: t('users.resetMsg', { name: u.display_name }),
			label: t('users.resetPw'),
			run: async () => {
				try {
					const r = await post<{ password: string }>(`/api/admin/users/${u.id}/password`);
					startPw = r.password;
					await users.load();
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}
	function remove() {
		if (!user || isMe) return;
		const u = user;
		ui.ask = {
			title: t('users.deleteQ', { name: u.display_name }),
			message: t('users.deleteMsg', { name: u.display_name }),
			label: t('users.delete'),
			run: async () => {
				try {
					await del(`/api/admin/users/${u.id}`);
					await users.load();
					ui.userOpen = false;
					ui.say(t('users.deleted', { name: u.display_name }), 'trash');
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}
	const done = () => void (ui.userOpen = false);
	const confirm = $derived(
		isNew ? (startPw ? { label: t('common.done'), run: done } : { label: t('users.createShort'), run: create, disabled: !valid || busy }) : undefined
	);
</script>

<Sheet bind:open={ui.userOpen} label={isNew ? t('users.create') : t('users.one')} onclosed={() => ((loadedFor = null), (ui.userEditing = null))}>
	{#snippet header()}
		<SheetBar title={isNew ? t('users.create') : (user?.display_name ?? t('users.one'))} {confirm} />
	{/snippet}
	<div class="wrap">
		<div class="me">
			<span class="av uav" style:--uh={userHue(user?.id ?? (username || 'new'))}>{(name.trim() || '?').charAt(0).toUpperCase()}</span>
			<p class="t-sub t-2">
				{#if user}{user.must_change_password ? t('users.neverSignedIn') : t('users.seen', { ago: ago(user.last_seen_at) })}
				{:else}{t('users.startPwBefore')}{/if}
			</p>
		</div>

		{#if startPw}
			<div class="section">
				<div class="section-head"><span class="caps">{t('users.startPw')}</span></div>
				<div class="group">
					<div class="cell">
						<code class="grow pw mono">{startPw}</code>
						<button class="gbtn round glass lq" onclick={() => copyText(startPw!)} aria-label={t('users.copyPw')}><Glyph name="copy" size={18} weight={2.2} /></button>
					</div>
				</div>
				<p class="section-foot">{t('users.startPwHint', { name: name.trim() })}</p>
			</div>
		{/if}

		{#if !(isNew && startPw)}
			<div class="section">
				<div class="group">
					<label class="cell">
						<span class="lbl">{t('users.name')}</span>
						<input class="in" bind:value={name} onblur={saveEdit} onkeydown={leave} placeholder={t('users.namePh')} maxlength="60" autocomplete="off" />
					</label>
					<label class="cell">
						<span class="lbl">{t('users.username')}</span>
						<span class="at">@</span>
						<input class="in" bind:value={username} oninput={() => (userTouched = true)} onblur={saveEdit} onkeydown={leave} maxlength="32" autocapitalize="off" autocomplete="off" spellcheck="false" />
					</label>
				</div>
				{#if (tried || name) && nameErr}<p class="section-foot warn">{nameErr}</p>{/if}
				{#if username && userErr}<p class="section-foot warn">{userErr}</p>{:else if !nameErr}<p class="section-foot">{t('users.usernameHint', { name: name.trim() })}</p>{/if}
			</div>

			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="grow">{t('users.admin')}</span>
						{#if lastAdmin || isMe}
							<span class="value">{admin ? t('common.yes') : t('common.no')}</span>
						{:else}
							<Switch
								bind:checked={
									() => admin,
									(v) => {
										if (!app.user || busy) return;
										tried = true;
										if (!valid) return;
										admin = v;
										saveEdit();
									}
								}
								label={t('users.admin')}
							/>
						{/if}
					</div>
				</div>
				<p class="section-foot">{lastAdmin ? t('users.lastAdmin') : isMe ? t('users.adminSelf') : t('users.adminHint')}</p>
			</div>
		{/if}

		{#if user && !isMe}
			<div class="section">
				<div class="group">
					<button class="cell" onclick={reset}><span class="grow">{t('users.resetPw')}</span></button>
				</div>
				<p class="section-foot">{t('users.resetHint')}</p>
			</div>
			<div class="section">
				<div class="group">
					<button class="cell center" onclick={remove}><span class="grow danger">{t('users.delete')}</span></button>
				</div>
			</div>
		{:else if isMe}
			<p class="section-foot pre">{t('users.resetSelf')}</p>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 8px;
	}
	/* under the large title: who it is, at a glance */
	.me {
		display: flex;
		align-items: center;
		gap: 12px;
		margin: -8px 16px 24px;
	}
	.av {
		display: grid;
		place-items: center;
		flex: none;
		width: 44px;
		height: 44px;
		border-radius: 50%;
		font-size: 1.2rem;
		font-weight: 600;
	}
	.at {
		color: var(--label-2);
		margin-right: -10px;
	}
	.pw {
		padding: 0;
		border: 0;
		background: none;
		font-size: var(--f-body);
		user-select: all;
	}
	.pre {
		margin: 0 16px;
	}
</style>
