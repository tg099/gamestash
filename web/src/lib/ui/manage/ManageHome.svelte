<script lang="ts">
	import { onMount } from 'svelte';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import DevicesSheet from './DevicesSheet.svelte';
	import ItemSheet from './ItemSheet.svelte';
	import LimitSheet from './LimitSheet.svelte';
	import PlatformSheet from './PlatformSheet.svelte';
	import ReviewSheet from './ReviewSheet.svelte';
	import { diskSpeed, itemLabel, manage, redownload, type Suggestion } from './manage.svelte.ts';

	// On the overview: the clean-up card (admins, only when there is something worth a look), and the
	// home of the storage sheets, which open from here, the settings page and the platform list.
	const admin = $derived(!!app.user?.is_admin);

	onMount(() => {
		manage.loadNames();
		const load = () => {
			if (app.user?.is_admin) manage.loadSuggestions().catch(() => {});
		};
		load();
		const timer = window.setInterval(load, 5 * 60_000);
		// something left the disk or came in: the card and every open storage view follow at once
		const off = cache.onChange(
			['storage'],
			() => {
				if (app.user?.is_admin) manage.refresh();
			},
			4000
		);
		return () => {
			clearInterval(timer);
			off();
		};
	});

	const ICON: Record<Suggestion['kind'], { icon: GlyphName; tile: string }> = {
		unused: { icon: 'disk', tile: 'var(--tile-orange)' },
		big_unused: { icon: 'games', tile: 'var(--tile-violet)' },
		slow: { icon: 'bolt', tile: 'var(--tile-red)' },
		stray: { icon: 'shield', tile: 'var(--tile-slate)' }
	};

	function title(s: Suggestion) {
		switch (s.kind) {
			case 'unused':
				return t('manage.sug.unused', { months: Math.round(s.days / 30), size: bytes(s.bytes) });
			case 'big_unused':
				return t('manage.sug.big', { months: Math.round(s.days / 30), size: bytes(s.bytes) });
			case 'slow':
				return t('manage.sug.slow', { n: s.items.length });
			default:
				return t('manage.sug.stray', { size: bytes(s.bytes) });
		}
	}

	function sub(s: Suggestion) {
		if (s.kind === 'stray') return t('manage.sug.straySub', { n: s.count });
		if (s.kind === 'slow') {
			const worst = s.items
				.flatMap((x) => x.item.groups.map((g) => ({ x, bps: g.speed?.bytes_per_second ?? Infinity })))
				.sort((a, b) => a.bps - b.bps)[0];
			return worst ? t('manage.sug.slowSub', { name: itemLabel(worst.x.service, worst.x.item), speed: diskSpeed(worst.bps) }) : '';
		}
		const top = s.items.slice(0, 2).map((x) => itemLabel(x.service, x.item));
		const time = redownload(manage.lineSpeed > 0 ? s.bytes / manage.lineSpeed : null);
		return `${t('manage.sug.items', { n: s.items.length, names: top.join(', ') })} · ${t('manage.again', { time })}`;
	}

	function pick(s: Suggestion) {
		if (s.kind !== 'stray') return manage.openReview(s);
		ui.ask = {
			title: t('manage.cleanQ'),
			message: t('manage.cleanMsg', { n: s.count, size: bytes(s.bytes) }),
			label: t('manage.clean'),
			run: () => manage.healthCheck(true)
		};
	}

	// a suggestion that only exists because of a running delete would be confusing: hide it meanwhile
	const shown = $derived(manage.running.some((j) => j.kind === 'delete') ? [] : manage.suggestions);
</script>

{#if admin && shown.length}
	<div class="section">
		<div class="section-head"><h2>{t('manage.cleanup')}</h2></div>
		<ul class="group">
			{#each shown as s (s.kind)}
				<li>
					<button class="cell sug" style:--inset="60px" onclick={() => pick(s)}>
						<span class="tile-icon" style:background={ICON[s.kind].tile}><Glyph name={ICON[s.kind].icon} size={18} weight={2.2} /></span>
						<span class="grow">
							<span class="b strong">{title(s)}</span>
							<span class="b t-foot t-2">{sub(s)}</span>
						</span>
						<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
					</button>
				</li>
			{/each}
		</ul>
		<p class="section-foot">{t('manage.cleanupFoot')}</p>
	</div>
{/if}

{#if admin}
	<PlatformSheet />
	<ItemSheet />
	<ReviewSheet />
	<DevicesSheet />
	<LimitSheet />
{/if}

<style>
	.sug {
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.strong {
		font-weight: 500;
	}
</style>
