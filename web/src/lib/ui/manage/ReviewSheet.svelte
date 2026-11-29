<script lang="ts">
	import { untrack } from 'svelte';
	import { bytes, num, serviceName } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import SpeedTag from './SpeedTag.svelte';
	import { diskSpeed, itemLabel, LAN, manage, redownload, since, type PlatformItem } from './manage.svelte.ts';

	// A clean-up suggestion up close: everything it would delete, each one can be kept, then one
	// confirmation. Slow groups are only shown (deleting would mean loading them again), with a re-check.
	const s = $derived(manage.review);
	const items = $derived(s?.items ?? []);
	const slow = $derived(s?.kind === 'slow');
	const keyOf = (x: PlatformItem) => `${x.service}|${x.item.key}`;

	let kept = $state(new Set<string>());
	$effect(() => {
		if (manage.reviewOpen) untrack(() => (kept = new Set()));
	});

	const chosen = $derived(items.filter((x) => !kept.has(keyOf(x))));
	const size = $derived(chosen.reduce((a, x) => a + x.item.bytes, 0));
	const title = $derived(
		!s ? '' : s.kind === 'unused' ? t('manage.reviewUnused', { months: Math.round(s.days / 30) }) : s.kind === 'big_unused' ? t('manage.reviewBig', { months: Math.round(s.days / 30) }) : t('manage.reviewSlow')
	);
	const time = $derived(redownload(manage.lineSpeed > 0 ? size / manage.lineSpeed : null));

	function toggle(x: PlatformItem, on: boolean) {
		const next = new Set(kept);
		if (on) next.delete(keyOf(x));
		else next.add(keyOf(x));
		kept = next;
	}

	function removeChosen() {
		const byService = new Map<string, string[]>();
		for (const x of chosen) byService.set(x.service, [...(byService.get(x.service) ?? []), ...x.item.groups.map((g) => g.group)]);
		ui.ask = {
			title: t('manage.reviewQ', { n: chosen.length }),
			message: t('manage.deleteMsg', { size: bytes(size), time }),
			label: t('manage.delete'),
			run: async () => {
				try {
					for (const [service, groups] of byService) await manage.delete({ service, groups });
					manage.reviewOpen = false;
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}

	function recheck() {
		const byService = new Map<string, string[]>();
		for (const x of items) byService.set(x.service, [...(byService.get(x.service) ?? []), ...x.item.groups.map((g) => g.group)]);
		for (const [service, groups] of byService) manage.speedCheck(service, groups);
	}
</script>

<Sheet bind:open={manage.reviewOpen} label={title || t('manage.cleanup')}>
	{#snippet header()}
		<SheetBar title={title} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (manage.reviewOpen = false) }} />
	{/snippet}
	<div class="wrap">
		<p class="intro t-sub t-2">
			{#if slow}{t('manage.reviewSlowIntro', { lan: diskSpeed(LAN) })}{:else}{t('manage.reviewIntro')}{/if}
		</p>
		{#if items.length}
			<div class="section">
				<ul class="group">
					{#each items as x (keyOf(x))}
						<li>
							<div class="cell">
								<button class="grow open" onclick={() => manage.openItem(x.service, x.item.key)}>
									<span class="b strong clip">{itemLabel(x.service, x.item)}</span>
									<span class="b t-foot t-2">{serviceName(x.service)} · {bytes(x.item.bytes)} · {t('manage.used', { ago: since(x.item.last_used) })}</span>
								</button>
								{#if slow}
									{@const sp = x.item.groups.map((g) => g.speed).filter((v) => !!v).sort((a, b) => a!.bytes_per_second - b!.bytes_per_second)[0]}
									{#if sp}<SpeedTag speed={sp} />{/if}
									<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
								{:else}
									<Switch checked={!kept.has(keyOf(x))} label={t('manage.reviewPick', { name: itemLabel(x.service, x.item) })} onchange={(v) => toggle(x, v)} />
								{/if}
							</div>
						</li>
					{/each}
				</ul>
				{#if !slow}<p class="section-foot">{t('manage.reviewFoot', { n: num(chosen.length), size: bytes(size), time })}</p>{/if}
			</div>
			<div class="section">
				<div class="group">
					{#if slow}
						<button class="cell center" onclick={recheck} disabled={manage.running.some((j) => j.kind === 'speed')}>
							<span class="grow tintc">{t('manage.recheck')}</span>
						</button>
					{:else}
						<button class="cell center" onclick={removeChosen} disabled={!chosen.length}>
							<span class="grow danger">{t('manage.reviewDelete', { size: bytes(size) })}</span>
						</button>
					{/if}
				</div>
			</div>
		{:else}
			<p class="intro t-sub t-2">{t('manage.reviewEmpty')}</p>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.intro {
		max-width: 620px;
		padding: 0 24px 20px;
		line-height: 1.4;
	}
	.open {
		min-width: 0;
		text-align: left;
		color: inherit;
	}
	.strong {
		font-weight: 600;
	}
</style>
