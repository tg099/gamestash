<script lang="ts">
	import EmptyState from '../EmptyState.svelte';
	import Page from '../Page.svelte';
	import { t } from '../i18n.svelte.ts';
</script>

<Page title={t('tab.games')} avatar>
	<EmptyState icon="games" title={t('games.empty')} text={t('games.emptyText')} />
</Page>
