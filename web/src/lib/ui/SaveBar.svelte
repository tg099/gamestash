<script lang="ts">
	import { t } from './i18n.svelte.ts';

	// Forms on a settings page that save as a whole (a server address with its password): once
	// something differs from what is stored, a bar floats at the bottom with Save and Discard.
	let { dirty, busy = false, onsave, onreset }: { dirty: boolean; busy?: boolean; onsave: () => void; onreset: () => void } = $props();
</script>

{#if dirty}
	<div class="bar glass" role="region" aria-label={t('save.unsaved')}>
		<span class="grow t-sub">{t('save.unsaved')}</span>
		<button class="pb" onclick={onreset} disabled={busy}>{t('save.discard')}</button>
		<button class="pb pb-fill" onclick={onsave} disabled={busy}>{busy ? t('save.saving') : t('common.save')}</button>
	</div>
{/if}

<style>
	.bar {
		position: sticky;
		z-index: 4;
		bottom: 24px;
		display: flex;
		align-items: center;
		gap: 8px;
		margin: 0 0 24px;
		padding: 8px 8px 8px 20px;
		border-radius: 999px;
		order: 99;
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
		.bar {
			bottom: calc(var(--safe-bottom) + 92px);
		}
	}
</style>
