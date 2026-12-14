<script lang="ts">
	import { api, del, post, put } from '#lib/api.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, serviceName } from '#lib/format.ts';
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
	import { i18n, t, type Key } from '../i18n.svelte.ts';
	import { manage } from '../manage/index.ts';
	import { openJob } from '../prefill/prefill.svelte.ts';
	import type { Mode } from '../steam/steam.svelte.ts';
	import { when } from '../steam/status.ts';
	import { ago, nav, ui } from '../ui.svelte.ts';
	import { coverOf, displayVersion, optionNames, platforms, type PDetail, type POverride, type PPreview } from './platforms.svelte.ts';

	// One Epic or Battle.net game as a page, built like the Steam one: cache state and the one thing to
	// do now on top, "keep up to date" below, the rest behind "Advanced". Loading always shows first what it costs.
	let d = $state<PDetail | null>(null);
	let preview = $state<PPreview | null>(null);
	let previewFor = $state<'load' | 'pending' | null>(null);
	let keep = $state(false);
	let busy = $state(false);
	let checking = $state(false);
	let advanced = $state(false);
	let loadError = $state<string | null>(null);
	const admin = $derived(!!app.user?.is_admin);
	const service = $derived(platforms.service);
	// a Battle.net game added by product code can be taken out again; the known ones are always listed
	const added = $derived(service === 'blizzard' && !!platforms.blizzardProducts?.some((p) => p.code === platforms.gameId));
	const base = $derived(`/api/platforms/${service}/games/${encodeURIComponent(platforms.gameId ?? '')}`);

	let saveQueue = Promise.resolve();
	let saveDepth = 0;
	let needsCheck = false;

	/** `quiet`: a reload in the background, which says nothing when it fails (the next one tries again) */
	async function load(quiet = false) {
		const url = base;
		try {
			const next = await api<PDetail>(url);
			// the page moved on to another game meanwhile, or a settings save is still queued
			if (url !== base || (quiet && saveDepth > 0)) return;
			d = next;
			loadError = null;
		} catch (e) {
			if (!quiet) {
				ui.fail(e);
				if (url === base && !d) loadError = (e as Error)?.message || t('err.generic');
			}
		}
	}

	// while open, the numbers follow downloads, deletes and new versions as they happen
	$effect(() => {
		if (!platforms.gameOpen) return;
		return cache.onChange(['games', 'jobs'], () => {
			if (platforms.gameOpen && platforms.gameId !== null) load(true);
		});
	});

	$effect(() => {
		if (!platforms.gameOpen || platforms.gameId === null) return;
		d = null;
		loadError = null;
		saveDepth = 0;
		needsCheck = false;
		preview = null;
		previewFor = null;
		load().then(fillIn);
	});

	function retry() {
		if (platforms.gameId === null) return;
		loadError = null;
		load().then(fillIn);
	}

	// checked before languages and parts were kept (or by an older version): worked out again once, quietly;
	// the file lists are in the cache by then, so this costs no download
	let filled: string | null = null;
	async function fillIn() {
		if (!d || !admin || !d.checked || filled === base || d.parts || (d.options && !d.options_guessed)) return;
		filled = base;
		try {
			await post(`${base}/check`);
			await load(true);
		} catch {
			/* "Genau prüfen" is still there */
		}
	}

	const g = $derived(d?.game);
	const known = $derived(!!g && (g.size > 0 || !!d?.checked));
	const st = $derived(g ? cacheLine(g, known ? undefined : t('plat.st.unknown')) : null);
	const own = $derived<POverride>(d?.override ?? {});
	const job = $derived(g ? openJob(service, g.id) : null);
	// Battle.net and Riot don't say who played when
	const MODES: Mode[] = $derived(service === 'epicgames' ? ['auto', 'played', 'ask', 'never'] : ['auto', 'ask', 'never']);
	const modeText = (m: Mode) => t(`steam.mode.${m}` as Key);
	const textOf = (m: Mode) => (m === 'auto' || m === 'played' ? `plat.mode.${m}Text` : `steam.mode.${m}Text`) as Key;
	/** something is left to load, or nobody knows yet */
	const missing = $derived(!!st && (st.tone !== 'good' || !known));

	async function refresh() {
		await load();
		platforms.load(service);
	}

	async function check() {
		checking = true;
		try {
			await post(`${base}/check`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		} finally {
			checking = false;
		}
	}

	async function askPreview(kind: 'load' | 'pending', keepIt = false) {
		previewFor = kind;
		keep = keepIt;
		preview = null;
		busy = true;
		try {
			preview = await api<PPreview>(`${base}/preview`);
			await load();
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
					? await post<{ job: number | null; staged: boolean }>(`${base}/pending`)
					: await post<{ job: number | null; staged: boolean }>(`${base}/load`, { follow: !g.follow && keep });
			ui.say(r.staged ? t('plat.g.stagedNow') : r.job === null ? t('steam.g.alreadyThere') : t('steam.g.queued', { game: g.name }));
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
		if (on) {
			// something left to load: first what it costs
			if (previewFor === 'load') return void (keep = true);
			if (missing) return askPreview('load', true);
			try {
				await put(`${base}/follow`, { follow: true });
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
			const r = await put<{ cancelled: number }>(`${base}/follow`, { follow: false });
			ui.say(r?.cancelled ? t('steam.g.unfollowedStopped') : t('steam.g.unfollowed'));
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function skipPending() {
		try {
			await del(`${base}/pending`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	async function dismiss() {
		try {
			await post(`${base}/dismiss`);
			await refresh();
		} catch (e) {
			ui.fail(e);
		}
	}

	// each setting on its own: what isn't set here follows all games of the platform
	// One save after the other, so an older answer never overwrites a newer choice; check runs once at the end.
	function save(o: POverride, recheck = false) {
		if (!d) return;
		const url = base;
		const svc = service;
		const body = $state.snapshot(o);
		if (recheck) needsCheck = true;
		saveDepth++;
		saveQueue = saveQueue.then(async () => {
			try {
				await put(`${url}/settings`, body);
			} catch (e) {
				ui.fail(e);
			} finally {
				if (url !== base) {
					platforms.load(svc);
					return;
				}
				saveDepth--;
				if (saveDepth === 0) {
					const runCheck = needsCheck;
					needsCheck = false;
					if (runCheck) {
						checking = true;
						try {
							await post(`${url}/check`);
						} catch (e) {
							ui.fail(e);
						} finally {
							if (url === base) checking = false;
						}
					}
					if (url === base) await refresh();
					else platforms.load(svc);
				}
			}
		});
	}
	function patch(p: POverride, recheck = false) {
		if (!d) return;
		const nextOverride = { ...own, ...p };
		const nextSettings = {
			...d.settings,
			...(p.update_mode !== undefined ? { update_mode: p.update_mode } : {}),
			...(p.played_days !== undefined ? { played_days: p.played_days } : {}),
			...(p.choices !== undefined ? { choices: p.choices } : {})
		};
		d = { ...d, override: nextOverride, settings: nextSettings };
		save(nextOverride, recheck);
	}
	function reset(...keys: (keyof POverride)[]) {
		if (!d) return;
		const wasKnown = known;
		const o: POverride = { ...own };
		for (const k of keys) delete o[k];
		d = { ...d, override: o };
		save(o, keys.includes('choices') && wasKnown);
	}

	// a choice shows at once; once saved, the size is worked out again for it (the file lists are cached by then)
	function toggleOption(id: string) {
		if (!d?.options) return;
		const cur = d.options.filter((o) => o.selected).map((o) => o.id);
		const next = cur.includes(id) ? cur.filter((x) => x !== id) : [...cur, id];
		// Battle.net, Riot and Ubisoft always install one language: the last one stays
		if (service === 'uplay') {
			if (!next.some((x) => x !== 'optional')) return;
		} else if (next.length === 0 && service !== 'epicgames') {
			return;
		}
		const wasKnown = known;
		d = { ...d, options: d.options.map((o) => (o.id === id ? { ...o, selected: !o.selected } : o)) };
		patch({ choices: next }, wasKnown);
	}
	// by name, as people look for them; the platform's order is by code
	const sortedOptions = $derived(
		(d?.options ?? []).slice().sort((a, b) => (optionName[a.id] ?? a.label).localeCompare(optionName[b.id] ?? b.label, i18n.locale))
	);
	const optionName = $derived(
		d?.options ? optionNames(d.options.map((o) => o.id), i18n.lang, Object.fromEntries(d.options.map((o) => [o.id, o.id === 'optional' && service === 'uplay' ? t('plat.g.optional') : o.label]))) : {}
	);

	async function drop() {
		if (!g) return;
		try {
			await del(`/api/blizzard/products/${encodeURIComponent(g.id)}`);
			platforms.gameOpen = false;
			platforms.load(service);
			platforms.loadBlizzardProducts();
		} catch (e) {
			ui.fail(e);
		}
	}

	const sub = $derived.by(() => {
		if (!g) return '';
		const x = [serviceName(service)];
		if (g.owners.length) x.push(t('plat.g.owners', { names: g.owners.join(', ') }));
		if (g.last_played) x.push(t('steam.g.played', { ago: ago(g.last_played) }));
		return x.join(' · ');
	});

	// the one thing to do now, and a line about it
	const hero = $derived.by((): { actions: Action[]; note: string; noteAction?: { label: string; run: () => void } } => {
		if (!g || previewFor) return { actions: [], note: '' };
		const checkAction: Action = { label: checking ? t('steam.g.checking') : t('plat.g.check'), run: check, disabled: checking };
		if (!admin) return { actions: known ? [] : [checkAction], note: g.follow ? t('steam.g.keptForAll') : g.gone ? t('plat.g.gone') : '' };
		if (g.pending)
			return {
				actions: [
					{ label: `${t('steam.g.loadUpdate')} · ${bytes(g.pending.bytes)}`, run: () => askPreview('pending'), fill: true },
					{ label: t('steam.g.skipUpdate'), run: skipPending }
				],
				note: t('steam.g.pendingText', { ago: ago(g.pending.detected_at) })
			};
		const actions: Action[] = missing ? [{ label: t('steam.g.load'), run: () => askPreview('load', g.follow), fill: true }] : [];
		if (!known) actions.push(checkAction);
		if (g.gone) return { actions, note: t('plat.g.gone') };
		if (g.staged) return { actions, note: t('plat.g.stagedText') };
		if (g.mark === 'new') return { actions, note: t('steam.g.newText'), noteAction: { label: t('steam.g.dismiss'), run: dismiss } };
		return { actions, note: '' };
	});

	const summary = $derived.by(() => {
		if (!d) return '';
		const x = [known ? t('plat.g.recheck') : t('plat.g.check')];
		if (admin && d.options?.length) x.push(t('steam.g.custom'));
		if (d.parts?.length || admin) x.push(t('plat.g.parts'));
		return x.join(', ');
	});

	let scrollY = $state(0);
	let nameEl: HTMLElement | undefined = $state();
	const close = () => (platforms.gameOpen = false);
</script>

<Sheet bind:open={platforms.gameOpen} bind:scrollY label={g?.name ?? t('tab.games')}>
	{#snippet header()}
		<SheetBar
			title={g?.name ?? ''}
			titleShown={!nameEl || scrollY > nameEl.offsetTop + nameEl.offsetHeight - 60}
		/>
	{/snippet}
	{#if d && g && st}
		<div class="game">
			<GameHero
				cover={coverOf(g)}
				name={g.name}
				{sub}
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
						...(preview?.staged ? [t('plat.g.stagedText')] : []),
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
					modes={MODES}
					{textOf}
					onfollow={setFollow}
					onmode={(m, n) => patch({ update_mode: m, played_days: n })}
					onreset={() => reset('update_mode', 'played_days')}
				/>
			{/if}

			<Advanced bind:open={advanced} {summary}>
				<section class="section">
					<div class="group">
						<button class="cell" onclick={check} disabled={checking}>
							<span class="tile-icon" style:background="var(--tile-blue)"><Glyph name="refresh" size={17} weight={2.3} /></span>
							<span class="grow">
								<span class="b tintc">{checking ? t('steam.g.checking') : known ? t('plat.g.recheck') : t('plat.g.check')}</span>
								{#if known}
									<span class="b t-foot t-2">
										{g.exact ? t('steam.g.exact') : t('steam.g.estimate')}{#if d.version}{' · '}{t('plat.g.version', { v: displayVersion(service, d.version) })}{/if}{#if g.checked_at}{' · '}{t('steam.g.updated', { when: when(g.checked_at) })}{/if}
									</span>
								{/if}
							</span>
						</button>
					</div>
					{#if !known}<p class="section-foot">{t('plat.g.checkFirst')}</p>{/if}
				</section>

				{#if admin && d.options && d.options.length}
					<section class="section">
						<SetHead label={t(`plat.g.options.${service}` as Key)} own={own.choices != null} onreset={() => reset('choices')} />
						<ul class="group">
							{#each sortedOptions as o (o.id)}
								<li>
									<button class="cell" role="checkbox" aria-checked={o.selected} onclick={() => toggleOption(o.id)}>
										<span class="grow">
											<span class="b">{optionName[o.id] ?? o.label}</span>
											{#if o.size > 0}<span class="b t-foot t-2">{bytes(o.size)}</span>{/if}
										</span>
										{#if o.selected}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
									</button>
								</li>
							{/each}
						</ul>
						<p class="section-foot">{#if d.options_guessed}{`${t('plat.g.optionsGuessed')} `}{/if}{t(`plat.g.optionsFoot.${service}` as Key)}</p>
					</section>
				{/if}

				{#if d.parts && d.parts.length}
					<section class="section">
						<details class="group parts">
							<summary class="cell">
								<span class="grow">{t('plat.g.parts')}</span>
								<span class="value">{bytes(d.parts.reduce((a, x) => a + x.size, 0))}</span>
								<span class="chev"><Glyph name="chevronDown" size={18} weight={2.4} /></span>
							</summary>
							<ul class="plain-list">
								{#each d.parts as p, i (i)}
									<li class="cell"><span class="grow">{p.name}</span><span class="value t-sub">{bytes(p.size)}</span></li>
								{/each}
							</ul>
						</details>
					</section>
				{:else if admin}
					<section class="section"><p class="section-foot first">{t('plat.g.unplanned')}</p></section>
				{/if}
			</Advanced>

			{#if admin && (g.cached > 0 || added)}
				<section class="section">
					<div class="group">
						{#if g.cached > 0}
							<button class="cell center" onclick={() => manage.confirmDelete({ service, game: g.id }, g.name, { done: () => refresh() })}>
								<span class="grow danger">{t('steam.g.remove')}</span>
							</button>
						{/if}
						{#if added}
							<button class="cell center" onclick={drop}><span class="grow danger">{t('plat.g.drop')}</span></button>
						{/if}
					</div>
					{#if g.follow && g.cached > 0}<p class="section-foot">{t('steam.g.removeFollow')}</p>{/if}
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
		<div class="game"><p class="t-sub t-2 wait">{t('plat.loading')}</p></div>
	{/if}
</Sheet>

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
	.first {
		padding-top: 0;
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
