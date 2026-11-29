<script lang="ts">
	import { t } from '../i18n.svelte.ts';
	import { diskSpeed, LAN, type Speed } from './manage.svelte.ts';

	// How fast a group read from disk: green when the LAN gets all it can carry, orange when not.
	// A result that may have come from RAM stays grey: it proves nothing.
	let { speed }: { speed: Speed } = $props();
	const slow = $derived(speed.bytes_per_second < LAN);
	const tone = $derived(speed.maybe_cached ? '' : slow ? 'warn' : 'good');
	const tip = $derived(speed.maybe_cached ? t('manage.speedMaybeCached') : slow ? t('manage.speedTooSlow', { lan: diskSpeed(LAN) }) : t('manage.speedEnough', { lan: diskSpeed(LAN) }));
</script>

<span class="tag {tone}" title={tip}>
	{diskSpeed(speed.bytes_per_second)}<span class="sr">, {tip}</span>
</span>

<style>
	.tag {
		flex: none;
		font-variant-numeric: tabular-nums;
	}
</style>
