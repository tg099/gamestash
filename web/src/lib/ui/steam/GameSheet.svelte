<script lang="ts">
	import { api, del, post, put } from '#lib/api.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, num } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import Advanced from '../game/Advanced.svelte';
	import GameHero from '../game/GameHero.svelte';
	import KeepSection from '../game/KeepSection.svelte';
	import LoadPreview from '../game/LoadPreview.svelte';
	import SetHead from '../game/SetHead.svelte';
	import { cacheLine, type Action } from '../game/game.ts';
	import { t, type Key } from '../i18n.svelte.ts';
	import { manage } from '../manage/index.ts';
	import { openJob, prefill } from '../prefill/prefill.svelte.ts';
	import { ago, nav, ui } from '../ui.svelte.ts';
	import ReverseSheet from './ReverseSheet.svelte';
	import { languageName, steam, type Detail, type Mode, type Override, type Preview } from './steam.svelte.ts';
	import { when } from './status.ts';

	// One Steam game as a page: how much of it is cached and the one thing to do now on top, whether
	// Gamestash keeps it up to date below, everything else (own languages, version, DLC, parts, taking it
	// from a PC) behind "Advanced". Loading always shows first what it costs.
	let d = $state<Detail | null>(null);
	let preview = $state<Preview | null>(null);
	/** the cost shown before loading: the game, or the update waiting for a decision */
	let previewFor = $state<'load' | 'pending' | null>(null);
	/** loading from the preview also keeps the game up to date */
	let keep = $state(false);
	let busy = $state(false);
	let checking = $state(false);
	let advanced = $state(false);
	let loadError = $state<string | null>(null);
	const admin = $derived(!!app.user?.is_admin);

	let revOpen = $state(false);
	let rev = $state<{ imported: number; served: number; accepted: number; rejected: number } | null>(null);

	let saveQueue = Promise.resolve();
	let saveDepth = 0;

	/** `quiet`: a reload in the background, which says nothing when it fails (the next one tries again) */
	async function load(id: number, quiet = false) {
		try {
			const next = await api<Detail>(`/api/steam/games/${id}`);
			// the page moved on to another game meanwhile, or a settings save is still queued
			if (steam.gameId !== id || (quiet && saveDepth > 0)) return;
			d = next;
			loadError = null;
			if (app.user?.is_admin) {
				const r = await api<typeof rev>(`/api/steam/games/${id}/reverse`);
				if (steam.gameId === id) rev = r;
			}
		} catch (e) {
			if (!quiet) {
				ui.fail(e);
				if (steam.gameId === id && !d) loadError = (e as Error)?.message || t('err.generic');
			}
		}
	}

	// while open, the numbers follow downloads, deletes and new versions as they happen
	$effect(() => {
		if (!steam.gameOpen) return;
		return cache.onChange(['games', 'jobs'], () => {
			if (steam.gameOpen && steam.gameId !== null) load(steam.gameId, true);
		});
	});

	$effect(() => {
		if (!steam.gameOpen || steam.gameId === null) return;
		const id = steam.gameId;
		d = null;
		loadError = null;
		saveDepth = 0;
		rev = null;
		preview = null;
		previewFor = null;
		load(id);
	});

	function retry() {
		if (steam.gameId === null) return;
		loadError = null;
		load(steam.gameId);
	}

	const g = $derived(d?.game);
	const st = $derived(g ? cacheLine(g) : null);
	const own = $derived<Override>(d?.override ?? {});
	const job = $derived(g ? openJob('steam', g.app_id) : null);

	async function refresh() {
		if (steam.gameId !== null) await load(steam.gameId);
		steam.load();
	}

	/** a delete from this page is through: its numbers, if it still shows that game, and the library */
	function deleted(id: number) {
		if (steam.gameOpen && steam.gameId === id) load(id);
		steam.load();
	}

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

	async function askPreview(kind: 'load' | 'pending', keepIt = false) {
		if (!g) return;
		previewFor = kind;
		keep = keepIt;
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
					: await post<{ job: number | null; later?: boolean }>(`/api/steam/games/${g.app_id}/load`, { follow: !g.follow && keep });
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
		if (!g || !st) return;
		if (on) {
			// something left to load: first what it costs
			if (previewFor === 'load') return void (keep = true);
			if (st.tone !== 'good') return askPreview('load', true);
			try {
				await put(`/api/steam/games/${g.app_id}/follow`, { follow: true });
				ui.say(t('steam.g.keptForAll'));
				await refresh();
			} catch (e) {
				ui.fail(e);
			}
			return;
		}
		// only switched on in the preview so far
		if (!g.follow) return void (keep = false);
		try {
			const r = await put<{ cancelled: number }>(`/api/steam/games/${g.app_id}/follow`, { follow: false });
			ui.say(r?.cancelled ? t('steam.g.unfollowedStopped') : t('steam.g.unfollowed'));
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function toggleIgnoreGameMode(ignore: boolean) {
		if (!g) return;
		try {
			await steam.ignoreGameMode(g.app_id, ignore);
			ui.say(t(ignore ? 'steam.gm.ignoredToast' : 'steam.gm.unignoredToast', { game: g.name }));
			await Promise.all([refresh(), prefill.load()]);
		} catch (e) {
			ui.fail(e);
			await refresh();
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
	// Each setting on its own: what isn't set here follows all games (Steam → settings).
	// One save after the other, so an older answer never overwrites a newer choice.
	function save(o: Override) {
		if (!g) return;
		const id = g.app_id;
		const body = $state.snapshot(o);
		saveDepth++;
		saveQueue = saveQueue.then(async () => {
			try {
				await put(`/api/steam/games/${id}/settings`, body);
			} catch (e) {
				ui.fail(e);
			} finally {
				if (steam.gameId === id) {
					saveDepth--;
					if (saveDepth === 0) await refresh();
				} else {
					steam.load();
				}
			}
		});
	}
	function patch(p: Override) {
		if (!d) return;
		const nextOverride = { ...own, ...p };
		const nextSettings = {
			...d.settings,
			...(p.update_mode !== undefined ? { update_mode: p.update_mode } : {}),
			...(p.played_days !== undefined ? { played_days: p.played_days } : {}),
			...(p.branch !== undefined ? { branch: p.branch } : {}),
			...(p.languages !== undefined ? { languages: p.languages } : {}),
			...(p.os !== undefined ? { os: p.os } : {}),
			...(p.dlcs !== undefined ? { dlcs: p.dlcs } : {})
		};
		d = { ...d, override: nextOverride, settings: nextSettings };
		save(nextOverride);
	}
	function reset(...keys: (keyof Override)[]) {
		if (!d) return;
		const o: Override = { ...own };
		for (const k of keys) delete o[k];
		d = { ...d, override: o };
		save(o);
	}

	function toggleLang(l: string) {
		if (!d) return;
		const has = d.settings.languages.includes(l);
		patch({ languages: has ? d.settings.languages.filter((x) => x !== l) : [...d.settings.languages, l] });
	}
	const OS = ['windows', 'linux', 'macos'];
	function toggleOs(o: string) {
		if (!d) return;
		const cur = d.settings.os;
		const next = cur.includes(o) ? cur.filter((x) => x !== o) : [...cur, o];
		if (next.length) patch({ os: next });
	}
	function toggleDlc(id: number, on: boolean) {
		if (!d) return;
		const owned = d.dlcs.filter((x) => x.owned).map((x) => x.app_id);
		const cur = d.settings.dlcs ?? owned;
		const next = on ? [...new Set([...cur, id])] : cur.filter((x) => x !== id);
		d = { ...d, dlcs: d.dlcs.map((x) => (x.app_id === id ? { ...x, selected: on } : x)) };
		patch({ dlcs: next.length === owned.length && owned.every((x) => next.includes(x)) ? null : next });
	}

	const modeText = (m: Mode) => t(`steam.mode.${m}` as Key);
	const branches = $derived((d?.branches ?? []).filter((b) => !b.password_required));
	const ownedDlcs = $derived((d?.dlcs ?? []).filter((x) => x.owned && x.has_content));
	const myRequest = $derived(d?.requests.find((r) => r.user_id === app.user?.id && r.status !== 'denied'));
	const openRequests = $derived((d?.requests ?? []).some((r) => r.status === 'pending'));
	/** taking it from a PC: while something is missing, or to see and undo what was taken over */
	const reverseShown = $derived(admin && !!st && (st.tone !== 'good' || (rev?.imported ?? 0) > 0));

	const sub = $derived.by(() => {
		if (!g) return '';
		const owners = g.owners.map((o) => (o.family ? t('steam.g.family', { name: o.name }) : o.name));
		if (g.last_played) owners.push(t('steam.g.played', { ago: ago(g.last_played) }));
		return owners.join(' · ');
	});
	const tags = $derived.by(() => {
		const x: { text: string; cls: string }[] = [];
		if (g?.blocking) x.push({ text: t('steam.b.playing'), cls: 'accent' });
		if (g?.ignore_game_mode) x.push({ text: t('steam.b.gmIgnored'), cls: '' });
		if (g?.preload) x.push({ text: t('steam.b.preload'), cls: 'accent' });
		return x;
	});

	// the one thing to do now, and a line about it
	const hero = $derived.by((): { actions: Action[]; note: string; noteAction?: { label: string; run: () => void } } => {
		if (!g || !st || previewFor) return { actions: [], note: '' };
		if (admin) {
			if (g.pending)
				return {
					actions: [
						{ label: `${t('steam.g.loadUpdate')} · ${bytes(g.pending.bytes)}`, run: () => askPreview('pending'), fill: true },
						{ label: t('steam.g.skipUpdate'), run: skipPending }
					],
					note: t('steam.g.pendingText', { ago: ago(g.pending.detected_at) })
				};
			const actions: Action[] = st.tone !== 'good' ? [{ label: t('steam.g.load'), run: () => askPreview('load', g.follow), fill: true }] : [];
			if (g.mark === 'suggested' || g.mark === 'new')
				return { actions, note: g.mark === 'new' ? t('steam.g.newText') : t('steam.g.suggestedText'), noteAction: { label: t('steam.g.dismiss'), run: dismiss } };
			return { actions, note: '' };
		}
		if (g.follow) return { actions: [], note: t('steam.g.keptForAll') };
		if (myRequest) {
			const at = ago(myRequest.created_at);
			if (myRequest.status === 'approved') return { actions: [], note: `${t('steam.b.approved')} · ${at}` };
			return { actions: [], note: `${t('steam.g.waiting')} · ${at}`, noteAction: { label: t('steam.g.withdraw'), run: () => withdraw(myRequest.id) } };
		}
		if (st.tone === 'good') return { actions: [], note: '' };
		return { actions: [{ label: t('steam.g.request'), run: request, fill: true, disabled: busy }], note: t('steam.g.requestText', { size: bytes(g.size) }) };
	});

	const summary = $derived.by(() => {
		if (!d) return '';
		const x = [t('steam.g.check')];
		if (admin) x.push(t('steam.g.custom'));
		if (d.depots.length) x.push(t('plat.g.parts'));
		if (reverseShown) x.push(t('rev.cell'));
		if (admin && d.requests.length && !openRequests) x.push(t('steam.g.requests'));
		return x.join(', ');
	});

	// the name sits under the artwork; the bar only shows it once that has scrolled under the bar
	// (offsetTop counts from the page's top, the bar is about 60px tall)
	let scrollY = $state(0);
	let nameEl: HTMLElement | undefined = $state();
	const close = () => (steam.gameOpen = false);
</script>

{#snippet requestList()}
	{#if d}
		<section class="section">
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
		</section>
	{/if}
{/snippet}

<Sheet bind:open={steam.gameOpen} bind:scrollY label={g?.name ?? t('tab.games')}>
	{#snippet header()}
		<SheetBar
			title={g?.name ?? ''}
			titleShown={!nameEl || scrollY > nameEl.offsetTop + nameEl.offsetHeight - 60}
		/>
	{/snippet}
	{#if d && g && st}
		<div class="game">
			<GameHero
				cover={g}
				name={g.name}
				{sub}
				{tags}
				status={st}
				size={g.size}
				cached={g.cached}
				{job}
				onjob={() => {
					close();
					nav.select('downloads');
				}}
				actions={hero.actions}
				note={hero.note}
				noteAction={hero.noteAction}
				bind:nameEl
			/>

			{#if previewFor}
				<LoadPreview
					title={previewFor === 'pending' ? t('steam.g.previewUpdate') : t('steam.g.load')}
					{preview}
					notes={[
						...(preview && !preview.exact ? [t('steam.g.previewRough')] : []),
						...(previewFor === 'load' && keep && !g.follow ? [t('steam.g.followText', { mode: modeText(d.settings.update_mode) })] : [])
					]}
					go={previewFor === 'load' && keep && !g.follow ? t('steam.g.followGo') : t('steam.g.loadGo')}
					{busy}
					ongo={go}
					oncancel={() => (previewFor = null)}
				>
					{#if previewFor === 'load' && !g.follow}
						<div class="cell">
							<span class="grow">{t('steam.g.keepToo')}</span>
							<Switch bind:checked={keep} label={t('steam.g.keepToo')} />
						</div>
					{/if}
				</LoadPreview>
			{/if}

			<!-- while the preview asks the same, its switch stands in for this one -->
			{#if admin && !(previewFor === 'load' && !g.follow)}
				<KeepSection
					follow={g.follow}
					mode={d.settings.update_mode}
					days={d.settings.played_days}
					own={own.update_mode != null}
					onfollow={setFollow}
					onmode={(m, n) => patch({ update_mode: m, played_days: n })}
					onreset={() => reset('update_mode', 'played_days')}
				/>
			{/if}

			{#if admin}
				<section class="section">
					<div class="group">
						<div class="cell">
							<span class="grow">
								<span class="b">{t('steam.g.gmIgnore')}</span>
								<span class="b t-foot t-2">{t('steam.g.gmIgnoreText')}</span>
							</span>
							<Switch bind:checked={() => g.ignore_game_mode, toggleIgnoreGameMode} label={t('steam.g.gmIgnore')} />
						</div>
					</div>
				</section>
			{/if}

			{#if admin && openRequests}{@render requestList()}{/if}

			<Advanced bind:open={advanced} {summary}>
				<section class="section">
					<div class="group">
						<button class="cell" onclick={check} disabled={checking}>
							<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="refresh" size={17} weight={2.3} /></span>
							<span class="grow">
								<span class="b tintc">{checking ? t('steam.g.checking') : t('steam.g.check')}</span>
								<span class="b t-foot t-2">
									{g.exact ? t('steam.g.exact') : t('steam.g.estimate')}{#if d.build_id}{' · '}{t('steam.g.build', { build: d.build_id })}{/if}{#if d.updated}{' · '}{t('steam.g.updated', { when: when(d.updated) })}{/if}{#if d.settings.branch !== 'public'}{' · '}{t('steam.g.branch', { branch: d.settings.branch })}{/if}
								</span>
							</span>
						</button>
					</div>
					{#if !g.exact}<p class="section-foot">{t('steam.g.checkHint')}</p>{/if}
				</section>

				{#if admin && d.languages.length}
					<section class="section">
						<SetHead label={t('steam.set.languages')} own={own.languages != null} onreset={() => reset('languages')} />
						<div class="group picks" role="group" aria-label={t('steam.set.languages')}>
							{#each d.languages as l (l)}
								<button class="pick" aria-pressed={d.settings.languages.includes(l)} onclick={() => toggleLang(l)}>{languageName(l)}</button>
							{/each}
						</div>
						<p class="section-foot">{t('steam.g.langFoot')}</p>
					</section>
				{/if}

				{#if admin}
					<section class="section">
						<SetHead label={t('steam.set.os')} own={own.os != null} onreset={() => reset('os')} />
						<div class="group picks" role="group" aria-label={t('steam.set.os')}>
							{#each OS as o (o)}
								<button class="pick" aria-pressed={d.settings.os.includes(o)} onclick={() => toggleOs(o)}>{t(`steam.os.${o}` as Key)}</button>
							{/each}
						</div>
					</section>
				{/if}

				{#if admin && branches.length > 1}
					<section class="section">
						<SetHead label={t('steam.g.branches')} own={!!own.branch} onreset={() => reset('branch')} />
						<ul class="group">
							{#each branches as b (b.name)}
								<li>
									<button class="cell" role="radio" aria-checked={d.settings.branch === b.name} onclick={() => patch({ branch: b.name })}>
										<span class="grow">
											<span class="b">{b.name === 'public' ? t('steam.g.public') : b.name}</span>
											{#if b.description || b.time_updated}<span class="b t-foot t-2">{b.description ?? ''}{b.description && b.time_updated ? ' · ' : ''}{b.time_updated ? ago(b.time_updated) : ''}</span>{/if}
										</span>
										{#if d.settings.branch === b.name}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
									</button>
								</li>
							{/each}
						</ul>
					</section>
				{/if}

				{#if admin && ownedDlcs.length}
					<section class="section">
						<SetHead label={t('steam.g.dlcs')} own={own.dlcs != null} onreset={() => reset('dlcs')} />
						<details class="group parts">
							<summary class="cell">
								<span class="grow">{t('steam.g.dlcsOn', { n: ownedDlcs.filter((x) => x.selected).length, total: ownedDlcs.length })}</span>
								<span class="chev"><Glyph name="chevronDown" size={18} weight={2.4} /></span>
							</summary>
							<ul class="plain-list">
								{#each ownedDlcs as x (x.app_id)}
									<li class="cell">
										<span class="grow">{x.name}</span>
										<Switch bind:checked={() => x.selected, (v) => toggleDlc(x.app_id, v)} label={x.name} />
									</li>
								{/each}
							</ul>
						</details>
						<p class="section-foot">{t('steam.g.dlcFoot')}</p>
					</section>
				{/if}

				{#if d.depots.length}
					<section class="section">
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
											<span class="b">{x.dlc_name ?? x.name ?? (x.shared ? t('steam.g.redist') : t('steam.g.depot', { id: x.depot_id }))}</span>
											<span class="b t-foot t-2">
												{t('steam.g.depot', { id: x.depot_id })}{x.language ? ` · ${languageName(x.language)}` : ''}{x.shared ? ` · ${t('steam.g.shared')}` : ''}{x.branch !== 'public' ? ` · ${x.branch}` : ''}
											</span>
										</span>
										<span class="value t-sub">{bytes(x.download)}</span>
									</li>
								{/each}
							</ul>
						</details>
					</section>
				{/if}

				{#if reverseShown}
					<section class="section">
						<div class="group">
							{#if st.tone !== 'good'}
								<button class="cell" onclick={() => (revOpen = true)}>
									<span class="tile-icon" style:background="var(--tile-indigo)"><Glyph name="monitor" size={18} weight={2.2} /></span>
									<span class="grow">
										<span class="b tintc">{t('rev.cell')}</span>
										<span class="b t-foot t-2">{t('rev.cellText')}</span>
									</span>
									<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
								</button>
							{/if}
							{#if rev && rev.imported > 0}
								<div class="cell">
									<span class="grow">
										<span class="b t-sub">{t('rev.stats', { n: num(rev.imported), served: num(rev.served), ok: num(rev.accepted), bad: num(rev.rejected) })}</span>
										{#if rev.rejected > 0}<span class="b t-foot warn-text">{t('rev.rejected')}</span>{/if}
									</span>
								</div>
								<button class="cell" onclick={undoReverse}><span class="grow tintc">{t('rev.undo')}</span></button>
							{/if}
						</div>
					</section>
				{/if}

				{#if admin && d.requests.length && !openRequests}{@render requestList()}{/if}
			</Advanced>

			{#if admin && g.cached > 0}
				<!-- deleting goes through storage management: same preview (space, time to download again) and job -->
				<section class="section">
					<div class="group">
						<button class="cell center" onclick={() => manage.confirmDelete({ service: 'steam', game: String(g.app_id) }, g.name, { done: () => deleted(g.app_id) })}>
							<span class="grow danger">{t('steam.g.remove')}</span>
						</button>
					</div>
					{#if g.follow}<p class="section-foot">{t('steam.g.removeFollow')}</p>{/if}
				</section>
			{/if}
		</div>
	{:else if loadError}
		<div class="game">
			<div class="wait">
				<p class="t-sub t-2">{loadError}</p>
				<button class="pb pb-gray retry" onclick={retry}>{t('steam.link.again')}</button>
			</div>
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
		container: game / inline-size;
		padding: 8px 0 calc(var(--safe-bottom) + 32px);
	}
	.wait {
		padding: 24px;
		text-align: center;
	}
	.retry {
		margin-top: 16px;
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
	.parts .chev {
		transition: transform 240ms var(--ease);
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
