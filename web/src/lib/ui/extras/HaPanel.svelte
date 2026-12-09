<script lang="ts">
	import { api, put } from '#lib/api.ts';
	import { num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { extras, type HaState } from './extras.svelte.ts';
	import SecretCell, { secretOut } from './SecretCell.svelte';
	import SaveBar from '../SaveBar.svelte';

	let { active }: { active: boolean } = $props();

	// Admin: Gamestash as a device in Home Assistant, over MQTT with discovery.
	let st = $state<HaState | null>(null);
	let f = $state({ enabled: false, host: '', port: '1883', tls: false, user: '', password: '', cleared: false, prefix: 'homeassistant' });
	let base = $state('');
	let busy = $state(false);
	let showEntities = $state(false);

	function fill(s: HaState) {
		st = s;
		f = { enabled: s.enabled, host: s.host, port: String(s.port), tls: s.tls, user: s.user ?? '', password: '', cleared: false, prefix: s.prefix };
		base = JSON.stringify(f);
		extras.ha = s;
	}

	// while open, the connection state follows along
	$effect(() => {
		if (!active) return;
		api<HaState>('/api/admin/homeassistant').then(fill, ui.fail);
		const timer = setInterval(async () => {
			try {
				const s = await api<HaState>('/api/admin/homeassistant');
				if (st) st.status = s.status;
				extras.ha = s;
			} catch {
				/* next time */
			}
		}, 3000);
		return () => clearInterval(timer);
	});

	const dirty = $derived(!!st && JSON.stringify(f) !== base);

	// TLS usually means 8883: follow along while the port is still a default
	function tls(on: boolean) {
		if (on && f.port === '1883') f.port = '8883';
		if (!on && f.port === '8883') f.port = '1883';
	}

	async function save() {
		if (busy) return;
		busy = true;
		try {
			fill(
				await put<HaState>('/api/admin/homeassistant', {
					enabled: f.enabled,
					host: f.host,
					port: Number.isInteger(Number(f.port)) ? Number(f.port) : 0,
					tls: f.tls,
					user: f.user,
					password: secretOut(f.password, f.cleared),
					prefix: f.prefix
				})
			);
			ui.say(t('toast.saved'));
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	const status = $derived(st?.status);
	const broker = $derived(st ? `${st.host}:${st.port}` : '');
</script>

	<div class="wrap">
		{#if st && status}
			<!-- switched off, the switch below says it all -->
			{#if status.status !== 'off'}
			<div class="section">
				<div class="state group" data-s={status.status} role="status">
					<span class="dot" aria-hidden="true"></span>
					<span class="grow">
						<span class="b strong">{t(`extras.h.status.${status.status}` as Key)}</span>
						<span class="b t-foot t-2">
							{#if status.status === 'connected'}
								{t('extras.h.status.connectedText', { broker, since: ago(status.since), n: num(status.messages) })}
							{:else if status.status === 'error'}
								{t(`extras.h.err.${status.error ?? 'other'}` as Key)} {t('extras.h.retry')}
							{:else}
								{broker}
							{/if}
						</span>
						{#if status.status === 'error' && status.detail}<span class="b t-foot t-2 mono detail">{status.detail}</span>{/if}
					</span>
				</div>
			</div>
			{/if}


			<div class="section">
				<div class="section-head"><span class="caps">{t('extras.h.conn')}</span></div>
				<div class="group">
					<div class="cell">
						<span class="grow">{t('extras.h.on')}</span>
						<Switch bind:checked={f.enabled} label={t('extras.h.on')} />
					</div>
					{#if f.enabled}
					<label class="cell">
						<span class="lbl">{t('extras.h.broker')}</span>
						<input class="in" bind:value={f.host} placeholder={t('extras.h.brokerPh')} autocomplete="off" spellcheck="false" autocapitalize="off" />
					</label>
					<label class="cell">
						<span class="lbl">{t('extras.h.port')}</span>
						<input class="in" bind:value={f.port} inputmode="numeric" maxlength="5" autocomplete="off" />
					</label>
					<div class="cell">
						<span class="grow">{t('extras.h.tls')}</span>
						<Switch bind:checked={f.tls} label={t('extras.h.tls')} onchange={tls} />
					</div>
					<label class="cell">
						<span class="lbl">{t('extras.h.user')}</span>
						<input class="in" bind:value={f.user} placeholder={t('extras.optional')} autocomplete="off" spellcheck="false" autocapitalize="off" />
					</label>
					<SecretCell label={t('extras.h.password')} mask={st.password} bind:value={f.password} bind:cleared={f.cleared} placeholder={t('extras.optional')} />
					<label class="cell" title={t('extras.h.prefixFoot')}>
						<span class="lbl">{t('extras.h.prefix')}</span>
						<input class="in mono" bind:value={f.prefix} autocomplete="off" spellcheck="false" autocapitalize="off" />
					</label>
					{/if}
				</div>
				{#if f.enabled}<p class="section-foot">{t('extras.h.connFoot')}</p>{/if}
			</div>

			<div class="section">
				<ul class="group">
					<li>
						<button class="cell" onclick={() => (showEntities = !showEntities)} aria-expanded={showEntities}>
							<span class="grow">{t('extras.h.entitiesN', { n: st.entities.length })}</span>
							<span class="chev turn" class:open={showEntities}><Glyph name="chevronDown" size={18} weight={2.4} /></span>
						</button>
					</li>
					{#if showEntities}
						{#each st.entities as e (e.id)}
							<li>
								<div class="cell ent">
									<span class="grow">
										<span class="b">{e.name}</span>
										<span class="b t-foot t-2 mono clip">{e.id}</span>
									</span>
								</div>
							</li>
						{/each}
					{/if}
				</ul>
			</div>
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
	.state {
		display: flex;
		align-items: flex-start;
		gap: 12px;
		padding: 16px 16px;
	}
	.dot {
		flex: none;
		width: 12px;
		height: 12px;
		margin-top: 4px;
		border-radius: 50%;
		background: var(--label-3);
	}
	[data-s='connected'] .dot {
		background: var(--green);
		box-shadow: 0 0 0 4px color-mix(in srgb, var(--green) 20%, transparent);
	}
	[data-s='connecting'] .dot {
		background: var(--orange);
	}
	[data-s='error'] .dot {
		background: var(--red);
		box-shadow: 0 0 0 4px color-mix(in srgb, var(--red) 18%, transparent);
	}
	.detail {
		margin-top: 4px;
		font-size: var(--f-cap);
		overflow-wrap: anywhere;
	}
	.ent {
		min-height: 48px;
		padding-top: 8px;
		padding-bottom: 8px;
	}
	.turn :global(.glyph) {
		transition: transform 200ms var(--ease);
	}
	.turn.open :global(.glyph) {
		transform: rotate(180deg);
	}
</style>
