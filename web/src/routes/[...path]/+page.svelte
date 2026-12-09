<script lang="ts">
	// The signed-in app: sidebar (desktop) or tab bar (phone) and one view per tab.
	// Every place has a URL: /, /games, /downloads, /settings.
	import { onDestroy, onMount, untrack } from 'svelte';
	import { page } from '$app/state';
	import Logo from '#lib/components/Logo.svelte';
	import { app } from '#lib/state.svelte.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import ActionSheet from '#lib/ui/ActionSheet.svelte';
	import Glyph from '#lib/ui/Glyph.svelte';
	import PasswordSheet from '#lib/ui/PasswordSheet.svelte';
	import UserSheet from '#lib/ui/UserSheet.svelte';
	import GameModeButton from '#lib/ui/prefill/GameModeButton.svelte';
	import LinkSheet from '#lib/ui/steam/LinkSheet.svelte';
	import DnsSetupSheet from '#lib/ui/extras/DnsSetupSheet.svelte';
	import { t } from '#lib/ui/i18n.svelte.ts';
	import { project, Spring, VelocityTracker } from '#lib/ui/motion.ts';
	import { inPane, nav, pages, TABS, ui, userHue, type NavState, type Tab } from '#lib/ui/ui.svelte.ts';
	import Downloads from '#lib/ui/views/Downloads.svelte';
	import Games from '#lib/ui/views/Games.svelte';
	import Overview from '#lib/ui/views/Overview.svelte';
	import Settings from '#lib/ui/views/Settings.svelte';

	let ready = $state(false);

	onMount(() => {
		const mq = matchMedia('(max-width: 720px)');
		const set = () => (ui.phone = mq.matches);
		set();
		mq.addEventListener('change', set);
		nav.init(page.url.pathname);
		ready = true;
		return () => mq.removeEventListener('change', set);
	});

	// back / forward: the tab (and the pages pushed over it) follow the history entry
	$effect(() => {
		const st = page.state as NavState;
		// only a new history entry counts: what sync reads (the open pages) must not re-run it
		if (ready) untrack(() => nav.sync(st));
	});

	// ---------------------------------------------------------------- tab bar: a liquid lens you can drag
	let lens = $state(0);
	let lensStretch = $state(0);
	let lensHeld = $state(false);
	const lensSpring = new Spring(
		0,
		(v) => {
			lens = v;
			if (!lensHeld) lensStretch = Math.min(0.32, Math.abs(lensSpring.velocity) * 0.06);
		},
		0.002
	);
	onDestroy(() => lensSpring.stop());
	const tabIndex = $derived(TABS.findIndex((x) => x.id === nav.tab));
	let lensReady = false;
	$effect(() => {
		const i = tabIndex;
		if (i < 0) return;
		if (!lensReady) {
			lensSpring.set(i);
			lensReady = true;
		} else lensSpring.to(i, { response: 0.4, damping: 0.72 });
	});

	let barEl: HTMLElement | undefined = $state();
	const lensTracker = new VelocityTracker();
	let lensDrag: { x0: number; id: number; started: boolean } | null = null;
	let swallowClick = false;
	function slotAt(clientX: number) {
		const r = barEl!.getBoundingClientRect();
		const slot = (r.width - 8) / TABS.length;
		return { idx: (clientX - r.left - 4) / slot - 0.5, slot };
	}
	function bdown(e: PointerEvent) {
		if (e.button !== 0) return;
		lensDrag = { x0: e.clientX, id: e.pointerId, started: false };
		swallowClick = false;
		lensTracker.reset();
		lensTracker.add(e.clientX, 0);
	}
	function bmove(e: PointerEvent) {
		if (!lensDrag || lensDrag.id !== e.pointerId) return;
		if (!lensDrag.started) {
			if (Math.abs(e.clientX - lensDrag.x0) < 6) return;
			lensDrag.started = true;
			lensHeld = true;
			(e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
		}
		lensTracker.add(e.clientX, 0);
		const { idx, slot } = slotAt(e.clientX);
		lensSpring.set(Math.max(-0.15, Math.min(TABS.length - 0.85, idx)));
		lensStretch = Math.min(0.32, Math.abs(lensTracker.get().x / slot) * 0.06);
	}
	function bup() {
		if (!lensDrag) return;
		const started = lensDrag.started;
		lensDrag = null;
		if (!started) return;
		swallowClick = true;
		lensHeld = false;
		const { slot } = slotAt(0);
		const v = lensTracker.get().x / slot;
		const target = Math.round(Math.max(0, Math.min(TABS.length - 1, lens + project(v * slot, 0.99) / slot)));
		lensSpring.velocity = v;
		if (TABS[target].id === nav.tab) lensSpring.to(target, { response: 0.4, damping: 0.72 });
		else nav.select(TABS[target].id);
	}
	function tabClick(tab: Tab) {
		if (swallowClick) return void (swallowClick = false);
		nav.select(tab);
	}
</script>

<svelte:head><title>{nav.tab === 'home' ? '' : `${t(TABS.find((x) => x.id === nav.tab)!.label)} – `}Gamestash</title></svelte:head>

{#if ready}
	<div class="stage">
		<div class="shell" style:--chrome-bottom={ui.phone ? 'calc(var(--safe-bottom) + 110px)' : '100px'}>
			<!-- under a pushed page the tab's view is out of reach (and, once covered, not drawn); in the
			     desktop's settings the pages only cover the open area, and the list beside it stays -->
			<main class="content" class:covered={pages.covered && !inPane()} inert={pages.depth > 0 && !inPane()} aria-hidden={(pages.depth > 0 && !inPane()) || undefined}>
				{#each TABS as tb (tb.id)}
					<div class="tab view" class:parked={nav.tab !== tb.id} data-tab={tb.id} aria-hidden={nav.tab !== tb.id ? 'true' : undefined} inert={nav.tab !== tb.id}>
						{#if tb.id === 'home'}<Overview />
						{:else if tb.id === 'games'}<Games />
						{:else if tb.id === 'downloads'}<Downloads />
						{:else}<Settings />{/if}
					</div>
				{/each}
			</main>
			<!-- pages pushed over the view (Sheet.svelte) land here: in the content area, under the sidebar and tab bar -->
			<div class="pages" class:in-pane={inPane()} id="gs-pages"></div>

			<!-- desktop: a glass sidebar floating over the content -->
			<aside class="sidebar glass" aria-label={t('nav.sidebar')}>
				<div class="brand"><Logo size={30} /> Gamestash</div>
				<nav>
					{#each TABS as tb (tb.id)}
						<button class="side-item" aria-current={nav.tab === tb.id ? 'page' : undefined} onclick={() => nav.select(tb.id)}>
							<Glyph name={tb.icon} size={20} />
							<span class="grow">{t(tb.label)}</span>
						</button>
					{/each}
				</nav>
				<GameModeButton />
				<button class="side-me" aria-current={nav.tab === 'settings' ? 'page' : undefined} onclick={() => nav.select('settings')}>
					<span class="avatar uav" style:--uh={userHue(app.user?.id ?? 0)}>{(app.user?.display_name.trim() || '?').charAt(0).toUpperCase()}</span>
					<span class="grow">
						<span class="b clip">{app.user?.display_name}</span>
						<span class="b t-foot t-2">{app.user?.is_admin ? t('users.admin') : t('users.user')}</span>
					</span>
					{#if app.user?.is_admin && updates.fresh}<span class="sdot" title={t('update.badge')}></span>{/if}
				</button>
			</aside>

			<!-- phone: floating glass tab bar -->
			<span class="dock-edge" aria-hidden="true"></span>
			<div class="dock">
				<!-- svelte-ignore a11y_no_static_element_interactions -->
				<nav class="tabs glass" aria-label={t('nav.tabs')} bind:this={barEl} style:--li={lens} style:--ls={lensStretch} style:--n={TABS.length} onpointerdown={bdown} onpointermove={bmove} onpointerup={bup} onpointercancel={bup}>
					<span class="lens" class:held={lensHeld} aria-hidden="true"></span>
					{#each TABS as tb}
						<button class="tb" aria-current={nav.tab === tb.id ? 'page' : undefined} onclick={() => tabClick(tb.id)}>
							<Glyph name={tb.icon} size={25} weight={nav.tab === tb.id ? 2.3 : 1.9} />
							<span>{t(tb.label)}</span>
						</button>
					{/each}
				</nav>
			</div>
		</div>
	</div>

	<UserSheet />
	<PasswordSheet />
	<!-- opened from the games tab and from the accounts settings: mounted once, whichever area is on screen -->
	<LinkSheet />
	<!-- opened from the home page's setup steps and from the network settings -->
	{#if app.user?.is_admin}<DnsSetupSheet />{/if}
	<ActionSheet
		bind:open={() => !!ui.ask, (v) => !v && (ui.ask = null)}
		title={ui.ask?.title ?? ''}
		message={ui.ask?.message ?? ''}
		actions={ui.ask ? [{ label: ui.ask.label, role: 'destructive', run: ui.ask.run }] : []}
	/>
{/if}

<style>
	.stage {
		position: fixed;
		inset: 0;
		background: var(--bg);
		overflow: hidden;
	}
	.shell {
		position: absolute;
		inset: 0;
		background: var(--bg);
		overflow: hidden;
	}

	/* ------------------------------------------------ views */
	.content {
		position: absolute;
		inset: 0;
		overflow: hidden;
	}
	.tab {
		position: absolute;
		inset: 0;
	}
	.parked,
	.covered {
		visibility: hidden;
		pointer-events: none;
	}
	.pages {
		position: absolute;
		z-index: 10;
		inset: 0;
		pointer-events: none;
	}
	/* desktop settings: beside the list of areas (Settings.svelte: 32px inset + 280px list); the
	   page's own inset (32px) then puts its title where the area's boxes start */
	.shell {
		--pane-x: calc(var(--side) + 312px);
	}
	.pages.in-pane {
		left: var(--pane-x);
		--side: 0px;
	}

	/* ------------------------------------------------ dock (phone) */
	.dock {
		--h: 64px;
		--m: 16px;
		position: fixed;
		z-index: 31;
		left: 0;
		right: 0;
		bottom: calc(var(--safe-bottom) + 10px);
		height: var(--h);
		pointer-events: none;
	}
	.tabs {
		pointer-events: auto;
		position: absolute;
		bottom: 0;
		left: var(--m);
		right: var(--m);
		height: var(--h);
		border-radius: 999px;
		display: grid;
		grid-template-columns: repeat(var(--n), 1fr);
		padding: 4px;
		overflow: hidden;
		touch-action: pan-y;
		user-select: none;
		-webkit-user-select: none;
	}
	/* scroll edge under the floating tab bar: content fades out instead of being cut by the dock */
	.dock-edge {
		position: fixed;
		z-index: 30;
		left: 0;
		right: 0;
		bottom: 0;
		height: calc(var(--safe-bottom) + 10px + 40px);
		pointer-events: none;
		background: linear-gradient(to top, color-mix(in srgb, var(--bg) 92%, transparent) calc(var(--safe-bottom) + 10px), transparent);
		-webkit-backdrop-filter: blur(4px);
		backdrop-filter: blur(4px);
		-webkit-mask-image: linear-gradient(to top, #000 55%, transparent);
		mask-image: linear-gradient(to top, #000 55%, transparent);
	}
	.lens {
		position: absolute;
		top: 4px;
		bottom: 4px;
		left: 4px;
		width: calc((100% - 8px) / var(--n));
		border-radius: 999px;
		background: var(--lens);
		box-shadow:
			inset 0 1px 1px rgb(255 255 255 / 0.6),
			inset 0 0 0 0.5px rgb(255 255 255 / 0.35),
			0 2px 10px rgb(0 0 0 / 0.08);
		transform: translateX(calc(var(--li) * 100%)) scale(calc(1 + var(--ls)), calc(1 - var(--ls) * 0.35));
		transition: scale 340ms cubic-bezier(0.25, 1.6, 0.45, 1);
	}
	.lens.held {
		scale: 1.14 1.2;
		background: rgb(255 255 255 / 0.32);
		-webkit-backdrop-filter: blur(3px) saturate(1.8) brightness(1.1);
		backdrop-filter: blur(3px) saturate(1.8) brightness(1.1);
	}
	.tb {
		position: relative;
		display: grid;
		justify-items: center;
		align-content: center;
		gap: 2px;
		color: var(--label);
		font-size: 0.62rem;
		font-weight: 600;
		letter-spacing: 0;
		border-radius: 999px;
	}
	.tb[aria-current='page'] {
		color: var(--accent-text);
	}

	/* ------------------------------------------------ sidebar (desktop) */
	.sidebar {
		display: none;
	}
	@media (min-width: 721px) {
		.dock,
		.dock-edge {
			display: none;
		}
		.sidebar {
			position: absolute;
			z-index: 20;
			top: 12px;
			left: 12px;
			bottom: 12px;
			width: calc(var(--side) - 24px);
			display: flex;
			flex-direction: column;
			gap: 2px;
			padding: 16px 8px 8px;
			border-radius: 28px;
			background: var(--sidebar);
			--glass-blur: 30px;
			overflow-y: auto;
		}
		.sidebar nav {
			display: grid;
			gap: 2px;
		}
		.brand {
			display: flex;
			align-items: center;
			gap: 8px;
			padding: 4px 8px 20px;
			font-size: var(--f-body);
			font-weight: 600;
		}
		.side-item {
			display: flex;
			align-items: center;
			gap: 10px;
			min-height: 36px;
			padding: 0 12px;
			border-radius: 999px;
			color: var(--label);
			font-size: var(--f-sub);
			text-align: left;
			transition: background 160ms var(--ease);
		}
		.side-item :global(.glyph) {
			color: var(--label-2);
		}
		.side-item:hover {
			background: var(--fill-3);
		}
		.side-item[aria-current='page'] {
			background: var(--lens);
			font-weight: 500;
			box-shadow:
				inset 0 1px 0 rgb(255 255 255 / 0.5),
				0 1px 4px rgb(0 0 0 / 0.06);
		}
		.side-item[aria-current='page'] :global(.glyph) {
			color: var(--accent-text);
		}
		.grow {
			flex: 1;
			min-width: 0;
		}
		.sdot {
			flex: none;
			width: 8px;
			height: 8px;
			border-radius: 50%;
			background: var(--accent);
		}
		.side-me {
			display: flex;
			align-items: center;
			gap: 10px;
			margin-top: auto;
			padding: 8px 6px;
			border-radius: 20px;
			text-align: left;
			font-size: var(--f-sub);
		}
		.side-me:hover {
			background: var(--fill-3);
		}
		.avatar {
			display: grid;
			place-items: center;
			flex: none;
			width: 32px;
			height: 32px;
			border-radius: 50%;
			font-weight: 600;
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.lens {
			transform: translateX(calc(round(var(--li)) * 100%));
		}
	}
</style>
