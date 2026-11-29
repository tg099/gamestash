<script lang="ts">
	import EmptyState from '../EmptyState.svelte';
	import Page from '../Page.svelte';
	import { t } from '../i18n.svelte.ts';
</script>

<Page title={t('tab.downloads')} avatar>
	<EmptyState icon="downloads" title={t('downloads.empty')} text={t('downloads.emptyText')} />
</Page>
