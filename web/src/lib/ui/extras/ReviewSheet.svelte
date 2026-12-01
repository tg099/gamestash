<script lang="ts">
	import { api } from '#lib/api.ts';
	import { bytes, mbit, num, percent, serviceName, waited } from '#lib/format.ts';
	import EmptyState from '../EmptyState.svelte';
	import Glyph from '../Glyph.svelte';
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { extras, reviewYear, type Review } from './extras.svelte.ts';

	// The year in review: one calm page of true numbers about what the cache did for the household.
	let r = $state<Review | null>(null);
	let year = $state(String(reviewYear()));
	let loaded = '';

	async function load(y: string) {
		loaded = y;
		try {
			const next = await api<Review>(`/api/review?year=${y}`);
			// another year was picked meanwhile: its answer is the one to show
			if (loaded === y) r = next;
		} catch (e) {
			// asked again the next time the sheet opens
			if (loaded === y) loaded = '';
			ui.fail(e);
		}
	}
	$effect(() => {
		if (extras.reviewOpen && year !== loaded) load(year);
	});

	const years = $derived.by(() => {
		const ys = new Set([...(r?.years ?? []), reviewYear()]);
		return [...ys].sort((a, b) => b - a).slice(0, 4).reverse().map((y) => ({ value: String(y), label: String(y) }));
	});
	const total = $derived(r ? r.hit + r.miss : 0);
	const maxMonth = $derived(Math.max(1, ...(r?.months ?? []).map((m) => m.hit + m.miss)));
	const maxPlatform = $derived(Math.max(1, ...(r?.platforms ?? []).map((p) => p.hit + p.miss)));
	const knownGames = $derived(!!r?.games.some((g) => g.known));

	const day = (d: string, weekday = true) =>
		new Date(`${d}T12:00:00`).toLocaleDateString(i18n.locale, { weekday: weekday ? 'long' : undefined, day: 'numeric', month: 'long' });
	const monthName = (m: number, style: 'long' | 'narrow' | 'short' = 'long') => new Date(2000, m - 1, 15).toLocaleDateString(i18n.locale, { month: style });
	// a month with a little traffic still shows a sliver; one without shows nothing
	const bar = (v: number, max: number) => (v > 0 ? `max(3px, ${(v / max) * 100}%)` : '0');
	const ratio = (a: number, b: number) => (a / b).toLocaleString(i18n.locale, { maximumFractionDigits: a / b < 10 ? 1 : 0 });
	const gameName = (g: Review['games'][number]) => (g.known ? g.name : g.service === 'steam' && /^\d+$/.test(g.name) ? t('extras.r.depot', { id: g.name }) : g.name);

	const facts = $derived.by(() => {
		if (!r?.has_data) return [];
		const out: string[] = [];
		if (total > 0) out.push(t('extras.r.fact.share', { share: percent(r.hit, total) }));
		if (r.miss > 0 && r.hit >= r.miss) out.push(t('extras.r.fact.reuse', { n: ratio(r.hit, r.miss) }));
		if (r.active_days > 0) out.push(t('extras.r.fact.days', { days: num(r.active_days), streak: num(r.longest_streak) }));
		if (r.busiest_month) out.push(t('extras.r.fact.busiest', { month: monthName(r.busiest_month.number), total: bytes(r.busiest_month.hit + r.busiest_month.miss) }));
		if (r.first_day) out.push(t('extras.r.fact.first', { date: day(r.first_day, false) }));
		if (r.hit >= 4.7e9) out.push(t('extras.r.fact.dvds', { n: num(Math.floor(r.hit / 4.7e9)) }));
		if (r.new_bytes > 0) out.push(t('extras.r.fact.new', { size: bytes(r.new_bytes) }));
		return out;
	});
</script>

