<script lang="ts" module>
	import { getContext } from 'svelte';

	let counter = 0;
	const KEY = Symbol('page');

	export type PageContext = {
		/** back one page */
		close: () => void;
		/** where the page was opened from: the tab or settings area, then the pages under it */
		readonly crumbs: Crumb[];
		/** the page's large title has scrolled away under the bar */
		readonly titleGone: boolean;
		/** the bar names the page; `own`: the content shows that name itself (a game's hero) */
		setTitle: (title: string, own: boolean) => void;
	};

	/** for the page's own bar (SheetBar) */
	export function pageContext(): PageContext | undefined {
		return getContext(KEY);
	}
</script>

<script lang="ts">
	import { onDestroy, setContext, tick, untrack, type Snippet } from 'svelte';
	import type { Crumb } from './ui.svelte.ts';
	import { settled } from '#lib/api.ts';
	import { project, reducedMotion, Spring, VelocityTracker } from './motion.ts';
	import SheetBar from './SheetBar.svelte';
	import { crumbsOf, pages } from './ui.svelte.ts';

	// A page pushed over the current view, the way a navigation stack does it: it fades in, coming
	// a short way from the right (a full-width slide was too much), and covers the content area (the sidebar and the phone's tab bar stay; in the desktop's
	// settings also the list of areas), and it has a history entry of its own, so Back – ours, the
	// browser's, Android's – takes it away again. Pages opened from a page stack on top of it.
	// Phones: an edge swipe from the left goes back. Every page starts like a tab's page: its large
	// title on the left, with the path to it above (desktop) or "‹ where you came from" (phone).
	let {
		open = $bindable(false),
		scrollY = $bindable(0),
		label,
		class: cls = '',
		style = '',
		fill: _fill = false,
		onclosed,
		header,
		children
	}: {
		open?: boolean;
		/** how far the page is scrolled, for bars that hand over to a title in the content */
		scrollY?: number;
		label: string;
		class?: string;
		style?: string;
		/** no longer used: every page takes the whole content area */
		fill?: boolean;
		onclosed?: () => void;
		header?: Snippet;
		children?: Snippet;
	} = $props();

	const id = ++counter;
	let mounted = $state(false);
	let leaving = $state(false);
	/** horizontal offset in px: 0 = in place, SOFT (fading) or W (dragged) = away */
	let x = $state(0);
	let W = 1000;
	/** opening and closing travel only this far and fade; a finger at the edge moves the page all the way */
	const SOFT = 24;
	let soft = $state(true);
	const opacity = $derived(soft ? Math.min(1, Math.max(0, 1 - x / SOFT)) : 1);
	let shown = false;
	let pageEl: HTMLElement | undefined = $state();
	let bodyEl: HTMLElement | undefined = $state();
	let restoreFocus: HTMLElement | null = null;
	let leaveTimer: ReturnType<typeof setTimeout> | null = null;
	const rm = reducedMotion();

	const spring = new Spring(0, (v) => (x = v));

	const index = $derived(mounted ? pages.index(id) : -1);
	const isTop = $derived(mounted && pages.isTop(id));
	const hidden = $derived(mounted && pages.coveredAbove(id));

	let barTitle = $state('');
	let ownTitle = $state(false);
	let titleEl: HTMLElement | undefined = $state();
	let headEl: HTMLElement | undefined = $state();
	const title = $derived(barTitle || label);
	const crumbs = $derived(mounted ? crumbsOf(id) : []);
	const titleGone = $derived(!!titleEl && !!headEl && scrollY > titleEl.offsetTop + titleEl.offsetHeight - headEl.offsetHeight);

	setContext<PageContext>(KEY, {
		close: () => dismiss(),
		get crumbs() {
			return crumbs;
		},
		get titleGone() {
			return titleGone;
		},
		setTitle: (t, own) => {
			barTitle = t;
			ownTitle = own;
		}
	});

	$effect(() => {
		if (mounted) pages.setLabel(id, title);
	});

	$effect(() => {
		const o = open;
		untrack(() => {
			if (o && !shown) present();
			else if (!o && shown) dismiss();
		});
	});

	async function present(v = 0) {
		if (leaveTimer) {
			clearTimeout(leaveTimer);
			leaveTimer = null;
		}
		shown = true;
		open = true;
		leaving = false;
		pages.add(id, close, title);
		if (!mounted) {
			W = window.innerWidth;
			restoreFocus = document.activeElement as HTMLElement | null;
			soft = true;
			spring.set(rm ? 0 : SOFT);
			mounted = true;
			scrollY = 0;
			await tick();
			pageEl?.focus({ preventScroll: true });
			// what the page shows comes in while it is still off screen: it slides in complete
			// instead of rows arriving and moving under the reader's eyes
			if (!rm) {
				await settled(500);
				if (!shown || drag) return;
			}
		}
		if (rm) return arrived();
		spring.to(0, { damping: 1, response: soft ? 0.3 : 0.38, velocity: v }).then((done) => done && arrived());
	}

	function arrived() {
		soft = true;
		if (shown) pages.setCovers(id, true);
	}

	function close(instant = false) {
		dismiss(0, instant);
	}

	function dismiss(v = 0, instant = false) {
		if (!shown) return;
		shown = false;
		open = false;
		pages.hide(id);
		if (instant) return finish();
		if (rm) {
			leaving = true;
			if (leaveTimer) clearTimeout(leaveTimer);
			leaveTimer = setTimeout(() => {
				leaveTimer = null;
				finish();
			}, 200);
			return;
		}
		// let go after a swipe: on out of the window; otherwise a short fade
		spring.to(soft ? SOFT : W, { damping: 1, response: soft ? 0.24 : 0.34, velocity: Math.max(v, 0) }).then((done) => done && finish());
	}

	function finish() {
		if (leaveTimer) {
			clearTimeout(leaveTimer);
			leaveTimer = null;
		}
		if (shown) return;
		spring.stop();
		leaving = false;
		mounted = false;
		pages.remove(id);
		if (restoreFocus?.isConnected) restoreFocus.focus({ preventScroll: true });
		onclosed?.();
	}

	onDestroy(() => {
		if (leaveTimer) {
			clearTimeout(leaveTimer);
			leaveTimer = null;
		}
		spring.stop();
		if (shown) pages.hide(id);
		pages.remove(id);
	});

	// ------------------------------------------------------------ edge swipe (phones)
	// A finger that starts at the left edge and moves right takes the page with it, 1:1; let go and
	// it either finishes going back or springs into place, by where it would come to rest.
	const tracker = new VelocityTracker();
	let drag: { x0: number; v0: number } | null = null;
	let t: { x: number; y: number; decided: boolean; active: boolean } | null = null;

	function tstart(e: TouchEvent) {
		if (rm || e.touches.length !== 1 || !isTop) return;
		const p0 = e.touches[0];
		t = p0.clientX < 28 ? { x: p0.clientX, y: p0.clientY, decided: false, active: false } : null;
	}
	function tmove(e: TouchEvent) {
		if (!t) return;
		const p0 = e.touches[0];
		const dx = p0.clientX - t.x;
		const dy = p0.clientY - t.y;
		if (!t.decided) {
			if (Math.abs(dx) < 8 && Math.abs(dy) < 8) return;
			t.decided = true;
			t.active = dx > 0 && Math.abs(dx) > Math.abs(dy) * 1.2;
			if (t.active) {
				spring.stop();
				soft = false;
				drag = { x0: t.x, v0: x };
				tracker.reset();
				tracker.add(t.x, 0);
				// what lies underneath shows while the page is moved aside
				pages.setCovers(id, false);
			}
		}
		if (t.active && drag) {
			e.preventDefault();
			spring.set(Math.max(0, drag.v0 + p0.clientX - drag.x0));
			tracker.add(p0.clientX, 0);
		}
	}
	function tend() {
		const wasDrag = !!drag;
		t = null;
		if (!wasDrag) return;
		drag = null;
		const v = tracker.get().x;
		const back = Math.abs(v) > 500 ? v > 0 : x + project(v) > W * 0.5;
		if (back) dismiss(v);
		else spring.to(0, { damping: 1, response: 0.34, velocity: v }).then((done) => done && arrived());
	}
	$effect(() => {
		const el = pageEl;
		if (!el) return;
		el.addEventListener('touchmove', tmove, { passive: false });
		return () => el.removeEventListener('touchmove', tmove);
	});

	// pages live in the shell's content area, above the tab's view (and outside it: the view becomes
	// inert while it is covered); without the shell, above everything
	function portal(node: HTMLElement) {
		(document.getElementById('gs-pages') ?? document.body).appendChild(node);
		return { destroy: () => node.remove() };
	}

	function onkeydown(e: KeyboardEvent) {
		// an open confirmation takes the Escape itself (every page and confirmation listens on the
		// window, so stopPropagation can't keep it from us); it stays in the document while it fades out
		if (e.key !== 'Escape' || e.defaultPrevented || !mounted || !shown || !isTop) return;
		if (document.querySelector('[role="alertdialog"]')) return;
		e.preventDefault();
		dismiss();
	}
