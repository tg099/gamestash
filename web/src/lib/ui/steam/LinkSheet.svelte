<script lang="ts">
	import { api, del, post } from '#lib/api.ts';
	import Field from '../Field.svelte';
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { errorText, t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { steam } from './steam.svelte.ts';

	// Linking a Steam account: QR code for the Steam app (preferred), or name, password and a Steam
	// Guard code. The server talks to Steam; this sheet shows what it is waiting for.
	type View = { state: 'starting' | 'qr' | 'waiting' | 'confirm' | 'code' | 'done' | 'failed'; url: string | null; qr: string[] | null; email: string | null; code_wrong: boolean; error: string | null; account_id: number | null };

	let how = $state<'qr' | 'password'>('qr');
	let v = $state<View | null>(null);
	let busy = $state(false);
	let username = $state('');
	let password = $state('');
	let code = $state('');
	let timer = 0;

	const path = $derived.by(() => {
		const rows = v?.qr;
		if (!rows) return '';
		let d = '';
		rows.forEach((r, y) => {
			for (let x = 0; x < r.length; x++) if (r[x] === '1') d += `M${x} ${y}h1v1h-1z`;
		});
		return d;
	});

	$effect(() => {
		if (!steam.linkOpen) return;
		how = 'qr';
		v = null;
		username = password = code = '';
		return () => clearInterval(timer);
	});

	// a sign-in that was started before the sheet closed or the way was switched: its answers are no
	// longer wanted, and nothing may start polling for it
	let round = 0;
	const finished = (r: View) => r.state === 'done' || r.state === 'failed';

	function poll() {
		clearInterval(timer);
		const mine = round;
		timer = window.setInterval(async () => {
			try {
				const r = await api<View | null>('/api/steam/login');
				if (mine !== round) return;
				if (!r) {
					apply({ state: 'failed', url: null, qr: null, email: null, code_wrong: false, error: 'steam_login_expired', account_id: null });
					return;
				}
				apply(r);
			} catch {
				/* next round */
			}
		}, 1500);
	}

	function apply(r: View) {
		v = r;
		if (r.state === 'done') {
			clearInterval(timer);
			ui.say(t('steam.link.done'));
			steam.linkOpen = false;
			steam.loadAccounts();
			setTimeout(() => steam.load(), 1500);
		} else if (r.state === 'failed') clearInterval(timer);
	}

	async function startQr() {
		const mine = round;
		v = null;
		busy = true;
		try {
			const r = await post<View>('/api/steam/login/qr');
			if (mine !== round || !steam.linkOpen) return;
			apply(r);
			if (!finished(r)) poll();
		} catch (e) {
			ui.fail(e);
		} finally {
			if (mine === round) busy = false;
		}
	}

	async function signIn() {
		const mine = round;
		busy = true;
		try {
			const r = await post<View>('/api/steam/login/password', { username, password });
			password = '';
			if (mine !== round || !steam.linkOpen) return;
			apply(r);
			if (!finished(r)) poll();
		} catch (e) {
			ui.fail(e);
		} finally {
			if (mine === round) busy = false;
		}
	}

	async function sendCode() {
		const mine = round;
		busy = true;
		try {
			const r = await post<View>('/api/steam/login/code', { code });
			code = '';
			if (mine === round && steam.linkOpen) apply(r);
		} catch (e) {
			ui.fail(e);
		} finally {
			if (mine === round) busy = false;
		}
	}

	$effect(() => {
		if (!steam.linkOpen) return;
		const h = how;
		round++;
		clearInterval(timer);
		v = null;
		if (h === 'qr') startQr();
		else del('/api/steam/login').catch(() => {});
	});

	function closed() {
		round++;
		clearInterval(timer);
		if (v?.state !== 'done') del('/api/steam/login').catch(() => {});
	}

	const waitingForCode = $derived(v?.state === 'code' || v?.state === 'confirm');
</script>

<Sheet bind:open={steam.linkOpen} label={t('steam.link.title')} onclosed={closed}>
	{#snippet header()}
		<SheetBar title={t('steam.link.title')} />
	{/snippet}
	<div class="link">
		{#if !waitingForCode}
			<div class="section">
				<Segmented bind:value={how} label={t('steam.link.how')} options={[{ value: 'qr', label: t('steam.link.qr') }, { value: 'password', label: t('steam.link.password') }]} />
			</div>
		{/if}

		{#if v?.state === 'failed'}
			<div class="section">
				<div class="group pad fail" role="alert">
					<p class="strong">{t('steam.link.failed')}</p>
					<p class="t-sub t-2">{errorText(v.error ?? undefined)}</p>
				</div>
				<div class="row"><button class="pb pb-gray" onclick={() => (how === 'qr' ? startQr() : (v = null))}>{t('steam.link.again')}</button></div>
			</div>
		{:else if v?.state === 'waiting' || v?.state === 'starting'}
			<div class="section">
				<div class="group pad wait" role="status" aria-live="polite">
					<span class="spinner" aria-hidden="true"></span>
					<p class="strong">{t('steam.link.signingIn')}</p>
				</div>
			</div>
		{:else if how === 'qr'}
			{#if v === null && !busy}
				<div class="section">
					<div class="row"><button class="pb pb-gray" onclick={startQr}>{t('steam.link.again')}</button></div>
				</div>
			{:else}
				<div class="section qr-wrap">
					<div class="qr" aria-busy={!path}>
						{#if path && v?.qr}
							<svg viewBox="0 0 {v.qr.length} {v.qr.length}" shape-rendering="crispEdges" role="img" aria-label={t('steam.link.qrLabel')}>
								<path d={path} fill="#000" />
							</svg>
						{:else}
							<span class="spinner" aria-hidden="true"></span>
						{/if}
					</div>
					<ol class="steps t-sub">
						<li>{t('steam.link.qr1')}</li>
						<li>{t('steam.link.qr2')}</li>
						<li>{t('steam.link.qr3')}</li>
					</ol>
				</div>
			{/if}
		{:else if waitingForCode}
			<div class="section">
				<div class="group pad">
					<p class="strong">{v?.state === 'confirm' ? t('steam.link.confirm') : v?.email ? t('steam.link.codeMail', { domain: v.email }) : t('steam.link.codeApp')}</p>
					<p class="t-sub t-2">{v?.state === 'confirm' ? t('steam.link.confirmText') : t('steam.link.codeText')}</p>
				</div>
			</div>
			<form class="section form" onsubmit={(e) => (e.preventDefault(), sendCode())}>
				<Field label={t('steam.link.code')} bind:value={code} autocomplete="one-time-code" mono error={v?.code_wrong ? t('steam.link.codeWrong') : ''} />
				<button class="pb pb-fill" type="submit" disabled={busy || code.trim().length < 5}>{t('steam.link.send')}</button>
			</form>
		{:else}
			<form class="section form" onsubmit={(e) => (e.preventDefault(), signIn())}>
				<Field label={t('steam.link.user')} bind:value={username} autocomplete="username" />
				<Field label={t('auth.password')} type="password" bind:value={password} autocomplete="current-password" />
				<button class="pb pb-fill" type="submit" disabled={busy || !username.trim() || !password}>{busy ? t('steam.link.signingIn') : t('auth.signin')}</button>
			</form>
		{/if}
		<p class="section-foot note">{t('steam.link.privacy')}</p>
	</div>
</Sheet>

<style>
	.link {
		padding: 6px 0 8px;
	}
	.section {
		margin-bottom: 20px;
	}
	.pad {
		display: grid;
		gap: 6px;
		padding: 16px 20px;
	}
	.wait {
		display: flex;
		align-items: center;
		gap: 12px;
	}
	.wait .spinner {
		width: 20px;
		height: 20px;
		border-color: var(--fill-2);
		border-top-color: var(--label-2);
	}
	.strong {
		font-weight: 500;
	}
	.fail .strong {
		color: var(--red-text);
	}
	.row {
		display: flex;
		justify-content: center;
		margin-top: 16px;
	}
	.qr-wrap {
		display: grid;
		justify-items: center;
		gap: 20px;
	}
	/* always dark on white: phone cameras read that best, in dark mode too */
	.qr {
		display: grid;
		place-items: center;
		width: min(260px, 70vw);
		aspect-ratio: 1;
		padding: 10px;
		border-radius: 22px;
		background: #fff;
		box-shadow: var(--group-shadow), inset 0 0 0 0.5px var(--rim-edge);
	}
	.qr svg {
		width: 100%;
		height: 100%;
	}
	.spinner {
		width: 28px;
		height: 28px;
		border: 3px solid rgb(0 0 0 / 0.12);
		border-top-color: rgb(0 0 0 / 0.55);
		border-radius: 50%;
		animation: spin 0.9s linear infinite;
	}
	@keyframes spin {
		to {
			transform: rotate(360deg);
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.spinner {
			animation: none;
		}
	}
	.steps {
		display: grid;
		gap: 8px;
		max-width: 400px;
		margin: 0;
		padding: 0 20px 0 40px;
		line-height: 1.4;
	}
	.form {
		display: grid;
		gap: 12px;
	}
	.form .pb {
		justify-self: stretch;
	}
	.note {
		margin: 0 16px;
	}
</style>
