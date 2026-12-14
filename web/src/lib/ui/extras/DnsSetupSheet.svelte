<script lang="ts">
	import { about } from '#lib/about.svelte.ts';
	import { api, post, put } from '#lib/api.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, copyText, ui } from '../ui.svelte.ts';
	import DnsPanel from './DnsPanel.svelte';
	import SecretCell, { secretOut } from './SecretCell.svelte';
	import { DNS_AUTO, DNS_KINDS, extras, type ApplyResult, type DnsDetected, type DnsSetup } from './extras.svelte.ts';

	// Admin: "how do the game downloads get to Gamestash?" Pick the DNS server, let Gamestash write the
	// entries itself (Technitium, AdGuard Home) or copy them, or switch on Gamestash's own DNS.
	let setup = $state<DnsSetup | null>(null);
	let kind = $state('');
	let ip = $state('');
	let detected = $state<(DnsDetected & { server: string }) | null>(null);
	let detecting = $state(false);
	let acc = $state({ url: '', user: '', secret: '', cleared: false, failover: true });
	let applying = $state(false);
	let removing = $state(false);
	let panelRefresh = $state(0);
	let result = $state<ApplyResult | null>(null);
	let fwd = $state('');
	let ownBusy = $state(false);

	const open = $derived(extras.dnsSetupOpen);

	function fillAccess(k: string, s: DnsSetup) {
		const a = s.access;
		acc = {
			url: k === 'technitium' ? a.technitium_url : k === 'adguard' ? a.adguard_url : '',
			user: k === 'adguard' ? a.adguard_user || 'admin' : '',
			secret: '',
			cleared: false,
			failover: s.apply.kind === 'technitium' ? s.apply.failover : true
		};
		// what detection found, where nothing was entered yet
		if (!acc.url && detected) acc.url = (k === 'technitium' ? detected.technitium_url : k === 'adguard' ? detected.adguard_url : null) ?? '';
	}

	async function load() {
		try {
			const s = await api<DnsSetup>('/api/admin/dns-setup');
			setup = s;
			kind = s.kind;
			ip = s.gamestash_ip;
			fwd = s.server_forwarders;
			extras.dnsKind = s.kind;
			fillAccess(s.kind, s);
			if (!s.kind && !detected) detect();
		} catch (e) {
			ui.fail(e);
		}
	}

	$effect(() => {
		if (open) {
			result = null;
			load();
		}
	});

	// Gamestash's own DNS: its numbers move while the page is open
	$effect(() => {
		if (!open || kind !== 'gamestash') return;
		const id = setInterval(async () => {
			try {
				if (setup) setup = await api<DnsSetup>('/api/admin/dns-setup');
			} catch {
				// the next round
			}
		}, 10000);
		return () => clearInterval(id);
	});

	async function choose(k: string) {
		if (!setup || k === kind) return;
		kind = k;
		result = null;
		fillAccess(k, setup);
		try {
			setup = await put<DnsSetup>('/api/admin/dns-setup', { kind: k });
			extras.dnsKind = k;
			panelRefresh++;
		} catch (e) {
			ui.fail(e);
		}
	}

	async function saveIp() {
		if (!setup || ip.trim() === setup.gamestash_ip) return;
		try {
			setup = await put<DnsSetup>('/api/admin/dns-setup', { gamestash_ip: ip.trim() });
			panelRefresh++;
		} catch (e) {
			ui.fail(e);
			ip = setup.gamestash_ip;
		}
	}

	async function detect() {
		if (detecting || !setup) return;
		detecting = true;
		const server = setup.dns_server;
		try {
			const d = await post<DnsDetected>('/api/admin/dns-setup/detect', { dns_server: server });
			detected = { ...d, server };
			if (d.kind && (!kind || kind === d.kind)) {
				if (kind !== d.kind) await choose(d.kind);
				fillAccess(d.kind, setup);
			}
		} catch (e) {
			ui.fail(e);
		} finally {
			detecting = false;
		}
	}

	async function apply() {
		if (applying) return;
		applying = true;
		result = null;
		try {
			result = await post<ApplyResult>('/api/admin/dns-setup/apply', {
				kind,
				url: acc.url,
				user: acc.user,
				secret: secretOut(acc.secret, acc.cleared),
				failover: acc.failover
			});
			setup = await api<DnsSetup>('/api/admin/dns-setup');
			fillAccess(kind, setup);
			panelRefresh++;
		} catch (e) {
			ui.fail(e);
		} finally {
			applying = false;
		}
	}

	async function remove() {
		if (removing || applying) return;
		removing = true;
		try {
			const r = await post<ApplyResult>('/api/admin/dns-setup/remove', { kind });
			if (r.ok) ui.say(kind === 'technitium' ? t('dns.forgotten') : t('dns.removed'), 'check', 'good');
			else result = r;
			setup = await api<DnsSetup>('/api/admin/dns-setup');
			panelRefresh++;
		} catch (e) {
			ui.fail(e);
		} finally {
			removing = false;
		}
	}

	async function setOwn(enabled: boolean) {
		if (!setup) return;
		ownBusy = true;
		try {
			const server = await put<DnsSetup['server']>('/api/admin/dns-setup/server', { enabled, forwarders: fwd });
			setup = { ...setup, server, server_forwarders: fwd.trim() };
		} catch (e) {
			ui.fail(e);
			fwd = setup.server_forwarders;
		} finally {
			ownBusy = false;
		}
	}

	async function saveFwd() {
		if (setup && fwd.trim() !== setup.server_forwarders) await setOwn(setup.server.enabled);
	}

	async function copyFile(file: string) {
		try {
			const res = await fetch(`/dns/${file}`);
			if (!res.ok) throw new Error();
			await copyText(await res.text());
		} catch {
			ui.say(t('common.copyFailed'), 'alert', 'fault');
		}
	}

	const kindName = (k: string) => t(`dns.kind.${k}` as Key);
	const auto = $derived(DNS_AUTO.includes(kind));
	const file = $derived(setup?.files[kind] ?? null);
	const preview = $derived(file && setup?.previews ? setup.previews[kind] : null);
	const feed = $derived(file && setup?.file_base ? setup.file_base + file : '');
	const kept = $derived(!!setup && setup.apply.auto && setup.apply.kind === kind);
	const own = $derived(setup?.server);

	// the steps by hand: text, then the file or a command where one belongs
	type Block = { key: Key; vars?: Record<string, string>; file?: boolean; code?: string; link?: string };
	const guide = $derived.by<Block[]>(() => {
		const f = feed || '…';
		switch (kind) {
			case 'technitium':
				return [{ key: 'dns.g.technitium.1' }, { key: 'dns.g.technitium.2', file: true }, { key: 'dns.g.technitium.3', link: `${about.source || 'https://github.com/tg099/gamestash'}/blob/main/docs/dns.md#fail-safe-with-technitiums-failover-app` }];
			case 'pihole':
				return [
					{ key: 'dns.g.pihole.1' },
					{ key: 'dns.g.pihole.2', file: true },
					{ key: 'dns.g.pihole.3', code: `curl -fsSo /etc/dnsmasq.d/05-gamestash.conf ${f} && chmod 644 /etc/dnsmasq.d/05-gamestash.conf && systemctl restart pihole-FTL` },
					{ key: 'dns.g.pihole.4' }
				];
			case 'adguard':
				return [{ key: 'dns.g.adguard.1', vars: { feed: f } }, { key: 'dns.g.adguard.2', file: true }];
			case 'dnsmasq':
				return [
					{ key: 'dns.g.dnsmasq.1', file: true },
					{ key: 'dns.g.dnsmasq.2', code: `curl -fsSo /etc/dnsmasq.d/gamestash.conf ${f} && systemctl restart dnsmasq` },
					{ key: 'dns.g.dnsmasq.3' }
				];
			case 'openwrt':
				return [{ key: 'dns.g.openwrt.1', code: `wget -qO- ${f} | sh` }, { key: 'dns.g.openwrt.2', file: true }];
			case 'unbound':
				return [
					{ key: 'dns.g.unbound.1', file: true },
					{ key: 'dns.g.unbound.2' },
					{ key: 'dns.g.unbound.3', code: `curl -fsSo /etc/unbound/unbound.conf.d/gamestash.conf ${f} && unbound-control reload` }
				];
			case 'bind':
				return [
					{ key: 'dns.g.bind.1', file: true },
					{
						key: 'dns.g.bind.2',
						code: 'options {\n  response-policy { zone "gamestash.rpz"; };\n};\nzone "gamestash.rpz" {\n  type primary;\n  file "/etc/bind/gamestash.rpz";\n  allow-query { none; };\n};'
					},
					{ key: 'dns.g.bind.3' },
					{ key: 'dns.g.bind.4', code: `curl -fsSo /etc/bind/gamestash.rpz ${f} && rndc reload gamestash.rpz` }
				];
			case 'lancache_dns':
				return [{ key: 'dns.g.lancache_dns.1', file: true }];
			case 'gamestash':
				return [{ key: 'dns.g.gamestash.1', vars: { ip: setup?.gamestash_ip || '…' } }, { key: 'dns.g.gamestash.2' }, { key: 'dns.g.gamestash.3' }];
			default:
				return [];
		}
	});

	const stepTone = { done: 'good', unchanged: 'accent', failed: 'bad' } as const;
	const failText = (d: string | null) => (d && `dns.fail.${d}` in failKeys ? t(`dns.fail.${d}` as Key) : (d ?? ''));
	const failKeys = { 'dns.fail.token': 1, 'dns.fail.password': 1, 'dns.fail.url': 1, 'dns.fail.timeout': 1, 'dns.fail.store': 1 };
