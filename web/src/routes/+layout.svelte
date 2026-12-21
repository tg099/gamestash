<script lang="ts">
	import '../app.css';
	import '#lib/themes/zelda.css';
	import '#lib/themes/base.css';
	import '#lib/themes/alttp.css';
	import '#lib/themes/la.css';
	import '#lib/themes/oot.css';
	import '#lib/themes/ww.css';
	import '#lib/themes/tp.css';
	import '#lib/themes/genre.css';
	import '#lib/themes/genres.ts';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import Logo from '#lib/components/Logo.svelte';
	import { app } from '#lib/state.svelte.ts';
	import { t } from '#lib/ui/i18n.svelte.ts';
	import Toast from '#lib/ui/Toast.svelte';
	import { ui } from '#lib/ui/ui.svelte.ts';

	let { children } = $props();

	// pages that work without a session; everything else lives in the app shell ([...path])
	const PUBLIC = ['/login', '/setup'];
	const isPublic = $derived(PUBLIC.includes(page.url.pathname));

	ui.loadCached();
	let attempt = $state(0);
	let bootError = $state('');
	let checking = $state(false);

	// Keep the requested page until we know whether the session is valid.
	$effect(() => {
		if (app.ready) return;
		checking = true;
		const delay = Math.min(1000 * 2 ** attempt, 30000);
		const controller = new AbortController();
		const timeout = window.setTimeout(() => controller.abort(), 15000);
		let retry = 0;
		let disposed = false;
		app.boot(controller.signal)
			.catch((e) => {
				if (disposed) return;
				checking = false;
				bootError = controller.signal.aborted ? t('err.offline') : e.message;
				retry = window.setTimeout(() => attempt++, delay);
			})
			.finally(() => clearTimeout(timeout));
		return () => {
			disposed = true;
			clearTimeout(timeout);
			clearTimeout(retry);
			controller.abort();
		};
	});

	$effect(() => {
		if (!app.ready) return;
		const path = page.url.pathname;
		if (app.setupNeeded) {
			if (path !== '/setup') goto('/setup', { replaceState: true });
		} else if (!app.user) {
			if (!isPublic) goto(`/login?next=${encodeURIComponent(path + page.url.search)}`, { replaceState: true });
		} else if (app.user.must_change_password) {
			if (path !== '/password') goto('/password', { replaceState: true });
		}
	});

	// Windows (and Linux, or a Mac set to always show scroll bars): scroll bars that take room. Mark
	// the page so app.css can draw them thin and quiet instead of grey slabs on the glass.
	$effect(() => {
		const probe = document.createElement('div');
		probe.style.cssText = 'position:absolute;top:-999px;width:100px;height:100px;overflow:scroll';
		document.body.append(probe);
		if (probe.offsetWidth - probe.clientWidth > 0) document.documentElement.dataset.scrollbars = 'classic';
		probe.remove();
	});

	// iOS only shows :active (press feedback) when a touch listener exists
	$effect(() => {
		const noop = () => {};
		document.addEventListener('touchstart', noop, { passive: true });
		return () => document.removeEventListener('touchstart', noop);
	});
</script>

{#if !app.ready}
	<div class="boot" aria-busy={checking}>
		<span class="mark"><Logo size={52} /></span>
		{#if bootError}
			<p class="t-sub t-2" role="status">{bootError} {t('auth.retrying')}</p>
			<button class="text-btn" disabled={checking} onclick={() => attempt++}>{t('storage.retry')}</button>
		{/if}
	</div>
{:else if isPublic || app.user}
	{@render children()}
{/if}
<Toast />

<style>
	.boot {
		min-height: 100dvh;
		display: grid;
		place-content: center;
		justify-items: center;
		gap: 12px;
		padding: 24px;
		text-align: center;
	}
	.mark {
		animation: breathe 1.4s ease-in-out infinite alternate;
	}
	@keyframes breathe {
		from {
			transform: scale(0.94);
			opacity: 0.6;
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.mark {
			animation: none;
		}
	}
</style>
