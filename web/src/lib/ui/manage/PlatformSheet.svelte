<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes, num, serviceName } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import JobList from './JobList.svelte';
	import SpeedTag from './SpeedTag.svelte';
	import { itemLabel, manage, since, type Item } from './manage.svelte.ts';

	// One platform: its games (depots of the same game together) or download sources, biggest or
	// longest unused first, searchable. Each leads to its details; the whole platform can go at once.
	const PAGE = 150;
	let q = $state('');
	let sort = $state<'size' | 'unused'>('size');
	let limit = $state(PAGE);

	const service = $derived(manage.platform ?? '');
	const name = $derived(serviceName(service));
	const all = $derived(manage.items ?? []);
	const total = $derived(all.reduce((a, x) => a + x.bytes, 0));

	$effect(() => {
		if (!manage.platformOpen) return;
		untrack(() => {
			q = '';
			limit = PAGE;
		});
	});

	const shown = $derived.by(() => {
		const needle = q.trim().toLowerCase();
		const hit = (it: Item) =>
			!needle ||
			itemLabel(service, it).toLowerCase().includes(needle) ||
			(it.game_id ?? '').includes(needle) ||
			it.groups.some((g) => g.group.toLowerCase().includes(needle));
		const list = all.filter(hit);
		return sort === 'size' ? list : [...list].sort((a, b) => a.last_used - b.last_used);
	});

	const slowest = (it: Item) => it.groups.map((g) => g.speed).filter((x) => !!x).sort((a, b) => a!.bytes_per_second - b!.bytes_per_second)[0] ?? null;

	function partsText(it: Item) {
		if (it.groups.length > 1) return t('manage.parts', { n: it.groups.length });
		return t('manage.files', { n: num(it.files) });
	}

	function deleteAll() {
		manage.confirmDelete({ service }, name, { started: () => (manage.platformOpen = false) });
	}
</script>

<Sheet bind:open={manage.platformOpen} label={name}>
	{#snippet header()}
		<SheetBar title={name} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (manage.platformOpen = false) }} />
	{/snippet}
	<div class="wrap">
		<JobList />

		<div class="section tools">
			<label class="field">
				<Glyph name="search" size={17} weight={2.2} />
				<input bind:value={q} placeholder={t(service === 'steam' ? 'manage.searchGames' : 'manage.search')} aria-label={t('manage.search')} spellcheck="false" autocomplete="off" />
				{#if q}<button class="clear" onclick={() => (q = '')} aria-label={t('manage.clearSearch')}><Glyph name="x" size={14} weight={2.6} /></button>{/if}
			</label>
			<Segmented
				bind:value={sort}
				label={t('manage.sort')}
				small
				options={[
					{ value: 'size', label: t('manage.sortSize') },
					{ value: 'unused', label: t('manage.sortUnused') }
				]}
			/>
		</div>

		<div class="section">
			{#if manage.items === null}
				<div class="group"><p class="cell t-2">{t('manage.loading')}</p></div>
			{:else if !shown.length}
				<div class="group"><p class="cell t-2">{q ? t('manage.noMatch', { q }) : t('manage.emptyPlatform')}</p></div>
			{:else}
				<ul class="group">
					{#each shown.slice(0, limit) as it (it.key)}
						{@const sp = slowest(it)}
						<li>
							<button class="cell" style:--inset={it.image_url ? '82px' : undefined} onclick={() => manage.openItem(service, it.key)}>
								{#if it.image_url}<img class="cover" src={it.image_url} alt="" loading="lazy" />{/if}
								<span class="grow">
									<span class="b strong clip">{itemLabel(service, it)}</span>
									<span class="b t-foot t-2">{bytes(it.bytes)} · {partsText(it)} · {t('manage.used', { ago: since(it.last_used) })}</span>
								</span>
								{#if sp}<SpeedTag speed={sp} />{/if}
								<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
							</button>
						</li>
					{/each}
					{#if shown.length > limit}
						<li>
							<button class="cell center" onclick={() => (limit += PAGE)}>
								<span class="grow tintc">{t('manage.more', { n: num(shown.length - limit) })}</span>
							</button>
						</li>
					{/if}
				</ul>
				<p class="section-foot">
					{q ? t('manage.matches', { n: num(shown.length), of: num(all.length) }) : `${t('manage.platformFoot', { n: num(all.length), size: bytes(total) })}${service === 'steam' ? ` ${t('manage.platformFootSteam')}` : ''}`}
				</p>
			{/if}
		</div>

		{#if all.length}
			<div class="section">
				<div class="group">
					<button class="cell center" onclick={() => manage.speedCheck(service)}>
						<span class="grow tintc">{t('manage.speedPlatform', { name })}</span>
					</button>
					<button class="cell center" onclick={deleteAll}>
						<span class="grow danger">{t('manage.deletePlatform', { name })}</span>
					</button>
				</div>
			</div>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 8px 0 calc(var(--safe-bottom) + 40px);
	}
	.tools {
		display: grid;
		gap: 12px;
		margin-bottom: 20px;
	}
	.clear {
		display: grid;
		place-items: center;
		width: 22px;
		height: 22px;
		border-radius: 50%;
		background: var(--fill-2, var(--fill-3));
		color: var(--label-2);
	}
	.strong {
		font-weight: 500;
	}
	.cover {
		flex: none;
		width: 52px;
		height: 24px;
		border-radius: 6px;
		object-fit: cover;
		background: var(--fill-3);
	}
</style>