</script>

<Sheet bind:open={extras.dnsSetupOpen} label={t('dns.title')}>
	{#snippet header()}
		<SheetBar title={t('dns.title')} />
	{/snippet}
	{#if setup}
		<div class="body">
			<div class="section">
				<div class="section-head"><span class="caps">{t('dns.which')}</span></div>
				<ul class="group">
					{#each DNS_KINDS as k (k)}
						<li>
							<button class="cell kind" aria-pressed={kind === k} onclick={() => choose(k)}>
								<span class="grow">
									<span class="b">
										{kindName(k)}
										{#if detected?.kind === k}<span class="tag good">{t('dns.tag.detected')}</span>{/if}
										{#if DNS_AUTO.includes(k)}<span class="tag accent">{t('dns.tag.auto')}</span>{/if}
									</span>
									<span class="b t-foot t-2">{t(`dns.kind.${k}Sub` as Key)}</span>
								</span>
								<span class="tick" aria-hidden="true">{#if kind === k}<Glyph name="check" size={18} weight={2.6} />{/if}</span>
							</button>
						</li>
					{/each}
					<li>
						<button class="cell center" onclick={detect} disabled={detecting}>
							<span class="grow tintc">{detecting ? t('dns.detecting') : t('dns.detect')}</span>
						</button>
					</li>
				</ul>
				{#if detected}
					<p class="section-foot">
						{detected.kind ? t('dns.detected', { server: detected.server, kind: kindName(detected.kind), version: detected.version ?? '' }) : t('dns.detectedNone', { server: detected.server })}
					</p>
				{/if}
			</div>

			<div class="section">
				<div class="group">
					<label class="cell">
						<span class="lbl">{t('dns.ip')}</span>
						<input class="in mono" bind:value={ip} onchange={saveIp} placeholder={setup.guess_ip ?? '192.168.1.20'} autocomplete="off" spellcheck="false" />
					</label>
				</div>
				<p class="section-foot">{t('dns.ipFoot')}</p>
			</div>

			{#if kind === 'gamestash' && own}
				<div class="section">
					<div class="section-head"><span class="caps">{t('dns.own')}</span></div>
					<div class="group">
						<div class="cell">
							<span class="grow">{t('dns.ownOn')}</span>
							<Switch bind:checked={() => own.enabled, (v) => !ownBusy && setOwn(v)} label={t('dns.ownOn')} />
						</div>
						<label class="cell">
							<span class="lbl">{t('dns.forwarders')}</span>
							<input class="in mono" bind:value={fwd} onchange={saveFwd} placeholder={setup.upstream.join(', ')} autocomplete="off" spellcheck="false" />
						</label>
					</div>
					<p class="section-foot" class:warn-text={!!own.error}>
						{#if own.error}{t(`dns.ownErr.${own.error}` as Key, { port: own.port })}
						{:else if own.listening}{t('dns.ownListening', { port: own.port })} {t('dns.ownStats', { clients: own.clients, local: own.local, forwarded: own.forwarded })}
						{:else}{t('dns.ownOff')}{/if}
					</p>
					{#if own.refused > 0}<p class="section-foot warn-text">{t('dns.ownLoop', { n: own.refused })}</p>{/if}
					<p class="section-foot">{t('dns.forwardersFoot', { upstream: setup.upstream.join(', ') })}</p>
				</div>
			{/if}

			{#if auto}
				<div class="section">
					<div class="section-head"><span class="caps">{t('dns.auto')}</span></div>
					<form
						class="group"
						onsubmit={(e) => {
							e.preventDefault();
							apply();
						}}
					>
						<label class="cell">
							<span class="lbl">{t('dns.url')}</span>
							<input
								class="in mono"
								bind:value={acc.url}
								placeholder={kind === 'technitium' ? `http://${setup.dns_server || '…'}:5380` : `http://${setup.dns_server || '…'}:3000`}
								inputmode="url"
								autocomplete="off"
								spellcheck="false"
								autocapitalize="off"
							/>
						</label>
						{#if kind === 'adguard'}
							<label class="cell">
								<span class="lbl">{t('dns.user')}</span>
								<input class="in" bind:value={acc.user} autocomplete="off" spellcheck="false" autocapitalize="off" />
							</label>
						{/if}
						<SecretCell
							label={kind === 'technitium' ? t('dns.token') : t('dns.password')}
							mask={kind === 'technitium' ? setup.access.technitium_token : setup.access.adguard_password}
							bind:value={acc.secret}
							bind:cleared={acc.cleared}
						/>
						{#if kind === 'technitium'}
							<div class="cell">
								<span class="grow">
									<span class="b">{t('dns.failover')}</span>
									<span class="b t-foot t-2">{t('dns.failoverSub')}</span>
								</span>
								<Switch bind:checked={acc.failover} label={t('dns.failover')} />
							</div>
						{/if}
						<button class="cell center" type="submit" disabled={applying || !setup.gamestash_ip}>
							<span class="grow tintc">{applying ? t('dns.running') : kept ? t('dns.again') : t('dns.run')}</span>
							{#if applying}<span class="spin" aria-hidden="true"></span>{/if}
						</button>
					</form>
					<p class="section-foot">{t(`dns.autoFoot.${kind}` as Key)}</p>
				</div>

				{#if result}
					<div class="section" aria-live="polite">
						<ul class="group">
							{#each result.steps as st, i (st.id + i)}
								<li>
									<div class="cell">
										<span class="grow">
											<span class="b">{t(`dns.step.${st.id}` as Key)}</span>
											{#if st.status === 'failed'}<span class="b t-foot warn-text">{failText(st.detail)}</span>
											{:else if st.detail}<span class="b t-foot t-2 mono">{st.detail}</span>{/if}
										</span>
										<span class="tag {stepTone[st.status]}">{t(`dns.st.${st.status}` as Key)}</span>
									</div>
								</li>
							{/each}
						</ul>
						{#if result.ok}<p class="section-foot">{t('dns.okAll')}</p>{/if}
					</div>
				{:else if kept && setup.apply.applied_at}
					<div class="section">
						<p class="section-foot first" class:warn-text={!!setup.apply.error}>
							{setup.apply.error ? t('dns.keptFail', { detail: failText(setup.apply.detail) }) : t('dns.kept', { ago: ago(setup.apply.applied_at) })}
						</p>
						<button class="text-btn quiet" onclick={remove} disabled={removing || applying}>{kind === 'technitium' ? t('dns.forget') : t('dns.remove')}</button>
					</div>
				{/if}
			{/if}

			{#if kind}
				<div class="section">
					<div class="section-head"><span class="caps">{kind === 'gamestash' ? t('dns.router') : auto ? t('dns.manualOr') : t('dns.manual')}</span></div>
					{#if file && !preview}
						<p class="section-foot first">{t('dns.noIp')}</p>
					{:else}
						<ol class="steps">
							{#each guide as b, i (b.key)}
								<li>
									<span class="num" aria-hidden="true">{i + 1}</span>
									<div class="grow">
										<p class="t-sub">{t(b.key, b.vars ?? {})}</p>
										{#if b.file && preview && file}
											<div class="group code">
												<pre class="mono">{preview.text}{preview.cut ? '\n…' : ''}</pre>
												<button class="gbtn round glass lq copy" onclick={() => copyFile(file)} aria-label={t('dns.copy')} title={t('dns.copy')}><Glyph name="copy" size={17} weight={2.2} /></button>
											</div>
											<a class="t-foot filelink" href={`/dns/${file}`} target="_blank" rel="noopener">{preview.cut ? t('dns.file', { n: preview.lines }) : t('dns.fileShort')}</a>
										{/if}
										{#if b.link}<a class="t-foot filelink" href={b.link} target="_blank" rel="noopener noreferrer">{t('dns.guide')}</a>{/if}
										{#if b.code}
											<div class="group code">
												<pre class="mono">{b.code}</pre>
												<button class="gbtn round glass lq copy" onclick={() => copyText(b.code!)} aria-label={t('dns.copy')} title={t('dns.copy')}><Glyph name="copy" size={17} weight={2.2} /></button>
											</div>
										{/if}
									</div>
								</li>
							{/each}
						</ol>
						{#if file && kind !== 'technitium' && kind !== 'lancache_dns'}<p class="section-foot">{t('dns.listGrows', { names: setup.names, platforms: setup.platforms })} <span class="mono">{feed}</span></p>{/if}
						<p class="section-foot" class:warn-text={kind === 'gamestash'}>{kind === 'gamestash' ? t('dns.ownWarn') : t('dns.dhcp')}</p>
					{/if}
				</div>
			{/if}

			<div class="section heading"><div class="section-head"><span class="caps">{t('dns.check')}</span></div></div>
			<div class="checks">
				<DnsPanel active={open} embedded {kind} ip={ip.trim()} refresh={panelRefresh} />
			</div>
		</div>
	{/if}
</Sheet>

<style>
	.body {
		padding: 2px 0 8px;
	}
	.section {
		margin-bottom: 24px;
	}
	.kind .b .tag {
		margin-left: 6px;
		vertical-align: 1px;
	}
	.tick {
		flex: none;
		width: 20px;
		color: var(--accent-text);
	}
	.cell .lbl {
		width: 7.5em;
	}
	.steps {
		list-style: none;
		margin: 0;
		padding: 0 16px;
		display: grid;
		grid-template-columns: minmax(0, 1fr);
		gap: 18px;
	}
	.steps li {
		min-width: 0;
		display: flex;
		gap: 14px;
		align-items: flex-start;
	}
	.steps .grow {
		min-width: 0;
	}
	.steps p {
		margin: 4px 0 0;
		line-height: 1.45;
		overflow-wrap: anywhere;
	}
	.num {
		display: grid;
		place-items: center;
		flex: none;
		width: 28px;
		height: 28px;
		border-radius: 50%;
		background: var(--fill-3);
		color: var(--label-2);
		font-size: var(--f-foot);
		font-weight: 600;
		font-variant-numeric: tabular-nums;
	}
	.code {
		position: relative;
		margin-top: 10px;
	}
	.code pre {
		margin: 0;
		padding: 14px 60px 14px 14px;
		overflow-x: auto;
		font-size: var(--f-cap);
		line-height: 1.5;
		color: var(--label-2);
		white-space: pre;
	}
	.code .copy {
		position: absolute;
		top: 8px;
		right: 8px;
	}
	.filelink {
		display: inline-block;
		margin-top: 8px;
		color: var(--accent-text);
	}
	.first {
		padding-top: 0;
	}
	.text-btn {
		margin: 4px 16px 0;
	}
	.heading {
		margin: 8px 0 0;
	}
	.checks {
		display: grid;
	}
	.checks :global(.section) {
		margin-bottom: 24px;
	}
	.spin {
		position: absolute;
		right: 16px;
		width: 16px;
		height: 16px;
		border-radius: 50%;
		border: 2px solid currentColor;
		border-right-color: transparent;
		animation: spin 0.8s linear infinite;
	}
	@keyframes spin {
		to {
			transform: rotate(1turn);
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.spin {
			animation: none;
			border-right-color: currentColor;
			opacity: 0.5;
		}
	}
</style>
