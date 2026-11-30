<script lang="ts">
	import { app } from '#lib/state.svelte.ts';
	import { t } from '../i18n.svelte.ts';
	import { nav } from '../ui.svelte.ts';

	// "Manage" next to a heading about storage (the platform list on the overview). Admins only.
</script>

{#if app.user?.is_admin}
	<button class="gbtn glass lq" onclick={() => nav.openSettings('storage')}>{t('manage.manage')}</button>
{/if}
