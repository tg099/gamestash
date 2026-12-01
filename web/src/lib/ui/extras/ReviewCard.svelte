<script lang="ts">
	import { api } from '#lib/api.ts';
	import { bytes } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { extras, reviewSeason, reviewYear, type Review } from './extras.svelte.ts';
	import ReviewSheet from './ReviewSheet.svelte';

	// Home page in December and January: a card that opens the year in review. The sheet lives here
	// for everyone; the settings page opens it at any time of the year.
	let r = $state<Review | null>(null);
	$effect(() => {
		if (!app.user || !reviewSeason()) return;
		api<Review>(`/api/review?year=${reviewYear()}`).then(
			(x) => (r = x),
			() => {}
		);
	});
</script>

{#if r?.has_data}
	<div class="section">
		<div class="section-head"><h2>{t('extras.r.title')}</h2></div>
		<!-- the same surface as the lists beside it on the overview -->
		<div class="group">
			<button class="cell card" onclick={() => (extras.reviewOpen = true)}>
				<span class="yr" aria-hidden="true">{r.year}</span>
				<span class="grow">
					<span class="b strong">{t('extras.r.card', { year: r.year })}</span>
					<span class="b t-foot t-2">{t('extras.r.cardText', { hit: bytes(r.hit) })}</span>
				</span>
				<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
			</button>
		</div>
	</div>
{/if}

<ReviewSheet />

<style>
	.card {
		gap: 14px;
		padding-top: 12px;
		padding-bottom: 12px;
	}
	.yr {
		flex: none;
		font-size: var(--f-t2);
		font-weight: 600;
		color: var(--accent-text);
		font-variant-numeric: tabular-nums;
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	.strong {
		font-weight: 500;
	}
</style>
