<script lang="ts">
	import { api, post, put } from '#lib/api.ts';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { CHANNEL_NAMES, extras, KINDS, type NotifyState } from './extras.svelte.ts';
	import SecretCell, { secretOut } from './SecretCell.svelte';

	// Admin: where notices go (ntfy, Discord, Telegram, several at once) and which kinds.
	let st = $state<NotifyState | null>(null);
	let f = $state({
		ntfy: { enabled: false, server: '', topic: '', token: '', cleared: false },
		discord: { enabled: false, webhook: '', cleared: false },
		telegram: { enabled: false, token: '', cleared: false, chat_id: '' },
		kinds: {} as Record<string, boolean>
	});
	let base = $state('');
	let busy = $state(false);
	let testing = $state<string | null>(null);

	function fill(s: NotifyState) {
		st = s;
		f = {
			ntfy: { enabled: s.ntfy.enabled, server: s.ntfy.server, topic: s.ntfy.topic, token: '', cleared: false },
			discord: { enabled: s.discord.enabled, webhook: '', cleared: false },
			telegram: { enabled: s.telegram.enabled, token: '', cleared: false, chat_id: s.telegram.chat_id },
			kinds: { ...s.kinds }
		};
		base = JSON.stringify(f);
		extras.notify = s;
	}

	$effect(() => {
		if (extras.notifyOpen) api<NotifyState>('/api/admin/notify').then(fill, ui.fail);
	});

	const dirty = $derived(!!st && JSON.stringify(f) !== base);

	const body = () => ({
		ntfy: { enabled: f.ntfy.enabled, server: f.ntfy.server, topic: f.ntfy.topic, token: secretOut(f.ntfy.token, f.ntfy.cleared) },
		discord: { enabled: f.discord.enabled, webhook: secretOut(f.discord.webhook, f.discord.cleared) },
		telegram: { enabled: f.telegram.enabled, token: secretOut(f.telegram.token, f.telegram.cleared), chat_id: f.telegram.chat_id },
		kinds: f.kinds
	});

	async function save() {
		if (busy) return;
		busy = true;
		try {
			fill(await put<NotifyState>('/api/admin/notify', body()));
			ui.say(t('toast.saved'));
			extras.notifyOpen = false;
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	async function test(channel: string) {
		testing = channel;
		try {
			const r = await post<{ ok: boolean; status: number; detail: string | null }>('/api/admin/notify/test', { channel, form: body() });
			if (r.ok) ui.say(t('extras.n.testOk', { channel: CHANNEL_NAMES[channel] }), 'bell');
			else ui.say(t('extras.n.testFail', { channel: CHANNEL_NAMES[channel], detail: r.detail ?? `HTTP ${r.status}` }), 'alert', 'fault');
			st = await api<NotifyState>('/api/admin/notify');
		} catch (e) {
			ui.fail(e);
		} finally {
			testing = null;
		}
	}

	/** the last delivery on a channel: when it worked, or why it didn't */
	function statusLine(channel: string): { text: string; bad: boolean } | null {
		const s = st?.status[channel];
		if (!s) return null;
		if (s.last_error_at && (!s.last_sent_at || s.last_error_at > s.last_sent_at))
			return { text: t('extras.n.failed', { ago: ago(s.last_error_at), detail: s.last_error ?? '' }), bad: true };
		return s.last_sent_at ? { text: t('extras.n.sent', { ago: ago(s.last_sent_at) }), bad: false } : null;
	}
</script>

{#snippet testCell(channel: string)}
	<button class="cell" onclick={() => test(channel)} disabled={testing !== null}>
		<span class="grow tintc">{testing === channel ? t('extras.n.testing') : t('extras.n.test')}</span>
	</button>
{/snippet}

{#snippet foot(channel: string, text: Key)}
	<p class="section-foot">{t(text)}</p>
	{@const line = statusLine(channel)}
	{#if line}<p class="section-foot" class:warn={line.bad}>{line.text}</p>{/if}
{/snippet}

<Sheet bind:open={extras.notifyOpen} label={t('extras.notify')}>
	{#snippet header()}
		<SheetBar
			title={t('extras.notify')}
			leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (extras.notifyOpen = false) }}
			confirm={{ label: t('common.save'), run: save, disabled: !dirty || busy }}
		/>
	{/snippet}
	<div class="wrap">
		<p class="intro t-sub t-2">{t('extras.n.intro')}</p>

		{#if st}
			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="logo ntfy" aria-hidden="true">n</span>
						<span class="grow strong">ntfy</span>
						<Switch bind:checked={f.ntfy.enabled} label="ntfy" />
					</div>
					{#if f.ntfy.enabled}
						<label class="cell">
							<span class="lbl">{t('extras.n.server')}</span>
							<input class="in" bind:value={f.ntfy.server} placeholder="https://ntfy.sh" inputmode="url" autocomplete="off" spellcheck="false" autocapitalize="off" />
						</label>
						<label class="cell">
							<span class="lbl">{t('extras.n.topic')}</span>
							<input class="in mono" bind:value={f.ntfy.topic} placeholder="gamestash-…" autocomplete="off" spellcheck="false" autocapitalize="off" maxlength="64" />
						</label>
						<SecretCell label={t('extras.n.token')} mask={st.ntfy.token} bind:value={f.ntfy.token} bind:cleared={f.ntfy.cleared} placeholder={t('extras.optional')} />
						{@render testCell('ntfy')}
					{/if}
				</div>
				{#if f.ntfy.enabled}{@render foot('ntfy', 'extras.n.ntfyFoot')}{/if}
			</div>

			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="logo discord" aria-hidden="true">D</span>
						<span class="grow strong">Discord</span>
						<Switch bind:checked={f.discord.enabled} label="Discord" />
					</div>
					{#if f.discord.enabled}
						<SecretCell label={t('extras.n.webhook')} mask={st.discord.webhook} bind:value={f.discord.webhook} bind:cleared={f.discord.cleared} placeholder="https://discord.com/api/webhooks/…" />
						{@render testCell('discord')}
					{/if}
				</div>
				{#if f.discord.enabled}{@render foot('discord', 'extras.n.discordFoot')}{/if}
			</div>

			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="logo telegram" aria-hidden="true">T</span>
						<span class="grow strong">Telegram</span>
						<Switch bind:checked={f.telegram.enabled} label="Telegram" />
					</div>
					{#if f.telegram.enabled}
						<SecretCell label={t('extras.n.bot')} mask={st.telegram.token} bind:value={f.telegram.token} bind:cleared={f.telegram.cleared} placeholder="123456:ABC…" />
						<label class="cell">
							<span class="lbl">{t('extras.n.chat')}</span>
							<input class="in mono" bind:value={f.telegram.chat_id} placeholder="-1001234567890" autocomplete="off" spellcheck="false" autocapitalize="off" />
						</label>
						{@render testCell('telegram')}
					{/if}
				</div>
				{#if f.telegram.enabled}{@render foot('telegram', 'extras.n.telegramFoot')}{/if}
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('extras.n.kinds')}</span></div>
				<ul class="group">
					{#each KINDS as k (k)}
						<li>
							<div class="cell kind">
								<span class="grow">
									<span class="b">{t(`extras.kind.${k}` as Key)}</span>
									<span class="b t-foot t-2">{t(`extras.kind.${k}Hint` as Key)}</span>
								</span>
								<Switch bind:checked={f.kinds[k]} label={t(`extras.kind.${k}` as Key)} />
							</div>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('extras.n.kindsFoot')}</p>
				{#if st.suppressed > 0}<p class="section-foot">{t('extras.n.suppressed', { n: st.suppressed })}</p>{/if}
			</div>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.intro {
		margin: 0 22px 22px;
		line-height: 1.4;
	}
	.strong {
		font-weight: 600;
	}
	.logo {
		display: grid;
		place-items: center;
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 10px;
		color: #fff;
		font-weight: 700;
		font-size: 0.95rem;
		box-shadow: inset 0 1px 0 rgb(255 255 255 / 0.3);
	}
	.ntfy {
		background: #338574;
	}
	.discord {
		background: #5865f2;
	}
	.telegram {
		background: #2aabee;
	}
	.kind {
		padding-top: 10px;
		padding-bottom: 10px;
	}
</style>
