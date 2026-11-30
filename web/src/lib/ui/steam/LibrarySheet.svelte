<script lang="ts">
	import { api, del, post } from '#lib/api.ts';
	import { bytes, num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { readLibrary, type InstalledGame } from './library.ts';
	import { steam } from './steam.svelte.ts';

	// Rückwärts-Import of a whole Steam library: this browser runs on the PC with the games. It reads the
	// picked steamapps folder (Steam's appmanifest files say what is installed where), asks Gamestash what
	// each game could bring, and then takes the chosen ones over one after the other, smallest first.
	// Nothing on the PC is written; what is done stays done if the page closes.
	let { open = $bindable(false) }: { open?: boolean } = $props();

	type Survey = { app_id: number; name: string | null; known: boolean; size: number; missing: number; same_version: boolean | null };
	type Plan = { id: string; chunks: number; bytes: number; files: { path: string; chunks: { id: string; offset: number; length: number }[] }[] };
	type Status = { done: number; mismatch: number; too_large: number; failed: number; queued: number; bytes: number };
	type Row = { game: InstalledGame; survey: Survey; picked: boolean };
	type Result = { name: string; taken: number; mismatch: number; error: boolean; nothing: boolean };

	let phase = $state<'intro' | 'reading' | 'list' | 'running' | 'done'>('intro');
	let rows = $state<Row[]>([]);
	let input: HTMLInputElement | undefined = $state();
	let noLibrary = $state(false);
	let results = $state<Result[]>([]);
	let current = $state<{ name: string; index: number; count: number; step: 'prepare' | 'send' | 'build'; sent: number; total: number } | null>(null);
	let abort: AbortController | null = null;
	let session: string | null = null;
	let wake: { release: () => Promise<void> } | null = null;

	$effect(() => {
		if (!open) return;
		phase = 'intro';
		rows = [];
		results = [];
		current = null;
		noLibrary = false;
		return () => stop(false);
	});

	async function picked() {
		if (!input?.files?.length) return;
		phase = 'reading';
		noLibrary = false;
		try {
			const games = (await readLibrary(input.files)).filter((g) => g.complete);
			if (!games.length) {
				noLibrary = true;
				phase = 'intro';
				return;
			}
			const survey = await post<Survey[]>('/api/steam/reverse/survey', { apps: games.map((g) => ({ app_id: g.app_id, depots: g.depots })) });
			const by = new Map(survey.map((s) => [s.app_id, s]));
			rows = games
				.map((game) => {
					const s = by.get(game.app_id) ?? { app_id: game.app_id, name: null, known: false, size: 0, missing: 0, same_version: null };
					return { game, survey: s, picked: s.known && s.missing > 0 && s.same_version !== false };
				})
				.sort((a, b) => rank(a) - rank(b) || a.survey.missing - b.survey.missing || a.game.name.localeCompare(b.game.name));
			phase = 'list';
		} catch (e) {
			ui.fail(e);
			phase = 'intro';
		} finally {
			if (input) input.value = '';
		}
	}

	/** worth taking first, then other versions, then complete ones, then games Gamestash doesn't know */
	const rank = (r: Row) => (!r.survey.known ? 3 : r.survey.missing <= 0 ? 2 : r.survey.same_version === false ? 1 : 0);
	const usable = (r: Row) => r.survey.known && r.survey.missing > 0;

	function rowText(r: Row): string {
		if (!r.survey.known) return t('rev.lib.unknown');
		if (r.survey.missing <= 0) return t('rev.lib.complete');
		const missing = t('rev.lib.missing', { size: bytes(r.survey.missing) });
		return r.survey.same_version === false ? `${missing} · ${t('rev.lib.otherVersion')}` : missing;
	}

	const chosen = $derived(rows.filter((r) => r.picked));
	const chosenBytes = $derived(chosen.reduce((s, r) => s + r.survey.missing, 0));
	const usableRows = $derived(rows.filter(usable));
	const allPicked = $derived(usableRows.length > 0 && usableRows.every((r) => r.picked));

	function toggleAll() {
		const on = !allPicked;
		for (const r of rows) if (usable(r)) r.picked = on;
	}

	// ---------------------------------------------------------------- taking over
	async function run() {
		const list = chosen.map((r) => r.game);
		if (!list.length) return;
		phase = 'running';
		results = [];
		abort = new AbortController();
		const signal = abort.signal;
		try {
			wake = await (navigator as Navigator & { wakeLock?: { request: (t: 'screen') => Promise<{ release: () => Promise<void> }> } }).wakeLock?.request('screen') ?? null;
		} catch {
			/* the PC may go to sleep: then it simply continues when it wakes */
		}
		for (let i = 0; i < list.length && !signal.aborted; i++) {
			const game = list[i];
			current = { name: game.name, index: i, count: list.length, step: 'prepare', sent: 0, total: 0 };
			try {
				results.push(await take(game, signal));
			} catch (e) {
				if (signal.aborted) break;
				results.push({ name: game.name, taken: 0, mismatch: 0, error: true, nothing: false });
				console.warn('reverse import of', game.name, e);
			}
			// the library behind the sheet shows the new numbers as each game is through
			steam.load();
		}
		current = null;
		wake?.release().catch(() => {});
		wake = null;
		if (!signal.aborted) phase = 'done';
	}

	/** one game: the plan from the server, its chunks from the files, until the server built them all */
	async function take(game: InstalledGame, signal: AbortSignal): Promise<Result> {
		const plan = await post<Plan>(`/api/steam/games/${game.app_id}/reverse`);
		session = plan.id;
		try {
			const jobs = plan.files.flatMap((f) => {
				const file = game.files.get(f.path.toLowerCase());
				return file ? f.chunks.map((c) => ({ file, c })) : [];
			});
			if (!plan.chunks || !jobs.length) return { name: game.name, taken: 0, mismatch: 0, error: false, nothing: !plan.chunks };
			current = { ...current!, step: 'send', total: jobs.length };
			let next = 0;
			const worker = async () => {
				while (next < jobs.length && !signal.aborted) {
					const { file, c } = jobs[next++];
					try {
						await fetch(`/api/steam/reverse/${plan.id}/chunks/${c.id}`, {
							method: 'POST',
							headers: { 'X-Gamestash': '1', 'Content-Type': 'application/octet-stream' },
							body: file.slice(c.offset, c.offset + c.length),
							credentials: 'same-origin',
							signal
						});
					} catch {
						if (signal.aborted) return;
					}
					if (current) current.sent++;
				}
			};
			// a few at a time: the browser's connections; the server builds on all its cores behind a queue
			await Promise.all(Array.from({ length: 6 }, worker));
			if (signal.aborted) throw new DOMException('stopped', 'AbortError');
			current = { ...current!, step: 'build' };
			let st = await api<Status>(`/api/steam/reverse/${plan.id}`);
			while (st.queued > 0 && !signal.aborted) {
				await new Promise((r) => setTimeout(r, 800));
				st = await api<Status>(`/api/steam/reverse/${plan.id}`);
			}
			return { name: game.name, taken: st.bytes, mismatch: st.mismatch, error: st.failed > 0 && st.done === 0, nothing: false };
		} finally {
			del(`/api/steam/reverse/${plan.id}`).catch(() => {});
			session = null;
		}
	}

	function stop(close = true) {
		abort?.abort();
		if (session) del(`/api/steam/reverse/${session}`).catch(() => {});
		session = null;
		wake?.release().catch(() => {});
		wake = null;
		if (close) open = false;
	}

	const takenAll = $derived(results.reduce((s, r) => s + r.taken, 0));
	const share = $derived(current && current.total ? current.sent / current.total : 0);
</script>

<Sheet bind:open label={t('rev.lib.title')}>
	{#snippet header()}
		<SheetBar title={t('rev.lib.title')} leading={{ label: phase === 'running' ? t('rev.stop') : t('common.cancel'), run: () => stop() }} />
	{/snippet}
	<div class="body">
		{#if phase === 'intro' || phase === 'reading'}
			<div class="section">
				<div class="group pad">
					<p class="t-sub">{t('rev.lib.intro')}</p>
					<p class="t-foot t-2">{t('rev.lib.where')}</p>
				</div>
				<p class="section-foot warn-text">{t('rev.lib.test')}</p>
			</div>
			<div class="section">
				<input class="hidden" type="file" multiple bind:this={input} onchange={picked} {...{ webkitdirectory: true }} />
				<button class="pb pb-fill wide" onclick={() => input?.click()} disabled={phase === 'reading'}>
					<Glyph name="disk" size={18} weight={2.2} />{phase === 'reading' ? t('rev.lib.reading') : t('rev.lib.pick')}
				</button>
				<p class="section-foot">{t('rev.pickHint')}</p>
				{#if noLibrary}<p class="section-foot warn-text">{t('rev.lib.none')}</p>{/if}
			</div>
		{:else if phase === 'list'}
			<div class="section">
				<div class="section-head">
					<span class="caps">{t('rev.lib.found', { n: num(rows.length) })}</span>
					{#if usableRows.length > 1}<button class="text-btn" onclick={toggleAll}>{allPicked ? t('rev.lib.allOff') : t('rev.lib.all')}</button>{/if}
				</div>
				<ul class="group">
					{#each rows as r (r.game.app_id)}
						<li>
							<button class="cell" style:--inset="56px" disabled={!usable(r)} aria-pressed={r.picked} onclick={() => (r.picked = !r.picked)}>
								<span class="tick" class:on={r.picked}>{#if r.picked}<Glyph name="check" size={14} weight={3} />{/if}</span>
								<span class="grow">
									<span class="b clip">{r.survey.name ?? r.game.name}</span>
									<span class="b t-foot t-2" class:warn-text={r.survey.same_version === false && usable(r)}>{rowText(r)}</span>
								</span>
							</button>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('rev.lib.listFoot')}</p>
			</div>
			<div class="section">
				<button class="pb pb-fill wide" onclick={run} disabled={!chosen.length}>
					{chosen.length ? t('rev.lib.start', { n: num(chosen.length), size: bytes(chosenBytes) }) : t('rev.lib.pickSome')}
				</button>
			</div>
		{:else}
			{#if current}
				<div class="section">
					<div class="group pad">
						<p class="t-foot t-2">{t('rev.lib.step', { i: num(current.index + 1), n: num(current.count) })}</p>
						<p class="strong clip">{current.name}</p>
						<div class="meter" role="progressbar" aria-valuemin="0" aria-valuemax="1" aria-valuenow={share}><span style:width="{share * 100}%"></span></div>
						<p class="t-foot t-2">
							{current.step === 'prepare' ? t('rev.preparing') : current.step === 'build' ? t('rev.lib.building') : t('rev.lib.sending', { done: num(current.sent), total: num(current.total) })}
						</p>
					</div>
					<p class="section-foot">{t('rev.lib.keepOpen')}</p>
				</div>
			{:else if phase === 'done'}
				<div class="section">
					<div class="group pad">
						<p class="strong">{t('rev.lib.done', { n: num(results.length), size: bytes(takenAll) })}</p>
					</div>
				</div>
			{/if}
			{#if results.length}
				<div class="section">
					<ul class="group">
						{#each results as r, i (i)}
							<li>
								<div class="cell" style:--inset="56px">
									<span class="tile-icon" style:background={r.error ? 'var(--tile-red)' : 'var(--tile-green)'}>
										<Glyph name={r.error ? 'alert' : 'check'} size={16} weight={2.6} />
									</span>
									<span class="grow">
										<span class="b clip">{r.name}</span>
										<span class="b t-foot t-2">
											{r.error ? t('rev.lib.failed') : r.nothing ? t('rev.nothing') : t('rev.lib.taken', { size: bytes(r.taken) })}{r.mismatch ? ` · ${t('rev.lib.mismatch', { n: num(r.mismatch) })}` : ''}
										</span>
									</span>
								</div>
							</li>
						{/each}
					</ul>
				</div>
			{/if}
			{#if phase === 'done'}
				<div class="section"><button class="pb pb-fill wide" onclick={() => (open = false)}>{t('common.done')}</button></div>
			{/if}
		{/if}
	</div>
</Sheet>

<style>
	.body {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
	}
	.section {
		margin-bottom: 24px;
	}
	.pad {
		display: grid;
		gap: 8px;
		padding: 16px 20px;
	}
	.strong {
		font-weight: 500;
	}
	.wide {
		width: calc(100% - 32px);
		margin: 0 16px;
		gap: 8px;
	}
	.hidden {
		display: none;
	}
	.tick {
		flex: none;
		display: grid;
		place-items: center;
		width: 24px;
		height: 24px;
		border-radius: 50%;
		box-shadow: inset 0 0 0 1.5px var(--label-3);
		color: #fff;
	}
	.tick.on {
		background: var(--accent);
		box-shadow: none;
	}
	.cell:disabled .tick {
		opacity: 0.35;
	}
	.cell:disabled .clip {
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
		border-radius: 999px;
		background: var(--accent);
		transition: width 0.4s ease;
	}
	.section-head .text-btn {
		margin-left: auto;
	}
</style>
