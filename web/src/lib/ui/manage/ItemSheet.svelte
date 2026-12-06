<script lang="ts">
	import { bytes, num, serviceName } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import SpeedTag from './SpeedTag.svelte';
	import { diskSpeed, groupLabel, itemLabel, LAN, manage, MIN_MEASURE, since, type Group } from './manage.svelte.ts';

	// A game (with all its depots) or one download source: what it takes up, when it was last loaded,
	// how fast it reads, and deleting it whole or in parts.
	const sel = $derived(manage.item);
	const it = $derived(manage.current);
	const service = $derived(sel?.service ?? '');
	const name = $derived(it ? itemLabel(service, it) : '');
	const checking = $derived(manage.running.some((j) => j.kind === 'speed'));

	const date = (ts: number) => new Date(ts * 1000).toLocaleDateString(i18n.locale, { day: 'numeric', month: 'long', year: 'numeric' });
	const slowest = $derived(
		it?.groups
			.map((g) => g.speed)
			.filter((x) => !!x)
			.sort((a, b) => a!.bytes_per_second - b!.bytes_per_second)[0] ?? null
	);

	// a few KB or MB read too quickly to measure, and the LAN carries them in a blink anyway
	const tooSmall = $derived(!slowest && !!it && it.groups.every((g) => g.bytes < MIN_MEASURE));

	function removeAll() {
		if (!it) return;
		manage.confirmDelete({ service, game: it.game_id, groups: it.groups.map((g) => g.group) }, name, { started: () => (manage.itemOpen = false) });
	}

	function removePart(g: Group) {
		manage.confirmDelete({ service, groups: [g.group] }, groupLabel(service, g.group));
	}

	function check() {
		if (it) manage.speedCheck(service, it.groups.map((g) => g.group));
	}
</script>

<Sheet bind:open={manage.itemOpen} label={name || t('manage.title')}>
	{#snippet header()}
		<SheetBar title={name} />
	{/snippet}
	<div class="wrap">
		{#if it}
			<div class="hero">
				<p class="t-sub t-2">{serviceName(service)}{it.game_id ? ` · ${t('manage.gameId', { id: it.game_id })}` : ''}</p>
				{#if it.image_url}<img src={it.image_url} alt="" />{/if}
			</div>

			<div class="section">
				<div class="group">
					<div class="cell"><span class="grow">{t('manage.size')}</span><span class="value">{bytes(it.bytes)}</span></div>
					<div class="cell"><span class="grow">{t('manage.fileCount')}</span><span class="value">{num(it.files)}</span></div>
					<div class="cell"><span class="grow">{t('manage.lastUsed')}</span><span class="value">{since(it.last_used)}</span></div>
					<div class="cell"><span class="grow">{t('manage.firstStored')}</span><span class="value">{date(it.first_stored)}</span></div>
					<div class="cell">
						<span class="grow">{t('manage.readSpeed')}</span>
						{#if slowest}<SpeedTag speed={slowest} />{:else}<span class="value">{t(tooSmall ? 'manage.tooSmall' : 'manage.notMeasured')}</span>{/if}
					</div>
				</div>
				<p class="section-foot" class:warn={slowest && !slowest.maybe_cached && slowest.bytes_per_second < LAN}>
					{#if tooSmall}{t('manage.speedSmall', { min: bytes(MIN_MEASURE) })}
					{:else if !slowest}{t('manage.speedExplain', { lan: diskSpeed(LAN) })}
					{:else if slowest.maybe_cached}{t('manage.speedMaybeCached')}
					{:else if slowest.bytes_per_second < LAN}{t('manage.speedTooSlowLong', { speed: diskSpeed(slowest.bytes_per_second), lan: diskSpeed(LAN) })}
					{:else}{t('manage.speedEnoughLong', { speed: diskSpeed(slowest.bytes_per_second), lan: diskSpeed(LAN) })}{/if}
				</p>
			</div>

			{#if it.groups.length > 1}
				<div class="section">
					<div class="section-head"><span class="caps">{t(service === 'steam' ? 'manage.depotsHead' : 'manage.sourcesHead')}</span></div>
					<ul class="group">
						{#each it.groups as g (g.group)}
							<li>
								<div class="cell part">
									<span class="grow">
										<span class="b clip">{groupLabel(service, g.group)}</span>
										<span class="b t-foot t-2">{bytes(g.bytes)} · {t('manage.used', { ago: since(g.last_used) })}</span>
									</span>
									{#if g.speed}<SpeedTag speed={g.speed} />{/if}
									<button class="icon-btn del" onclick={() => removePart(g)} aria-label={t('manage.deleteThis', { name: groupLabel(service, g.group) })} title={t('manage.delete')}>
										<Glyph name="trash" size={19} weight={2.1} />
									</button>
								</div>
							</li>
						{/each}
					</ul>
					{#if service === 'steam'}<p class="section-foot">{t('manage.depotsFoot')}</p>{/if}
				</div>
			{/if}

			<div class="section">
				<div class="group">
					{#if !tooSmall}
						<button class="cell center" onclick={check} disabled={checking}>
							<span class="grow tintc">{checking ? t('manage.speedRunning') : t('manage.speedThis')}</span>
						</button>
					{/if}
					<button class="cell center" onclick={removeAll}>
						<span class="grow danger">{t('manage.deleteThis', { name })}</span>
					</button>
				</div>
			</div>
		{:else}
			<p class="gone t-sub t-2">{t('manage.gone')}</p>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 8px;
	}
	/* under the large title: what it is, then its artwork */
	.hero {
		display: grid;
		justify-items: start;
		gap: 16px;
		margin: -8px 16px 28px;
	}
	.hero img {
		width: min(100%, 360px);
		aspect-ratio: 460 / 215;
		border-radius: 14px;
		object-fit: cover;
		box-shadow: 0 12px 30px -14px rgb(0 0 0 / 0.45);
	}
	.part {
		gap: 8px;
	}
	.del {
		flex: none;
		margin-right: -10px;
		color: var(--red-text);
	}
	.gone {
		padding: 32px 24px;
		text-align: center;
	}
</style>
