<script lang="ts">
	import { api, del, post } from '#lib/api.ts';
	import { bytes, num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { readLibrary, type InstalledGame } from './library.ts';
	import ReverseProgress from './ReverseProgress.svelte';
	import { reverse } from './reverse.svelte.ts';

	// Rückwärts-Import of a whole Steam library: this browser runs on the PC with the games. It reads the
	// picked steamapps folder (Steam's appmanifest files say what is installed where), asks Gamestash what
	// each game could bring, and then takes the chosen ones over one after the other, smallest first.
	// Nothing on the PC is written; what is done stays done if the page closes.
	let { open = $bindable(false) }: { open?: boolean } = $props();

	type Survey = { app_id: number; name: string | null; known: boolean; size: number; missing: number; same_version: boolean | null };
	type Row = { game: InstalledGame; survey: Survey; picked: boolean };

	let phase = $state<'intro' | 'reading' | 'list'>('intro');
	let rows = $state<Row[]>([]);
	let input: HTMLInputElement | undefined = $state();
	let noLibrary = $state(false);

	// closing the sheet doesn't stop a run: it goes on, and shows on the Downloads tab
	$effect(() => {
		if (!open) return;
		phase = 'intro';
		rows = [];
		noLibrary = false;
	});
	const busy = $derived(reverse.running || reverse.results.length > 0);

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
	function run() {
		const list = chosen.map((r) => ({ app_id: r.game.app_id, name: r.survey.name ?? r.game.name, files: [r.game.files] }));
		if (!list.length) return;
		reverse.start(list);
		rows = [];
		phase = 'intro';
	}
</script>

<Sheet bind:open label={t('rev.lib.title')}>
	{#snippet header()}
		<SheetBar title={t('rev.lib.title')} confirm={{ label: t('common.done'), run: () => (open = false) }} />
	{/snippet}
	<div class="body">
		{#if busy}
			<ReverseProgress />
			{#if !reverse.running}
				<div class="section"><button class="pb pb-gray wide" onclick={() => reverse.reset()}>{t('rev.lib.another')}</button></div>
			{/if}
		{:else if phase === 'intro' || phase === 'reading'}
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
	.section-head .text-btn {
		margin-left: auto;
	}
</style>
