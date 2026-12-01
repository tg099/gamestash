<script lang="ts">
	import { steady } from '../steady.ts';
	import { bytes, num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { building, type Building } from './building.svelte.ts';

	// What PCs sent and Gamestash packs by itself afterwards: per game, how far, and how it went.
	$effect(() => building.use());

	const share = (b: Building) => {
		const all = b.done + b.queued + b.too_large + b.failed;
		return all ? (all - b.queued) / all : 0;
	};
	function line(b: Building): string {
		if (b.queued > 0) return t('rev.pack.left', { n: num(b.queued), size: bytes(b.queued_bytes) });
		const parts = [t('rev.lib.taken', { size: bytes(b.bytes) })];
		if (b.too_large) parts.push(t('rev.lib.tooLarge', { n: num(b.too_large) }));
		if (b.failed) parts.push(t('rev.lib.failedParts', { n: num(b.failed) }));
		if (b.fetching) parts.push(t('rev.lib.fromNet'));
		return parts.join(' · ');
	}
	const warn = (b: Building) => (b.too_large || b.failed) && !b.fetching;
</script>

{#if building.list.length}
	<div class="section">
		<div class="section-head">
			<h2>{t('rev.pack.title')}</h2>
			{#if building.list.some((b) => b.queued <= 0)}<button class="gbtn glass lq" onclick={() => building.clear()}>{t('prefill.done.clear')}</button>{/if}
		</div>
		<ul class="group">
			{#each building.list as b (b.app_id)}
				<li class="cell" style:--inset="56px">
					<span class="tile-icon" style:background={b.queued > 0 || b.fetching ? 'var(--tile-blue)' : warn(b) ? 'var(--tile-orange)' : 'var(--tile-green)'}>
						<Glyph name={b.queued > 0 || b.fetching ? 'downloads' : warn(b) ? 'alert' : 'check'} size={16} weight={2.6} />
					</span>
					<span class="grow">
						<span class="b clip">{b.name}</span>
						{#if b.queued > 0}
							<span class="meter" role="progressbar" aria-label={b.name} aria-valuemin="0" aria-valuemax="1" aria-valuenow={share(b)}><span style:width="{share(b) * 100}%"></span></span>
						{/if}
						<span class="b t-foot t-2 live" use:steady>{line(b)}</span>
					</span>
				</li>
			{/each}
		</ul>
		{#if building.busy}<p class="section-foot">{t('rev.pack.foot')}</p>{/if}
	</div>
{/if}

<style>
	/* numbers that run: digits of one width (and use:steady), so the row keeps its height */
	.live {
		font-variant-numeric: tabular-nums;
	}
	.grow {
		flex: 1;
		min-width: 0;
		display: grid;
		gap: 6px;
		padding: 2px 0;
	}
	.meter {
		display: block;
		height: 6px;
		max-width: 420px;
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
	.t-foot {
		font-variant-numeric: tabular-nums;
	}
	@media (prefers-reduced-motion: reduce) {
		.meter span {
			transition: none;
		}
	}
</style>
