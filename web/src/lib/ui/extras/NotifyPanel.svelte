<script lang="ts">
	import { api, post, put } from '#lib/api.ts';
	import Segmented from '../Segmented.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { CHANNEL_NAMES, extras, KINDS, type NotifyState } from './extras.svelte.ts';
	import SecretCell, { secretOut } from './SecretCell.svelte';
	import SaveBar from '../SaveBar.svelte';

	let { active }: { active: boolean } = $props();

	// Admin: where notices go and which kinds.
	let st = $state<NotifyState | null>(null);
	let f = $state({
		ntfy: { enabled: false, server: '', topic: '', token: '', cleared: false },
		gotify: { enabled: false, server: '', token: '', cleared: false },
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
			gotify: { enabled: s.gotify.enabled, server: s.gotify.server, token: '', cleared: false },
			discord: { enabled: s.discord.enabled, webhook: '', cleared: false },
			telegram: { enabled: s.telegram.enabled, token: '', cleared: false, chat_id: s.telegram.chat_id },
			kinds: { ...s.kinds }
		};
		base = JSON.stringify(f);
		extras.notify = s;
	}

	$effect(() => {
		if (active) api<NotifyState>('/api/admin/notify').then(fill, ui.fail);
	});

	// the language the server writes notices (and Home Assistant names) in: applies at once, no save bar
	type Lang = 'de' | 'en';
	let lang = $state<Lang | null>(null);
	$effect(() => {
		if (active) api<{ current: Lang }>('/api/admin/language').then((l) => (lang = l.current), ui.fail);
	});
	async function setLang(v: Lang) {
		const before = lang;
		lang = v;
		try {
			lang = (await put<{ current: Lang }>('/api/admin/language', { language: v })).current;
		} catch (e) {
			lang = before;
			ui.fail(e);
		}
	}

	const dirty = $derived(!!st && JSON.stringify(f) !== base);

	const body = () => ({
		ntfy: { enabled: f.ntfy.enabled, server: f.ntfy.server, topic: f.ntfy.topic, token: secretOut(f.ntfy.token, f.ntfy.cleared) },
		gotify: { enabled: f.gotify.enabled, server: f.gotify.server, token: secretOut(f.gotify.token, f.gotify.cleared) },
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
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	function detailText(detail: string) {
		return detail === 'extras_gotify_response' ? t('err.extras_gotify_response') : detail;
	}

	type Channel = Exclude<keyof ReturnType<typeof body>, 'kinds'>;
	async function test(channel: Channel) {
		testing = channel;
		try {
			const r = await post<{ ok: boolean; status: number; detail: string | null }>('/api/admin/notify/test', { channel, form: { [channel]: body()[channel] } });
			if (r.ok) ui.say(t('extras.n.testOk', { channel: CHANNEL_NAMES[channel] }), 'bell');
			else ui.say(t('extras.n.testFail', { channel: CHANNEL_NAMES[channel], detail: detailText(r.detail ?? `HTTP ${r.status}`) }), 'alert', 'fault');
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
		if (s.last_attempt_failed && s.last_error_at)
			return { text: t('extras.n.failed', { ago: ago(s.last_error_at), detail: detailText(s.last_error ?? '') }), bad: true };
		return s.last_sent_at ? { text: t('extras.n.sent', { ago: ago(s.last_sent_at) }), bad: false } : null;
	}
</script>

{#snippet testCell(channel: Channel)}
	<button class="cell" onclick={() => test(channel)} disabled={testing !== null}>
		<span class="grow tintc">{testing === channel ? t('extras.n.testing') : t('extras.n.test')}</span>
	</button>
{/snippet}

{#snippet foot(channel: string, text: Key)}
	<p class="section-foot">{t(text)}</p>
	{@const line = statusLine(channel)}
	{#if line}<p class="section-foot" class:warn={line.bad}>{line.text}</p>{/if}
{/snippet}

	<div class="wrap">

		{#if st}
			<div class="section">
				<div class="section-head"><span class="caps">{t('extras.n.where')}</span></div>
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
					<div class="cell">
						<span class="logo gotify" aria-hidden="true">G</span>
						<span class="grow strong">Gotify</span>
						<Switch bind:checked={f.gotify.enabled} label="Gotify" />
					</div>
					{#if f.gotify.enabled}
						<label class="cell">
							<span class="lbl">{t('extras.n.server')}</span>
							<input class="in" bind:value={f.gotify.server} placeholder="https://gotify.example.com" inputmode="url" autocomplete="off" spellcheck="false" autocapitalize="off" />
						</label>
						<SecretCell label={t('extras.n.appToken')} mask={st.gotify.token} bind:value={f.gotify.token} bind:cleared={f.gotify.cleared} />
						{@render testCell('gotify')}
					{/if}
					<div class="cell">
						<span class="logo discord" aria-hidden="true">D</span>
						<span class="grow strong">Discord</span>
						<Switch bind:checked={f.discord.enabled} label="Discord" />
					</div>
					{#if f.discord.enabled}
						<SecretCell label={t('extras.n.webhook')} mask={st.discord.webhook} bind:value={f.discord.webhook} bind:cleared={f.discord.cleared} placeholder="https://discord.com/api/webhooks/…" />
						{@render testCell('discord')}
					{/if}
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
				{#if f.ntfy.enabled}{@render foot('ntfy', 'extras.n.ntfyFoot')}{/if}
				{#if f.gotify.enabled}{@render foot('gotify', 'extras.n.gotifyFoot')}{/if}
				{#if f.discord.enabled}{@render foot('discord', 'extras.n.discordFoot')}{/if}
				{#if f.telegram.enabled}{@render foot('telegram', 'extras.n.telegramFoot')}{/if}
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('extras.n.kinds')}</span></div>
				<ul class="group">
					{#each KINDS as k (k)}
						<li>
							<div class="cell kind">
								<span class="grow" title={t(`extras.kind.${k}Hint` as Key)}>{t(`extras.kind.${k}` as Key)}</span>
								<Switch bind:checked={f.kinds[k]} label={t(`extras.kind.${k}` as Key)} />
							</div>
						</li>
					{/each}
				</ul>
				{#if st.suppressed > 0}<p class="section-foot">{t('extras.n.suppressed', { n: st.suppressed })}</p>{/if}
			</div>

			{#if lang}
				<div class="section">
					<div class="section-head"><span class="caps">{t('extras.n.lang')}</span></div>
					<div class="group pad">
						<Segmented
							bind:value={() => lang!, setLang}
							label={t('extras.n.lang')}
							options={[
								{ value: 'de', label: 'Deutsch' },
								{ value: 'en', label: 'English' }
							]}
						/>
					</div>
					<p class="section-foot">{t('extras.n.langFoot')}</p>
				</div>
			{/if}
		{/if}
	</div>

<SaveBar {dirty} {busy} onsave={save} onreset={() => st && fill(st)} />

<style>
	/* the sections flow straight into the settings page's columns */
	.wrap {
		display: contents;
	}
	.strong {
		font-weight: 500;
	}
	.pad {
		padding: 10px;
	}
	.logo {
		display: grid;
		place-items: center;
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 10px;
		color: #fff;
		font-weight: 600;
		font-size: 0.95rem;
		box-shadow: inset 0 1px 0 rgb(255 255 255 / 0.3);
	}
	.ntfy {
		background: #338574;
	}
	.gotify {
		background: #1565c0;
	}
	.discord {
		background: #5865f2;
	}
	.telegram {
		background: #2aabee;
	}
</style>
