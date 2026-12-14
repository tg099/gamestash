<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { prefill } from '../prefill/prefill.svelte.ts';
	import { nav, ui } from '../ui.svelte.ts';
	import { steam, type IgnoredGame } from './steam.svelte.ts';

	// Settings → Internet connection (admins): Steam games that never pause downloads in game mode.
	let { active }: { active: boolean } = $props();

	let list = $state<IgnoredGame[]>([]);
	let query = $state('');
	let busy = $state(false);

	async function loadList() {
		try {
			list = await steam.ignoredGames();
		} catch {
			/* shown as before */
		}
	}

	$effect(() => {
		if (!active) return;
		loadList();
		if (!steam.library) steam.load();
		if (!steam.accounts) steam.loadAccounts();
	});

	const ignoredIds = $derived(new Set(list.map((g) => g.app_id)));
	const q = $derived(query.trim());
	const directId = $derived.by(() => {
		if (!/^\d+$/.test(q)) return null;
		const n = Number(q);
		return Number.isSafeInteger(n) && n > 0 && n <= 4294967295 ? n : null;
	});
	const alreadyIgnored = $derived(directId !== null && ignoredIds.has(directId));
	const canAddDirect = $derived(directId !== null && !alreadyIgnored);

	const matches = $derived.by(() => {
		if (!q) return [];
		const needle = q.toLowerCase();
		const games = steam.library?.games ?? [];
		return games
			.filter((g) => !ignoredIds.has(g.app_id) && (g.name.toLowerCase().includes(needle) || String(g.app_id).startsWith(needle)))
			.slice(0, 6);
	});

	const ignoredAccounts = $derived((steam.accounts ?? []).filter((a) => a.ignore_game_mode));

	const labelOf = (appId: number, name: string | null | undefined) => name?.trim() || t('steam.gm.appFallback', { id: appId });

	async function add(appId: number, knownName?: string | null) {
		if (busy) return;
		busy = true;
		try {
			await steam.ignoreGameMode(appId, true);
			query = '';
			await Promise.all([loadList(), steam.load(), prefill.load()]);
			const found = list.find((x) => x.app_id === appId);
			const name = labelOf(appId, knownName ?? found?.name);
			ui.say(t('steam.gm.ignoredToast', { game: name }), 'check', 'good', async () => {
				try {
					await steam.ignoreGameMode(appId, false);
					await Promise.all([loadList(), steam.load(), prefill.load()]);
				} catch (e) {
					ui.fail(e);
				}
			});
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	async function remove(g: IgnoredGame) {
		if (busy) return;
		busy = true;
		const name = labelOf(g.app_id, g.name);
		try {
			await steam.ignoreGameMode(g.app_id, false);
			await Promise.all([loadList(), steam.load(), prefill.load()]);
			ui.say(t('steam.gm.unignoredToast', { game: name }), 'trash', 'good', async () => {
				try {
					await steam.ignoreGameMode(g.app_id, true);
					await Promise.all([loadList(), steam.load(), prefill.load()]);
				} catch (e) {
					ui.fail(e);
				}
			});
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}

	function submit() {
		if (canAddDirect && directId !== null) return void add(directId);
		if (matches.length === 1) return void add(matches[0].app_id, matches[0].name);
	}
</script>

<section class="section">
	<div class="section-head"><span class="caps">{t('steam.gm.ignoredTitle')}</span></div>
	<ul class="group">
		{#each list as g (g.app_id)}
			{@const name = labelOf(g.app_id, g.name)}
			<li>
				<div class="cell" style:--inset="60px">
					<span class="tile-icon" style:background={g.playing ? 'var(--accent)' : 'var(--tile-slate)'}>
						<Glyph name="games" size={18} weight={2.1} />
					</span>
					<span class="grow">
						<span class="b head">
							<span class="clip">{name}</span>
							{#if g.playing}<span class="tag accent">{t('steam.b.playing')}</span>{/if}
						</span>
						<span class="b t-foot t-2 mono">#{g.app_id}</span>
					</span>
					<button
						type="button"
						class="icon-btn sm"
						disabled={busy}
						onclick={() => remove(g)}
						aria-label={t('steam.gm.removeNamed', { game: name })}
						title={t('steam.gm.remove')}
					>
						<Glyph name="trash" size={18} weight={2} />
					</button>
				</div>
			</li>
		{/each}
		<li>
			<div class="cell" style:--inset="60px">
				<span class="tile-icon plus"><Glyph name="plus" size={18} weight={2.6} /></span>
				<input
					class="in"
					type="search"
					bind:value={query}
					placeholder={t('steam.gm.addPlaceholder')}
					aria-label={t('steam.gm.addPlaceholder')}
					onkeydown={(e) => {
						if (e.key === 'Enter') {
							e.preventDefault();
							submit();
						}
					}}
				/>
				{#if alreadyIgnored}
					<span class="tag">{t('steam.gm.alreadyIgnored')}</span>
				{:else if canAddDirect}
					<button type="button" class="cell-pill" disabled={busy} onclick={() => add(directId!)}>
						{t('steam.gm.add')}
					</button>
				{/if}
			</div>
		</li>
		{#each matches as m (m.app_id)}
			<li>
				<button type="button" class="cell" style:--inset="60px" disabled={busy} onclick={() => add(m.app_id, m.name)}>
					<span class="tile-icon match-icon"><Glyph name="games" size={17} weight={2} /></span>
					<span class="grow">
						<span class="b clip">{m.name}</span>
						<span class="b t-foot t-2 mono">#{m.app_id}</span>
					</span>
					<span class="tintc t-sub">{t('steam.gm.add')}</span>
				</button>
			</li>
		{/each}
		{#if q && matches.length === 0 && directId === null}
			<li>
				<div class="cell" style:--inset="60px">
					<span class="grow t-foot t-2">{t('steam.gm.noMatch')}</span>
				</div>
			</li>
		{/if}
	</ul>
	<p class="section-foot">{t('steam.gm.ignoredFoot')}</p>
	{#if ignoredAccounts.length > 0}
		<p class="section-foot">
			{t('steam.gm.ignoredAccountsHint', { n: ignoredAccounts.length })}
			<button type="button" class="text-btn link" onclick={() => nav.openSettings('accounts')}>{t('set.cat.accounts')}</button>
		</p>
	{/if}
</section>

<style>
	.head {
		display: flex;
		align-items: center;
		gap: 8px;
		min-width: 0;
	}
	.head .tag {
		flex: none;
	}
	.tile-icon.plus,
	.tile-icon.match-icon {
		background: var(--fill-3);
		color: var(--label);
		box-shadow: none;
	}
	.tile-icon.match-icon {
		color: var(--label-2);
	}
	.link {
		display: inline;
		min-height: 0;
		padding: 0;
		font-size: inherit;
		font-weight: 600;
	}
</style>
