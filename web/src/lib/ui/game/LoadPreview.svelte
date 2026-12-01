<script lang="ts">
	import type { Snippet } from 'svelte';
	import { bytes } from '#lib/format.ts';
	import { t } from '../i18n.svelte.ts';
	import { when } from '../steam/status.ts';

	// What loading costs before it starts: how much comes from the internet, when it would be done,
	// how much room is left afterwards. Rows keep their place while the figures are worked out.
	let {
		title,
		preview,
		notes = [],
		go,
		busy = false,
		ongo,
		oncancel,
		children
	}: {
		title: string;
		preview: { download: number; cached: number; finish: number | null; free_after: number } | null;
		notes?: string[];
		go: string;
		busy?: boolean;
		ongo: () => void;
		oncancel: () => void;
		/** more rows under the figures (a switch that belongs to the choice) */
		children?: Snippet;
	} = $props();

	const p = $derived(preview);
	const dash = '–';
</script>

<section class="section preview" aria-busy={!p}>
	<div class="section-head"><span class="caps">{title}</span>{#if !p}<span class="t-foot t-2">{t('steam.g.previewing')}</span>{/if}</div>
	<div class="group">
		<div class="cell"><span class="grow">{t('steam.g.fromInternet')}</span><span class="value strong">{p ? bytes(p.download) : dash}</span></div>
		<div class="cell"><span class="grow">{t('steam.g.fromCache')}</span><span class="value">{p ? bytes(p.cached) : dash}</span></div>
		<div class="cell">
			<span class="grow">{t('steam.g.finish')}</span>
			<span class="value">{!p ? dash : p.download <= 0 ? t('steam.g.now') : p.finish ? when(p.finish) : t('steam.g.unknown')}</span>
		</div>
		<div class="cell">
			<span class="grow">{t('steam.g.freeAfter')}</span>
			<span class="value" class:warn-text={p && p.free_after < 0}>{!p ? dash : p.free_after < 0 ? t('steam.g.tooBig') : bytes(p.free_after)}</span>
		</div>
		{@render children?.()}
	</div>
	{#each notes as n (n)}<p class="section-foot">{n}</p>{/each}
	<div class="btns">
		<button class="pb pb-fill" onclick={ongo} disabled={busy || !p}>{go}</button>
		<button class="pb pb-gray" onclick={oncancel}>{t('common.cancel')}</button>
	</div>
</section>

<style>
	.preview .value {
		font-variant-numeric: tabular-nums;
	}
	.strong {
		color: var(--label);
		font-weight: 600;
	}
	.section-head .t-foot {
		padding-right: 16px;
	}
	.btns {
		display: flex;
		flex-wrap: wrap;
		gap: 10px;
		margin-top: 16px;
	}
	.btns .pb {
		flex: 1 1 160px;
	}
</style>
