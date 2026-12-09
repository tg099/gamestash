<script lang="ts">
	import { t } from './i18n.svelte.ts';

	// Forms on a settings page that save as a whole (a server address with its password): once
	// something differs from what is stored, a bar floats at the bottom with Save and Discard.
	let { dirty, busy = false, onsave, onreset }: { dirty: boolean; busy?: boolean; onsave: () => void; onreset: () => void } = $props();
</script>

{#if dirty}
	<!-- the dock is the bar's own strip at the bottom: rows scrolling beneath fade into the page
	     instead of being cut through by a pill lying on top of them -->
	<div class="dock">
		<div class="bar glass" role="region" aria-label={t('save.unsaved')}>
			<span class="grow t-sub">{t('save.unsaved')}</span>
			<button type="button" class="pb" onclick={onreset} disabled={busy}>{t('save.discard')}</button>
			<button type="button" class="pb pb-fill" onclick={onsave} disabled={busy}>{busy ? t('save.saving') : t('common.save')}</button>
		</div>
	</div>
{/if}

<style>
	.dock {
		position: sticky;
		z-index: 4;
		bottom: 0;
		order: 99;
		padding: 32px 0 24px;
		background: linear-gradient(to bottom, transparent, var(--bg) 32px);
		/* the faded strip doesn't swallow taps on the rows beneath it */
		pointer-events: none;
	}
	.bar {
		pointer-events: auto;
		display: flex;
		align-items: center;
		gap: 8px;
		padding: 8px 8px 8px 20px;
		border-radius: 999px;
	}
	.grow {
		flex: 1;
		min-width: 0;
		color: var(--label-2);
	}
	.pb {
		height: 40px;
		padding: 0 18px;
	}
	@media (max-width: 720px) {
		/* above the tab bar, which brings its own edge */
		.dock {
			bottom: calc(var(--safe-bottom) + 68px);
		}
	}
</style>
