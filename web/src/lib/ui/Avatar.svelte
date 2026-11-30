<script lang="ts">
	import { app } from '#lib/state.svelte.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import { t } from './i18n.svelte.ts';
	import { nav, userHue } from './ui.svelte.ts';

	// Profile button: opens the settings (your account is at the top). A dot when there is something to look at (a new version).
	let { size = 40 }: { size?: number } = $props();
	const badge = $derived(!!app.user?.is_admin && updates.fresh);
</script>

{#if app.user}
	<button
		class="avatar lq uav"
		style:--s="{size}px"
		style:--uh={userHue(app.user.id)}
		onclick={() => nav.select('settings')}
		aria-label={badge ? `${t('account.open')}, ${t('update.badge')}` : t('account.open')}
	>
		{app.user.display_name.trim().charAt(0).toUpperCase() || '?'}
		{#if badge}<span class="badge" aria-hidden="true"></span>{/if}
	</button>
{/if}

<style>
	.avatar {
		position: relative;
		display: grid;
		place-items: center;
		flex: none;
		width: var(--s);
		height: var(--s);
		border-radius: 50%;
		font-size: calc(var(--s) * 0.42);
		font-weight: 600;
		box-shadow: 0 4px 14px -4px rgb(0 0 0 / 0.3);
	}
	.badge {
		position: absolute;
		top: 0;
		right: 0;
		width: 12px;
		height: 12px;
		border-radius: 50%;
		background: var(--accent);
		box-shadow: 0 0 0 2.5px var(--bg);
	}
</style>
