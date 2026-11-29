<script lang="ts">
	import { api } from '#lib/api.ts';
	import { bytes } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { extras, reviewSeason, reviewYear, type Review } from './extras.svelte.ts';
	import ReviewSheet from './ReviewSheet.svelte';

	// Home page in December and January: a card that opens the year in review. The sheet lives here
	// for everyone; the account sheet opens it at any time of the year.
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
		<button class="card glass lq" onclick={() => (extras.reviewOpen = true)}>
			<span class="yr" aria-hidden="true">{r.year}</span>
			<span class="grow">
				<span class="b strong">{t('extras.r.card', { year: r.year })}</span>
				<span class="b t-foot t-2">{t('extras.r.cardText', { hit: bytes(r.hit) })}</span>
			</span>
			<Glyph name="chevronRight" size={18} weight={2.4} />
		</button>
	</div>
{/if}

<ReviewSheet />

<style>
	.card {
		display: flex;
		align-items: center;
		gap: 16px;
		width: 100%;
		max-width: 760px;
		padding: 14px 18px;
		border-radius: var(--r-group);
		text-align: left;
	}
	.yr {
		flex: none;
		font-size: 1.7rem;
		font-weight: 800;
		letter-spacing: -0.03em;
		color: var(--accent-text);
		font-variant-numeric: tabular-nums;
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	.strong {
		font-weight: 600;
	}
</style>
