<script lang="ts">
	import { api, post } from '#lib/api.ts';
	import { serviceName } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { extras, type DnsForm, type DnsResult, type DnsStatus, type DomainResult } from './extras.svelte.ts';
	import SecretCell, { secretOut } from './SecretCell.svelte';

	// Admin: "does the DNS work?" Asks the LanCache DNS for every platform and explains what to fix.
	let form = $state<DnsForm | null>(null);
	let f = $state({ dns_server: '', gamestash_ip: '', failover_name: '', technitium_url: '', token: '', cleared: false });
	let result = $state<DnsResult | null>(null);
	let busy = $state(false);

	$effect(() => {
		if (!extras.dnsOpen) return;
		api<DnsForm>('/api/admin/dns-check').then((s) => {
			form = s;
			f = { dns_server: s.dns_server, gamestash_ip: s.gamestash_ip, failover_name: s.failover_name, technitium_url: s.technitium_url, token: '', cleared: false };
		}, ui.fail);
	});

	async function run() {
		if (busy) return;
		busy = true;
		try {
			result = await post<DnsResult>('/api/admin/dns-check', {
				dns_server: f.dns_server,
				gamestash_ip: f.gamestash_ip,
				failover_name: f.failover_name,
				technitium_url: f.technitium_url,
				technitium_token: secretOut(f.token, f.cleared)
			});
			// the token is stored now: show it masked like on the next visit
			form = await api<DnsForm>('/api/admin/dns-check');
			f.token = '';
			f.cleared = false;
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	const TONE: Record<DnsStatus, string> = { ok: 'good', partial: 'warn', elsewhere: 'warn', cname_only: 'bad', missing: 'bad', no_answer: 'bad' };
	const bad = $derived(result?.platforms.filter((p) => p.status !== 'ok') ?? []);
	// problems first, so nobody has to scroll for them
	const platforms = $derived(result ? [...result.platforms].sort((a, b) => Number(a.status === 'ok') - Number(b.status === 'ok')) : []);

	function answer(d: DomainResult) {
		if (d.addresses.length) return t('extras.d.answer', { ips: d.addresses.join(', ') });
		return t('extras.d.noAddress');
	}
	// one explanation per kind of problem, not one per platform: with a wrong setting most platforms fail alike
	const fixes = $derived([...new Set(bad.map((p) => p.status))]);

	const tech = $derived(result?.technitium);
	const targets = $derived(tech?.global_cache_addresses ?? []);
	const targetOk = $derived(
		!!result && targets.some((x) => x === result!.gamestash_ip || (!!result!.failover && x.toLowerCase() === result!.failover.name.toLowerCase()))
	);
	const hostTarget = $derived(targets.some((x) => !/^[\d.:]+$/.test(x)));
	const healthKey = (h: string | null) => `extras.d.fo.${(h ?? 'unknown').toLowerCase()}` as Key;
	const yesNo = (b: boolean | null | undefined) => (b === null || b === undefined ? '–' : b ? t('common.yes') : t('common.no'));
</script>

<Sheet bind:open={extras.dnsOpen} label={t('extras.dns')}>
	{#snippet header()}
		<SheetBar title={t('extras.dns')} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (extras.dnsOpen = false) }} />
	{/snippet}
	<div class="wrap">
		<p class="intro t-sub t-2">{t('extras.d.intro')}</p>

		{#if form}
			<form
				onsubmit={(e) => {
					e.preventDefault();
					run();
				}}
			>
				<div class="section">
					<div class="group">
						<label class="cell">
							<span class="lbl">{t('extras.d.server')}</span>
							<input class="in mono" bind:value={f.dns_server} placeholder={t('extras.d.serverPh')} inputmode="decimal" autocomplete="off" spellcheck="false" />
						</label>
						<label class="cell">
							<span class="lbl">{t('extras.d.ip')}</span>
							<input class="in mono" bind:value={f.gamestash_ip} placeholder={form.guess_ip ?? t('extras.d.ipPh')} inputmode="decimal" autocomplete="off" spellcheck="false" />
						</label>
						<label class="cell">
							<span class="lbl">{t('extras.d.failover')}</span>
							<input class="in mono" bind:value={f.failover_name} placeholder={t('extras.d.failoverPh')} autocomplete="off" spellcheck="false" autocapitalize="off" />
						</label>
					</div>
					<p class="section-foot">{t('extras.d.ipFoot', { guess: form.guess_ip ?? '' })} {t('extras.d.failoverFoot')}</p>
				</div>

				<div class="section">
					<div class="section-head"><span class="caps">{t('extras.d.api')} · {t('extras.optional')}</span></div>
					<div class="group">
						<label class="cell">
							<span class="lbl">{t('extras.d.apiUrl')}</span>
							<input class="in mono" bind:value={f.technitium_url} placeholder={`http://${f.dns_server || '…'}:5380`} inputmode="url" autocomplete="off" spellcheck="false" autocapitalize="off" />
						</label>
						<SecretCell label={t('extras.d.apiToken')} mask={form.technitium_token} bind:value={f.token} bind:cleared={f.cleared} placeholder={t('extras.optional')} />
					</div>
					<p class="section-foot">{t('extras.d.apiFoot')}</p>
				</div>

				<div class="section go">
					<button class="pb pb-fill" type="submit" disabled={busy || !f.dns_server || !f.gamestash_ip}>
						{#if busy}<span class="spin" aria-hidden="true"></span>{t('extras.d.running')}{:else}{result ? t('extras.d.again') : t('extras.d.run')}{/if}
					</button>
				</div>
			</form>
		{/if}

		{#if result}
			<div class="results" aria-live="polite">
				<div class="section">
					<div class="summary group" class:ok={result.reachable && !bad.length && result.steam.status === 'ok'}>
						{#if !result.reachable}
							<span class="tile-icon" style:background="var(--tile-red)"><Glyph name="alert" size={18} weight={2.3} /></span>
							<span class="grow">
								<span class="b strong">{t('extras.d.unreachable')}</span>
								<span class="b t-foot t-2">{t('extras.d.unreachableText', { server: result.server })}</span>
							</span>
						{:else if !bad.length}
							<span class="tile-icon" style:background="var(--tile-green)"><Glyph name="check" size={18} weight={2.8} /></span>
							<span class="grow">
								<span class="b strong">{t('extras.d.allOk')}</span>
								<span class="b t-foot t-2">{t('extras.d.allOkText', { n: result.platforms.length, ip: result.gamestash_ip })}</span>
							</span>
						{:else}
							<span class="tile-icon" style:background="var(--tile-orange)"><Glyph name="alert" size={18} weight={2.3} /></span>
							<span class="grow">
								<span class="b strong">{t('extras.d.someBad', { n: bad.length })}</span>
								<span class="b t-foot t-2">{t('extras.d.someBadText')}</span>
							</span>
						{/if}
					</div>
					<p class="section-foot">{t('extras.d.checked', { ago: ago(result.checked_at) })}</p>
				</div>

				{#if result.reachable}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.d.steam')}</span></div>
						<div class="group">
							<div class="cell dom">
								<span class="grow">
									<span class="b mono name clip">{result.steam.name}</span>
									<span class="b t-foot t-2 mono">{answer(result.steam)}{result.steam.cnames.length ? ` · ${t('extras.d.via', { name: result.steam.cnames.at(-1) ?? '' })}` : ''}</span>
								</span>
								<span class="tag {TONE[result.steam.status]}">{t(`extras.d.status.${result.steam.status}` as Key)}</span>
							</div>
						</div>
						{#if result.steam.status !== 'ok'}
							<p class="section-foot warn">{t('extras.d.steamBadText', { name: result.steam.name })}</p>
						{/if}
					</div>

					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.d.fo')}</span></div>
						{#if result.failover}
							{@const fo = result.failover}
							<div class="group">
								<div class="cell dom">
									<span class="grow">
										<span class="b mono name clip">{fo.name}</span>
										<span class="b t-foot t-2 mono">{fo.addresses.length ? t('extras.d.answer', { ips: fo.addresses.join(', ') }) : t('extras.d.noAddress')}</span>
									</span>
									{#if fo.health}
										<span class="tag {fo.health === 'Healthy' ? 'good' : fo.health === 'Failed' ? 'bad' : 'warn'}">{t(healthKey(fo.health))}</span>
									{:else}
										<span class="tag {TONE[fo.status]}">{fo.status === 'ok' ? t('extras.d.fo.ok') : t(`extras.d.status.${fo.status}` as Key)}</span>
									{/if}
								</div>
							</div>
							<p class="section-foot" class:warn={fo.status !== 'ok' || fo.health === 'Failed'}>
								{#if fo.health === 'Failed'}{t('extras.d.fo.failedText', { reason: fo.failure_reason ?? '', ip: result.gamestash_ip })}
								{:else if fo.status === 'ok' && fo.health}{t('extras.d.fo.okText')}
								{:else if fo.status === 'ok'}{t('extras.d.fo.noTxt')}
								{:else if fo.status === 'elsewhere'}{t('extras.d.fo.elsewhere', { name: fo.name, ips: fo.addresses.join(', ') })}
								{:else}{t('extras.d.fo.down', { name: fo.name })}{/if}
							</p>
						{:else}
							<p class="section-foot top">{t('extras.d.fo.none')}</p>
						{/if}
					</div>
				{/if}

				{#if tech}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.d.t')}</span></div>
						{#if tech.error}
							<div class="group">
								<div class="cell">
									<span class="grow">
										<span class="b warn-text">{t(`extras.d.t.err.${tech.error}` as Key)}</span>
										{#if tech.detail}<span class="b t-foot t-2 mono detail">{tech.detail}</span>{/if}
									</span>
								</div>
							</div>
						{:else}
							<div class="group">
								<div class="cell"><span class="grow">{t('extras.d.t.app')}</span><span class="value">{tech.app}</span></div>
								<div class="cell"><span class="grow">{t('extras.d.t.enabled')}</span><span class="value">{yesNo(tech.lan_cache_enabled)}</span></div>
								<div class="cell"><span class="grow">{t('extras.d.t.target')}</span><span class="value mono small">{targets.length ? targets.join(', ') : t('extras.d.t.none')}</span></div>
								<div class="cell"><span class="grow">{t('extras.d.t.fallback')}</span><span class="value">{yesNo(tech.fallback_on_cname_target_no_answer)}</span></div>
								{#if tech.cache_addresses && Object.keys(tech.cache_addresses).length}
									<div class="cell"><span class="grow">{t('extras.d.t.perType')}</span><span class="value small">{Object.keys(tech.cache_addresses).map(serviceName).join(', ')}</span></div>
								{/if}
								{#if tech.disabled_caches?.length}
									<div class="cell"><span class="grow">{t('extras.d.t.disabled')}</span><span class="value small">{tech.disabled_caches.map(serviceName).join(', ')}</span></div>
								{/if}
							</div>
							{#if tech.lan_cache_enabled === false}<p class="section-foot warn">{t('extras.d.t.warnOff')}</p>{/if}
							{#if targets.length && !targetOk}<p class="section-foot warn">{t('extras.d.t.warnTarget', { list: targets.join(', '), ip: result.gamestash_ip })}</p>{/if}
							{#if hostTarget && tech.fallback_on_cname_target_no_answer === false}<p class="section-foot warn">{t('extras.d.t.warnFallback')}</p>{/if}
						{/if}
					</div>
				{/if}

				{#if result.reachable}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.d.platforms')}</span></div>
						{#if fixes.length}
							<ul class="group fixes">
								{#each fixes as s (s)}
									<li>
										<div class="cell fixc">
											<span class="tag {TONE[s]}">{t(`extras.d.status.${s}` as Key)}</span>
											<span class="grow t-sub">{t(`extras.d.fix.${s}` as Key)}</span>
										</div>
									</li>
								{/each}
							</ul>
						{/if}
						<ul class="group">
							{#each platforms as p (p.service)}
								<li>
									<div class="cell plat">
										<span class="grow">
											<span class="row">
												<span class="strong clip">{serviceName(p.service)}</span>
												<span class="tag {TONE[p.status]}">{t(`extras.d.status.${p.status}` as Key)}</span>
											</span>
											{#each p.domains as d (d.name)}
												<span class="b t-foot t-2 mono clip" title={`${d.name} ${answer(d)}`}>
													<span class="mark" class:okm={d.status === 'ok'} aria-hidden="true"></span>{d.name} {answer(d)}
												</span>
											{/each}
										</span>
									</div>
								</li>
							{/each}
						</ul>
						<p class="section-foot">{t('extras.d.platformsFoot')}</p>
					</div>
				{/if}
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
	.cell .lbl {
		width: 7.5em;
	}
	.go {
		display: grid;
	}
	.go .pb {
		width: 100%;
	}
	.spin {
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
	.summary {
		display: flex;
		align-items: flex-start;
		gap: 14px;
		padding: 16px 18px;
	}
	.dom .name {
		font-size: var(--f-sub);
	}
	.dom .tag,
	.row .tag {
		flex: none;
	}
	.row {
		display: flex;
		align-items: center;
		justify-content: space-between;
		gap: 10px;
		margin-bottom: 3px;
	}
	.plat {
		align-items: flex-start;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.mark {
		display: inline-block;
		width: 6px;
		height: 6px;
		margin: 0 7px 1px 1px;
		border-radius: 50%;
		background: var(--orange);
		vertical-align: middle;
	}
	.mark.okm {
		background: var(--green);
	}
	.fixes {
		margin-bottom: 14px;
	}
	.fixc {
		align-items: flex-start;
		padding-top: 14px;
		padding-bottom: 14px;
		line-height: 1.4;
	}
	.fixc .tag {
		flex: none;
		margin-top: 2px;
	}
	.value.small {
		font-size: var(--f-sub);
	}
	.detail {
		margin-top: 4px;
		overflow-wrap: anywhere;
	}
	.top {
		padding-top: 0;
	}
</style>
