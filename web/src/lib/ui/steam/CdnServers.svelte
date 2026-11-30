<script lang="ts">
	import { speed } from '#lib/format.ts';
	import { t } from '../i18n.svelte.ts';
	import { ago } from '../ui.svelte.ts';
	import { steamSettings } from './settings.svelte.ts';

	// Settings page, admins: Steam's content servers by measured speed; Gamestash loads from the first.
	const s = $derived(steamSettings.s);
</script>

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.set.cdn')}</span></div>
		<ul class="group">
			{#each s.cdn.hosts as h, i (h.host)}
				<li>
					<div class="cell">
						<span class="grow">
							<span class="b clip mono host">{h.host}</span>
							{#if i === 0}<span class="b t-foot t-2">{t('steam.set.cdnUsed')}</span>{/if}
						</span>
						<span class="value t-sub">{h.bytes_per_second ? speed(h.bytes_per_second) : '–'}</span>
					</div>
				</li>
			{/each}
			<li>
				<button class="cell center" onclick={() => steamSettings.measure()} disabled={steamSettings.measuring}>
					<span class="grow tintc">{steamSettings.measuring ? t('steam.set.measuring') : t('steam.set.measure')}</span>
				</button>
			</li>
		</ul>
		<p class="section-foot">{s.cdn.measured_at ? t('steam.set.cdnFoot', { ago: ago(s.cdn.measured_at) }) : t('steam.set.cdnNever')}</p>
	</section>
{/if}

<style>
	.host {
		font-size: var(--f-sub);
	}
</style>