</script>

<svelte:window {onkeydown} />

{#if mounted}
	<section
		bind:this={pageEl}
		use:portal
		class="page {cls}"
		class:leaving
		class:rm
		class:moving={x > 0.5}
		class:dragged={!soft && x > 0.5}
		class:hidden
		aria-label={label}
		tabindex="-1"
		inert={!isTop}
		aria-hidden={!isTop || undefined}
		style:z-index={1 + Math.max(index, 0)}
		style="--x:{x}px; {rm ? "" : `opacity:${opacity};`} {style}"
		ontouchstart={tstart}
		ontouchend={tend}
		ontouchcancel={tend}
	>
		<!-- svelte-ignore a11y_no_static_element_interactions -->
		<div class="scroller" class:scrolled={scrollY > 2} bind:this={bodyEl} onscroll={() => (scrollY = bodyEl?.scrollTop ?? 0)}>
			<div class="col">
				{#if !ownTitle}<h1 class="t-large ptitle" bind:this={titleEl}>{title}</h1>{/if}
				{@render children?.()}
			</div>
		</div>
		<header class="head" class:solid={scrollY > 2} bind:this={headEl}>
			<span class="edge" aria-hidden="true"></span>
			{#if header}{@render header()}{:else}<SheetBar title={label} />{/if}
		</header>
	</section>
{/if}

<style>
	.page {
		position: absolute;
		inset: 0;
		background: var(--bg);
		color: var(--label);
		outline: none;
		pointer-events: auto;
		transform: translate3d(var(--x), 0, 0);
	}
	.page.moving {
		will-change: transform, opacity;
	}
	/* pulled aside by a finger: a soft shadow on its leading edge separates it from what it lies over */
	.page.dragged {
		box-shadow: -10px 0 30px -12px rgb(0 0 0 / 0.28);
	}
	/* under another page that is fully in place: nothing to draw */
	.page.hidden {
		visibility: hidden;
	}
	.scroller {
		position: absolute;
		inset: 0;
		isolation: isolate;
		overflow-y: auto;
		overscroll-behavior-y: contain;
		padding-top: calc(var(--safe-top) + var(--bar));
		padding-left: var(--side);
		padding-bottom: var(--chrome-bottom, 24px);
		-webkit-overflow-scrolling: touch;
	}
	/* one readable column on the left, where every page starts: rows never stretch across a wide window */
	.col {
		max-width: var(--page-col);
	}
	.ptitle {
		padding: 0 16px 20px;
		overflow-wrap: anywhere;
	}
	.head {
		position: absolute;
		top: 0;
		left: var(--side);
		right: 0;
		z-index: 5;
		padding-top: var(--safe-top);
	}
	/* scroll edge as on the tabs' pages: blur and a wash of the page colour once content is under it */
	.edge {
		position: absolute;
		inset: 0 0 -28px calc(-1 * var(--side));
		background: linear-gradient(to bottom, color-mix(in srgb, var(--bg) 88%, transparent), color-mix(in srgb, var(--bg) 74%, transparent) calc(100% - 28px), transparent);
		-webkit-backdrop-filter: blur(10px) saturate(1.6);
		backdrop-filter: blur(10px) saturate(1.6);
		-webkit-mask-image: linear-gradient(to bottom, #000 calc(100% - 40px), transparent);
		mask-image: linear-gradient(to bottom, #000 calc(100% - 40px), transparent);
		opacity: 0;
		pointer-events: none;
		transition: opacity 260ms var(--ease);
	}
	.head.solid .edge {
		opacity: 1;
	}
	.page {
		--page-col: 100%;
	}
	@media (min-width: 721px) {
		.page {
			/* the settings' area column (920px) and its inset */
			--page-col: 952px;
		}
		.ptitle {
			padding-bottom: 28px;
		}
		.scroller {
			scrollbar-gutter: stable;
		}
		.col {
			padding: 0 16px;
		}
	}

	/* reduced motion: a calm cross-fade instead of travel */
	.page.rm {
		animation: fade 200ms ease both;
	}
	.page.rm.leaving {
		opacity: 0;
		transition: opacity 180ms var(--ease);
	}
	@keyframes fade {
		from {
			opacity: 0;
		}
	}
</style>
