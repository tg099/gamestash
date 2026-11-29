<script lang="ts">
	import { bytes, num, percent, serviceName } from '#lib/format.ts';
	import { t } from './i18n.svelte.ts';

	// What each platform takes up in the cache: ranked bars on one baseline, one hue, figures beside them.
	let { services, total }: { services: { service: string; bytes: number; objects: number }[]; total: number } = $props();
	const max = $derived(Math.max(1, ...services.map((s) => s.bytes)));
</script>

<ul class="group bars">
	{#each services as s (s.service)}
		<li class="row" title={t('platform.tip', { name: serviceName(s.service), size: bytes(s.bytes), share: percent(s.bytes, total), files: num(s.objects) })}>
			<span class="name clip">{serviceName(s.service)}</span>
			<span class="track" aria-hidden="true"><span class="fill" style:width="{Math.max(1.5, (s.bytes / max) * 100)}%"></span></span>
			<span class="fig">{bytes(s.bytes)}</span>
		</li>
	{/each}
</ul>

<style>
	.bars {
		padding: 6px 0;
	}
	.row {
		display: grid;
		grid-template-columns: minmax(7em, 11em) 1fr auto;
		align-items: center;
		gap: 14px;
		min-height: 44px;
		padding: 0 18px;
	}
	.name {
		font-size: var(--f-sub);
	}
	.track {
		height: 8px;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 14%, transparent);
		overflow: hidden;
	}
	.fill {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
	}
	.fig {
		min-width: 5.5em;
		text-align: right;
		font-size: var(--f-sub);
		color: var(--label-2);
		font-variant-numeric: tabular-nums;
	}
	@media (max-width: 520px) {
		/* narrow: the bar drops under the name, figure stays on the right */
		.row {
			grid-template-columns: 1fr auto;
			grid-template-areas: 'name fig' 'track track';
			row-gap: 6px;
			padding-top: 8px;
			padding-bottom: 8px;
		}
		.name {
			grid-area: name;
		}
		.fig {
			grid-area: fig;
		}
		.track {
			grid-area: track;
		}
	}
</style>
