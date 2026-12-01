<script lang="ts">
	import { api, del, post, put } from '#lib/api.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, percent } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import Cover from './Cover.svelte';
	import { manage } from '../manage/index.ts';
	import ModePicker from './ModePicker.svelte';
	import DownloadState from '../prefill/DownloadState.svelte';
	import ReverseSheet from './ReverseSheet.svelte';
	import { num } from '#lib/format.ts';
	import { languageName, share, steam, type Detail, type Mode, type Override, type Preview } from './steam.svelte.ts';
	import { cacheStatus, when } from './status.ts';

	// One game: how much of its current version is cached, what Gamestash does with it, and its
	// own settings. Loading always shows first what it costs: size from the internet, when it would be
	// done, how much room is left afterwards.
	let d = $state<Detail | null>(null);
	let preview = $state<Preview | null>(null);
	let previewFor = $state<'follow' | 'once' | 'pending' | null>(null);
	let busy = $state(false);
	let checking = $state(false);
	const admin = $derived(!!app.user?.is_admin);

	let revOpen = $state(false);
	let rev = $state<{ imported: number; served: number; accepted: number; rejected: number } | null>(null);

	/** `quiet`: a reload in the background, which says nothing when it fails (the next one tries again) */
	async function load(id: number, quiet = false) {
		try {
			const next = await api<Detail>(`/api/steam/games/${id}`);
			// the sheet moved on to another game meanwhile
			if (steam.gameId !== id) return;
			d = next;
			if (app.user?.is_admin) {
				const r = await api<typeof rev>(`/api/steam/games/${id}/reverse`);
				if (steam.gameId === id) rev = r;
			}
		} catch (e) {
			if (!quiet) ui.fail(e);
		}
	}

	// while open, the numbers follow downloads, deletes and new versions as they happen
	$effect(() => {
		if (!steam.gameOpen) return;
		return cache.onChange(['games', 'jobs'], () => {
			if (steam.gameOpen && steam.gameId !== null) load(steam.gameId, true);
		});
	});

	function undoReverse() {
		if (!g) return;
		const id = g.app_id;
		ui.ask = {
			title: t('rev.undoQ'),
			message: t('rev.undoMsg'),
			label: t('rev.undo'),
			run: async () => {
				try {
					const r = await del<{ removed: number }>(`/api/steam/games/${id}/reverse`);
					ui.say(t('rev.undone', { n: num(r.removed) }));
					await refresh();
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}

	$effect(() => {
		if (!steam.gameOpen || steam.gameId === null) return;
		const id = steam.gameId;
		d = null;
		rev = null;
		preview = null;
		previewFor = null;
		load(id);
	});

	const g = $derived(d?.game);
	const st = $derived(g ? cacheStatus(g) : null);
	const custom = $derived(!!d?.override);

	async function refresh() {
		if (steam.gameId !== null) await load(steam.gameId);
		steam.load();
	}

	/** a delete from this sheet is through: its numbers, if it still shows that game, and the library */
	function deleted(id: number) {
		if (steam.gameOpen && steam.gameId === id) load(id);
		steam.load();
	}

	async function check() {
		if (!g) return;
		checking = true;
		try {
			await post(`/api/steam/games/${g.app_id}/check`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			checking = false;
		}
	}

	async function askPreview(kind: 'follow' | 'once' | 'pending') {
		if (!g) return;
		previewFor = kind;
		preview = null;
		busy = true;
		try {
			preview = await api<Preview>(`/api/steam/games/${g.app_id}/preview`);
		} catch (e) {
			ui.fail(e);
			previewFor = null;
		} finally {
			busy = false;
		}
	}

	async function go() {
		if (!g || !previewFor) return;
		busy = true;
		try {
			const r =
				previewFor === 'pending'
					? await post<{ job: number | null; later?: boolean }>(`/api/steam/games/${g.app_id}/pending`)
					: await post<{ job: number | null; later?: boolean }>(`/api/steam/games/${g.app_id}/load`, { follow: previewFor === 'follow' });
			ui.say(r.later ? t('steam.g.later') : r.job === null ? t('steam.g.alreadyThere') : t('steam.g.queued', { game: g.name }));
			previewFor = null;
			preview = null;
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	async function setFollow(on: boolean) {
		if (!g) return;
		if (on) return askPreview('follow');
		try {
			const r = await put<{ cancelled: number }>(`/api/steam/games/${g.app_id}/follow`, { follow: false });
			ui.say(r?.cancelled ? t('steam.g.unfollowedStopped') : t('steam.g.unfollowed'));
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function skipPending() {
		if (!g) return;
		try {
			await del(`/api/steam/games/${g.app_id}/pending`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function dismiss() {
		if (!g) return;
		try {
			await post(`/api/steam/games/${g.app_id}/dismiss`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function request() {
		if (!g) return;
		busy = true;
		try {
			const r = await post<{ status: string }>(`/api/steam/games/${g.app_id}/request`);
			ui.say(r.status === 'approved' ? t('steam.g.requestApproved') : t('steam.g.requestSent'));
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	async function decide(id: number, ok: boolean) {
		try {
			await post(`/api/steam/requests/${id}/${ok ? 'approve' : 'deny'}`);
			await refresh();
			steam.loadRequests();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function withdraw(id: number) {
		try {
			await del(`/api/steam/requests/${id}`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	// ---------------------------------------------------------------- own settings
	async function save(o: Override | null) {
		if (!g) return;
		try {
			await put(`/api/steam/games/${g.app_id}/settings`, o ?? {});
			await refresh();
		} catch (e) {
			ui.fail(e);
			await refresh();
		}
	}
	function toggleCustom(on: boolean) {
		if (!d) return;
		const s = d.settings;
		save(on ? { update_mode: s.update_mode, played_days: s.played_days, languages: s.languages, os: s.os, branch: s.branch, dlcs: s.dlcs } : null);
	}
	const patch = (p: Override) => d?.override && save({ ...d.override, ...p });

	function toggleLang(l: string) {
		if (!d) return;
		const has = d.settings.languages.includes(l);
		patch({ languages: has ? d.settings.languages.filter((x) => x !== l) : [...d.settings.languages, l] });
	}
	function toggleDlc(id: number, on: boolean) {
		if (!d) return;
		const owned = d.dlcs.filter((x) => x.owned).map((x) => x.app_id);
		const cur = d.settings.dlcs ?? owned;
		const next = on ? [...new Set([...cur, id])] : cur.filter((x) => x !== id);
		patch({ dlcs: next.length === owned.length && owned.every((x) => next.includes(x)) ? null : next });
	}

	const MODES: { value: Mode; label: string }[] = $derived([
		{ value: 'auto', label: t('steam.mode.auto') },
		{ value: 'played', label: t('steam.mode.played') },
		{ value: 'ask', label: t('steam.mode.ask') },
		{ value: 'never', label: t('steam.mode.never') }
	]);
	const modeText = (m: Mode) => MODES.find((x) => x.value === m)?.label ?? m;
	const branches = $derived((d?.branches ?? []).filter((b) => !b.password_required));
	const ownedDlcs = $derived((d?.dlcs ?? []).filter((x) => x.owned && x.has_content));
	const ownerText = $derived(
		(g?.owners ?? []).map((o) => (o.family ? t('steam.g.family', { name: o.name }) : o.name)).join(' · ')
	);
	// the name sits under the artwork; the bar only shows it once that has scrolled under the bar
	// (offsetTop counts from the sheet's top, the bar is about 60px tall)
	let scrollY = $state(0);
	let whoEl: HTMLElement | undefined = $state();
	const myRequest = $derived(d?.requests.find((r) => r.user_id === app.user?.id && r.status !== 'denied'));
</script>

<Sheet bind:open={steam.gameOpen} bind:scrollY label={g?.name ?? t('tab.games')}>
	{#snippet header()}
		<SheetBar title={g?.name ?? ''} titleShown={!whoEl || scrollY > whoEl.offsetTop + whoEl.offsetHeight - 60} confirm={{ label: t('common.done'), run: () => (steam.gameOpen = false) }} />
	{/snippet}
	{#if d && g && st}
		<div class="game">
			<div class="hero">
				<Cover game={g} wide />
				<div class="who" bind:this={whoEl}>
					<p class="t-title2">{g.name}</p>
					<p class="t-sub t-2">{ownerText}</p>
				</div>
			</div>

			<!-- how much of the current version is in the cache -->
			<div class="section">
				<div class="group pad status">
					<div class="big">
						<span class="t-title1 {st.tone}">{st.text}</span>
						{#if g.size > 0}<span class="t-sub t-2">{g.cached > 0 ? t('steam.g.ofSize', { cached: bytes(g.cached), size: bytes(g.size) }) : bytes(g.size)}</span>{/if}
					</div>
					<div class="meter {st.tone}" role="meter" aria-valuemin="0" aria-valuemax={g.size} aria-valuenow={g.cached} aria-label={t('steam.g.inCache')} title={percent(g.cached, g.size)}>
						<span style:width="{share(g) * 100}%"></span>
					</div>
					<p class="t-foot t-2 line">
						{g.exact ? t('steam.g.exact') : t('steam.g.estimate')}
						{#if d.build_id}· {t('steam.g.build', { build: d.build_id })}{/if}
						{#if d.updated}· {t('steam.g.updated', { when: when(d.updated) })}{/if}
						{#if d.settings.branch !== 'public'}· {t('steam.g.branch', { branch: d.settings.branch })}{/if}
					</p>
					<button class="text-btn check" onclick={check} disabled={checking}>
						<Glyph name="refresh" size={16} weight={2.4} />{checking ? t('steam.g.checking') : t('steam.g.check')}
					</button>
				</div>
				{#if !g.exact}<p class="section-foot">{t('steam.g.checkHint')}</p>{/if}
			</div>

			<DownloadState service="steam" gameId={g.app_id} onopen={() => (steam.gameOpen = false)} />

			{#if admin && g.pending && previewFor !== 'pending'}
				<div class="section">
					<div class="group pad">
						<p class="strong">{t('steam.g.pending', { size: bytes(g.pending.bytes) })}</p>
						<p class="t-sub t-2">{t('steam.g.pendingText', { ago: ago(g.pending.detected_at) })}</p>
						<div class="btns">
							<button class="pb pb-fill pb-small" onclick={() => askPreview('pending')}>{t('steam.g.loadUpdate')}</button>
							<button class="pb pb-gray pb-small" onclick={skipPending}>{t('steam.g.skipUpdate')}</button>
						</div>
					</div>
				</div>
			{/if}

			<!-- what Gamestash does with it -->
			{#if previewFor}
				<div class="section">
					<div class="section-head"><span class="caps">{previewFor === 'follow' ? t('steam.g.previewFollow') : previewFor === 'pending' ? t('steam.g.previewUpdate') : t('steam.g.previewOnce')}</span></div>
					<div class="group">
						{#if !preview}
							<div class="cell"><span class="grow t-2">{t('steam.g.previewing')}</span></div>
						{:else}
							<div class="cell"><span class="grow">{t('steam.g.fromInternet')}</span><span class="value strong-v">{bytes(preview.download)}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.fromCache')}</span><span class="value">{bytes(preview.cached)}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.finish')}</span><span class="value">{preview.download <= 0 ? t('steam.g.now') : preview.finish ? when(preview.finish) : t('steam.g.unknown')}</span></div>
							<div class="cell"><span class="grow">{t('steam.g.freeAfter')}</span><span class="value" class:warn-text={preview.free_after < 0}>{preview.free_after < 0 ? t('steam.g.tooBig') : bytes(preview.free_after)}</span></div>
						{/if}
					</div>
					{#if preview && !preview.exact}<p class="section-foot">{t('steam.g.previewRough')}</p>{/if}
					{#if previewFor === 'follow'}<p class="section-foot">{t('steam.g.followText', { mode: modeText(d.settings.update_mode) })}</p>{/if}
					<div class="btns">
						<button class="pb pb-fill" onclick={go} disabled={busy || !preview}>{previewFor === 'follow' ? t('steam.g.followGo') : t('steam.g.loadGo')}</button>
						<button class="pb pb-gray" onclick={() => (previewFor = null)}>{t('common.cancel')}</button>
					</div>
				</div>
			{:else if admin}
				<div class="section">
					<div class="group">
						<div class="cell">
							<span class="grow">
								<span class="b">{t('steam.g.follow')}</span>
								<span class="b t-foot t-2">{g.follow ? t('steam.g.followOn', { mode: modeText(d.settings.update_mode) }) : t('steam.g.followOff')}</span>
							</span>
							<Switch checked={g.follow} label={t('steam.g.follow')} onchange={setFollow} />
						</div>
						{#if !st || st.tone !== 'good'}
							<button class="cell" onclick={() => askPreview('once')}>
								<span class="grow tintc">{t('steam.g.loadOnce')}</span>
								<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
							</button>
							<button class="cell" onclick={() => (revOpen = true)}>
								<span class="grow">
									<span class="b tintc">{t('rev.cell')}</span>
									<span class="b t-foot t-2">{t('rev.cellText')}</span>
								</span>
								<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
							</button>
						{/if}
						{#if g.mark === 'suggested' || g.mark === 'new'}
							<button class="cell" onclick={dismiss}>
								<span class="grow">
									<span class="b tintc">{t('steam.g.dismiss')}</span>
									<span class="b t-foot t-2">{g.mark === 'new' ? t('steam.g.newText') : t('steam.g.suggestedText')}</span>
								</span>
							</button>
						{/if}
					</div>
				</div>
			{:else}
				<div class="section">
					<div class="group">
						{#if g.follow}
							<div class="cell"><Glyph name="check" size={18} weight={2.6} /><span class="grow">{t('steam.g.keptForAll')}</span></div>
						{:else if myRequest}
							<div class="cell">
								<span class="grow">
									<span class="b">{myRequest.status === 'approved' ? t('steam.b.approved') : t('steam.g.waiting')}</span>
									<span class="b t-foot t-2">{t('steam.g.requestedAt', { ago: ago(myRequest.created_at) })}</span>
								</span>
								{#if myRequest.status === 'pending'}<button class="cell-pill" onclick={() => withdraw(myRequest.id)}>{t('steam.g.withdraw')}</button>{/if}
							</div>
						{:else}
							<button class="cell" onclick={request} disabled={busy}>
								<span class="grow">
									<span class="b tintc">{t('steam.g.request')}</span>
									<span class="b t-foot t-2">{t('steam.g.requestText', { size: bytes(g.size) })}</span>
								</span>
							</button>
						{/if}
					</div>
				</div>
			{/if}

			{#if admin && d.requests.length}
				<div class="section">
					<div class="section-head"><span class="caps">{t('steam.g.requests')}</span></div>
					<ul class="group">
						{#each d.requests as r (r.id)}
							<li>
								<div class="cell">
									<span class="grow">
										<span class="b">{r.user_name}</span>
										<span class="b t-foot t-2">{t(`steam.req.${r.status}`)} · {ago(r.created_at)}</span>
									</span>
									{#if r.status === 'pending'}
										<button class="cell-pill" onclick={() => decide(r.id, true)}>{t('steam.req.approve')}</button>
										<button class="cell-pill" onclick={() => decide(r.id, false)}>{t('steam.req.deny')}</button>
									{/if}
								</div>
							</li>
						{/each}
					</ul>
				</div>
			{/if}

			{#if admin}
				<div class="section">
					<div class="section-head"><span class="caps">{t('steam.g.settings')}</span></div>
					<div class="group">
						<div class="cell">
							<span class="grow">
								<span class="b">{t('steam.g.custom')}</span>
								<span class="b t-foot t-2">{custom ? t('steam.g.customOn') : t('steam.g.customOff')}</span>
							</span>
							<Switch checked={custom} label={t('steam.g.custom')} onchange={toggleCustom} />
						</div>
					</div>
				</div>
				{#if custom}
					<div class="section">
						<div class="section-head"><span class="caps">{t('steam.set.updates')}</span></div>
						<ModePicker mode={d.settings.update_mode} days={d.settings.played_days} onchange={(m, n) => patch({ update_mode: m, played_days: n })} />
					</div>

					{#if d.languages.length}
						<div class="section">
							<div class="section-head"><span class="caps">{t('steam.set.languages')}</span></div>
							<ul class="group">
								{#each d.languages as l (l)}
									<li>
										<button class="cell" role="checkbox" aria-checked={d.settings.languages.includes(l)} onclick={() => toggleLang(l)}>
											<span class="grow">{languageName(l)}</span>
											{#if d.settings.languages.includes(l)}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
										</button>
									</li>
								{/each}
							</ul>
							<p class="section-foot">{t('steam.g.langFoot')}</p>
						</div>
					{/if}

					{#if branches.length > 1}
						<div class="section">
							<div class="section-head"><span class="caps">{t('steam.g.branches')}</span></div>
							<ul class="group">
								{#each branches as b (b.name)}
									<li>
										<button class="cell" role="radio" aria-checked={d.settings.branch === b.name} onclick={() => patch({ branch: b.name })}>
											<span class="grow">
												<span class="b clip">{b.name === 'public' ? t('steam.g.public') : b.name}</span>
												{#if b.description || b.time_updated}<span class="b t-foot t-2 clip">{b.description ?? ''}{b.description && b.time_updated ? ' · ' : ''}{b.time_updated ? ago(b.time_updated) : ''}</span>{/if}
											</span>
											{#if d.settings.branch === b.name}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
										</button>
									</li>
								{/each}
							</ul>
						</div>
					{/if}

					{#if ownedDlcs.length}
						<div class="section">
							<div class="section-head"><span class="caps">{t('steam.g.dlcs')}</span></div>
							<ul class="group">
								{#each ownedDlcs as x (x.app_id)}
									<li>
										<div class="cell">
											<span class="grow clip">{x.name}</span>
											<Switch checked={x.selected} label={x.name} onchange={(v) => toggleDlc(x.app_id, v)} />
										</div>
									</li>
								{/each}
							</ul>
							<p class="section-foot">{t('steam.g.dlcFoot')}</p>
						</div>
					{/if}
				{/if}
			{/if}

			<div class="section">
				<details class="group parts">
					<summary class="cell">
						<span class="grow">{t('steam.g.parts', { n: d.depots.length })}</span>
						<span class="value">{bytes(d.depots.reduce((a, x) => a + x.download, 0))}</span>
						<span class="chev"><Glyph name="chevronDown" size={18} weight={2.4} /></span>
					</summary>
					<ul class="plain-list">
						{#each d.depots as x (x.depot_id)}
							<li class="cell">
								<span class="grow">
									<span class="b clip">{x.dlc_name ?? x.name ?? (x.shared ? t('steam.g.redist') : t('steam.g.depot', { id: x.depot_id }))}</span>
									<span class="b t-foot t-2 clip">
										{t('steam.g.depot', { id: x.depot_id })}{x.language ? ` · ${languageName(x.language)}` : ''}{x.shared ? ` · ${t('steam.g.shared')}` : ''}{x.branch !== 'public' ? ` · ${x.branch}` : ''}
									</span>
								</span>
								<span class="value t-sub">{bytes(x.download)}</span>
							</li>
						{/each}
					</ul>
				</details>
				{#if g.last_played}<p class="section-foot">{t('steam.g.lastPlayed', { ago: ago(g.last_played) })}</p>{/if}
			</div>

			{#if admin && rev && rev.imported > 0}
				<div class="section">
					<div class="section-head"><span class="caps">{t('rev.title')}</span></div>
					<div class="group pad">
						<p class="t-sub">{t('rev.stats', { n: num(rev.imported), served: num(rev.served), ok: num(rev.accepted), bad: num(rev.rejected) })}</p>
						{#if rev.rejected > 0}<p class="t-foot warn-text">{t('rev.rejected')}</p>{/if}
						<div class="btns"><button class="pb pb-gray pb-small" onclick={undoReverse}>{t('rev.undo')}</button></div>
					</div>
				</div>
			{/if}

			{#if admin && g.cached > 0}
				<!-- deleting goes through storage management: same preview (space, time to download again) and job -->
				<div class="section">
					<div class="group">
						<button class="cell center" onclick={() => manage.confirmDelete({ service: 'steam', game: String(g.app_id) }, g.name, { done: () => deleted(g.app_id) })}>
							<span class="grow danger">{t('steam.g.remove')}</span>
						</button>
					</div>
					{#if g.follow}<p class="section-foot">{t('steam.g.removeFollow')}</p>{/if}
				</div>
			{/if}
		</div>
	{:else}
		<div class="game"><p class="t-sub t-2 wait">{t('steam.loading')}</p></div>
	{/if}
</Sheet>

{#if admin && g}
	<ReverseSheet bind:open={revOpen} appId={g.app_id} game={g.name} ondone={() => refresh()} />
{/if}

<style>
	.game {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
	}
	.wait {
		padding: 24px;
		text-align: center;
	}
	.hero {
		display: grid;
		gap: 12px;
		margin: 0 16px 24px;
	}
	.hero :global(.cover) {
		border-radius: 18px;
		box-shadow: 0 16px 34px -18px rgb(0 0 0 / 0.55);
	}
	.who {
		display: grid;
		gap: 2px;
		padding: 0 4px;
	}
	.section {
		margin-bottom: 24px;
	}
	.pad {
		display: grid;
		gap: 6px;
		padding: 16px 20px;
	}
	.status {
		gap: 10px;
	}
	.big {
		display: flex;
		flex-wrap: wrap;
		align-items: baseline;
		gap: 4px 12px;
	}
	.big .good {
		color: var(--green-text);
	}
	.big .empty {
		color: var(--label-2);
	}
	.meter {
		height: 8px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		min-width: 0;
		border-radius: 999px;
		background: var(--accent);
	}
	.meter.good span {
		background: var(--green);
	}
	.line {
		line-height: 1.4;
	}
	.check {
		justify-self: start;
		gap: 6px;
		min-height: 36px;
		font-size: var(--f-sub);
		font-weight: 600;
	}
	.strong {
		font-weight: 500;
	}
	.strong-v {
		color: var(--label);
		font-weight: 500;
	}
	.btns {
		display: flex;
		flex-wrap: wrap;
		gap: 10px;
		margin-top: 16px;
	}
	.pad .btns {
		margin-top: 8px;
	}
	.btns .pb:not(.pb-small) {
		flex: 1 1 140px;
	}
	.tick {
		color: var(--accent-text);
	}
	.parts summary {
		list-style: none;
		cursor: pointer;
	}
	.parts summary::-webkit-details-marker {
		display: none;
	}
	.parts[open] .chev {
		transform: rotate(180deg);
	}
	.plain-list {
		margin: 0;
		padding: 0;
		list-style: none;
	}
	.plain-list .cell::before {
		content: '';
		position: absolute;
		top: 0;
		right: 16px;
		left: 16px;
		border-top: 0.5px solid var(--sep);
	}
</style>