<Sheet bind:open={extras.reviewOpen} label={t('extras.r.title')} fill>
	{#snippet header()}
		<SheetBar title={t('extras.r.title')} leading={{ label: t('common.done'), run: () => (extras.reviewOpen = false) }} />
	{/snippet}
	<div class="wrap">
		<header class="hero">
			<p class="year" aria-hidden="true">{year}</p>
			<h2 class="t-title3">{t('extras.r.hero', { year })}</h2>
		</header>

		{#if years.length > 1}
			<div class="section yrs">
				<Segmented bind:value={year} options={years} label={t('extras.r.title')} small />
			</div>
		{/if}

		{#if r && r.year === Number(year)}
			{#if !r.has_data}
				<EmptyState icon="sparkle" title={t('extras.r.empty', { year: r.year })} text={t('extras.r.emptyText')} />
			{:else}
				<div class="section">
					<div class="big group">
						<p class="num-xl">{bytes(r.hit)}</p>
						<p class="lead"><span class="strong">{t('extras.r.fromCache')}</span> · {t('extras.r.fromCacheText')}</p>
						<div class="split" role="img" aria-label={t('extras.r.share', { share: percent(r.hit, total) })}>
							<span class="hit" style:flex-grow={r.hit}></span>
							<span class="miss" style:flex-grow={r.miss}></span>
						</div>
						<div class="legend t-foot t-2">
							<span><i class="sw hit"></i>{t('extras.r.share', { share: percent(r.hit, total) })}</span>
							<span><i class="sw miss"></i>{bytes(r.miss)} {t('extras.r.fromNet')}</span>
						</div>
					</div>
				</div>

				<div class="section">
					<div class="tiles">
						{#if r.saved_seconds}
							<div class="tile group">
								<Glyph name="bolt" size={20} weight={2.1} />
								<p class="num-l">{waited(r.saved_seconds)}</p>
								<p class="t-sub strong">{t('extras.r.saved')}</p>
								<p class="t-foot t-2">{t('extras.r.savedText', { line: mbit(r.line_speed) })}</p>
							</div>
						{/if}
						{#if r.biggest_day}
							<div class="tile group">
								<Glyph name="downloads" size={20} weight={2.1} />
								<p class="num-l">{day(r.biggest_day.date)}</p>
								<p class="t-sub strong">{t('extras.r.biggest')}</p>
								<p class="t-foot t-2">{t('extras.r.biggestText', { total: bytes(r.biggest_day.hit + r.biggest_day.miss), hit: bytes(r.biggest_day.hit) })}</p>
							</div>
						{/if}
						{#if r.best_cache_day && r.best_cache_day.date !== r.biggest_day?.date}
							<div class="tile group">
								<Glyph name="stash" size={20} weight={2.1} />
								<p class="num-l">{day(r.best_cache_day.date)}</p>
								<p class="t-sub strong">{t('extras.r.bestCache')}</p>
								<p class="t-foot t-2">{t('extras.r.bestCacheText', { hit: bytes(r.best_cache_day.hit) })}</p>
							</div>
						{/if}
					</div>
				</div>

				<div class="section">
					<div class="section-head">
						<span class="caps">{t('extras.r.months')}</span>
						<span class="legend t-foot t-2 head-legend"><span><i class="sw hit"></i>{t('extras.r.monthsLegendHit')}</span><span><i class="sw miss"></i>{t('extras.r.monthsLegendMiss')}</span></span>
					</div>
					<div class="group months">
						<ol class="bars">
							{#each r.months as m (m.number)}
								<li title={`${monthName(m.number)}: ${bytes(m.hit)} · ${bytes(m.miss)}`}>
									<span class="col" aria-hidden="true">
										<span class="miss" style:height={bar(m.miss, maxMonth)}></span>
										<span class="hit" style:height={bar(m.hit, maxMonth)}></span>
									</span>
									<span class="mlabel" aria-hidden="true">{monthName(m.number, 'narrow')}</span>
									<span class="sr">{monthName(m.number)}: {bytes(m.hit)} {t('extras.r.fromCache')}, {bytes(m.miss)} {t('extras.r.fromNet')}</span>
								</li>
							{/each}
						</ol>
					</div>
				</div>

				{#if r.platforms.length}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.r.platforms')}</span></div>
						<ul class="group plat">
							{#each r.platforms.slice(0, 6) as p (p.service)}
								<li class="prow">
									<span class="pname clip">{serviceName(p.service)}</span>
									<span class="track" aria-hidden="true">
										<span class="hit" style:width="{(p.hit / maxPlatform) * 100}%"></span>
										<span class="miss" style:width="{(p.miss / maxPlatform) * 100}%"></span>
									</span>
									<span class="fig">{bytes(p.hit + p.miss)}</span>
								</li>
							{/each}
						</ul>
					</div>
				{/if}

				{#if r.games.length}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.r.games')}</span></div>
						<ol class="group">
							{#each r.games as g, i (g.service + (g.id ?? g.name))}
								<li>
									<div class="cell game" style:--inset="60px">
										{#if g.image_url}
											<img class="cover" src={g.image_url} alt="" loading="lazy" />
										{:else}
											<span class="rank" aria-hidden="true">{i + 1}</span>
										{/if}
										<span class="grow">
											<span class="b clip">{gameName(g)}</span>
											<span class="b t-foot t-2">{serviceName(g.service)}</span>
										</span>
										<span class="value">{bytes(g.bytes)}</span>
									</div>
								</li>
							{/each}
						</ol>
						<p class="section-foot">{knownGames ? t('extras.r.gamesFoot') : t('extras.r.gamesFootGroups')}</p>
					</div>
				{/if}

				{#if facts.length}
					<div class="section">
						<div class="section-head"><span class="caps">{t('extras.r.facts')}</span></div>
						<ul class="group">
							{#each facts as fact (fact)}
								<li>
									<div class="cell fact" style:--inset="46px">
										<span class="fdot" aria-hidden="true"><Glyph name="sparkle" size={15} weight={2} /></span>
										<span class="grow">{fact}</span>
									</div>
								</li>
							{/each}
						</ul>
						<p class="section-foot">{t('extras.r.note')}</p>
					</div>
				{/if}
			{/if}
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 0 0 calc(var(--safe-bottom) + 40px);
	}
	.strong {
		font-weight: 500;
	}
	.hero {
		display: grid;
		justify-items: center;
		gap: 2px;
		padding: 4px 24px 20px;
		text-align: center;
	}
	.year {
		font-size: clamp(4.2rem, 18vw, 6rem);
		font-weight: 600;
		line-height: 0.95;
		letter-spacing: -0.03em;
		color: var(--accent-text);
		font-variant-numeric: tabular-nums;
	}
	.yrs {
		max-width: 340px;
		margin-inline: auto;
	}
	.big {
		display: grid;
		gap: 8px;
		padding: 24px 24px 16px;
	}
	.num-xl {
		font-size: clamp(2.4rem, 9vw, 3.2rem);
		font-weight: 600;
		letter-spacing: -0.02em;
		line-height: 1;
		font-variant-numeric: tabular-nums;
	}
	.lead {
		color: var(--label-2);
		font-size: var(--f-sub);
	}
	.split {
		display: flex;
		gap: 3px;
		height: 12px;
		margin-top: 8px;
		border-radius: 999px;
		overflow: hidden;
	}
	.split span {
		flex-basis: 0;
		min-width: 3px;
	}
	.hit {
		background: var(--accent);
	}
	.miss {
		background: color-mix(in srgb, var(--accent) 22%, var(--fill));
	}
	.legend {
		display: flex;
		flex-wrap: wrap;
		gap: 4px 16px;
	}
	.legend span {
		display: inline-flex;
		align-items: center;
		gap: 6px;
	}
	.sw {
		display: inline-block;
		width: 9px;
		height: 9px;
		border-radius: 3px;
	}
	.head-legend {
		padding-right: 16px;
	}
	.tiles {
		display: grid;
		grid-template-columns: repeat(auto-fit, minmax(170px, 1fr));
		gap: 12px;
	}
	.tile {
		display: grid;
		align-content: start;
		gap: 4px;
		padding: 16px 16px;
		color: var(--label);
	}
	.tile :global(.glyph) {
		color: var(--accent-text);
		margin-bottom: 4px;
	}
	.num-l {
		font-size: var(--f-t2);
		font-weight: 600;
		letter-spacing: var(--tr-t2);
		line-height: 1.15;
	}
	.months {
		padding: 16px 16px 10px;
	}
	.bars {
		display: grid;
		grid-template-columns: repeat(12, 1fr);
		gap: 6px;
		margin: 0;
		padding: 0;
		list-style: none;
	}
	.bars li {
		display: grid;
		justify-items: center;
		gap: 6px;
	}
	.col {
		display: flex;
		flex-direction: column;
		justify-content: flex-end;
		gap: 2px;
		width: 100%;
		max-width: 26px;
		height: 120px;
	}
	.col span {
		display: block;
		width: 100%;
		border-radius: 4px;
	}
	.mlabel {
		font-size: var(--f-cap);
		color: var(--label-2);
	}
	.plat {
		padding: 6px 0;
	}
	.prow {
		display: grid;
		grid-template-columns: minmax(6em, 9em) 1fr auto;
		align-items: center;
		gap: 12px;
		min-height: 44px;
		padding: 0 16px;
	}
	.pname {
		font-size: var(--f-sub);
	}
	.track {
		display: flex;
		gap: 2px;
		height: 8px;
		border-radius: 999px;
		overflow: hidden;
		background: color-mix(in srgb, var(--accent) 8%, transparent);
	}
	.track span {
		display: block;
		height: 100%;
	}
	.fig {
		min-width: 5em;
		text-align: right;
		font-size: var(--f-sub);
		color: var(--label-2);
		font-variant-numeric: tabular-nums;
	}
	.cover {
		flex: none;
		width: 32px;
		height: 44px;
		border-radius: 6px;
		object-fit: cover;
		background: var(--fill-3);
	}
	.rank {
		display: grid;
		place-items: center;
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 50%;
		background: color-mix(in srgb, var(--accent) 14%, transparent);
		color: var(--accent-text);
		font-size: var(--f-sub);
		font-weight: 600;
		font-variant-numeric: tabular-nums;
	}
	.fact {
		align-items: flex-start;
		line-height: 1.35;
	}
	.fdot {
		flex: none;
		margin-top: 1px;
		color: var(--accent-text);
	}
	@media (max-width: 520px) {
		.prow {
			grid-template-columns: 1fr auto;
			grid-template-areas: 'name fig' 'track track';
			row-gap: 6px;
			padding-top: 8px;
			padding-bottom: 8px;
		}
		.pname {
			grid-area: name;
		}
		.fig {
			grid-area: fig;
		}
		.track {
			grid-area: track;
		}
		.bars {
			gap: 3px;
		}
	}
</style>
