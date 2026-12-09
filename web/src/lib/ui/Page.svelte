<script lang="ts">
	import type { Snippet } from 'svelte';
	import Avatar from './Avatar.svelte';
	import NavBar from './NavBar.svelte';
	import Settle from './Settle.svelte';
	import { ui } from './ui.svelte.ts';

	// A page that scrolls edge to edge under floating glass. Large title (or a custom hero, its
	// title marked with data-title) hands over to the floating title as it scrolls away.
	let {
		title,
		large = true,
		back,
		actions,
		hero,
		avatar = false,
		inline = false,
		chrome = true,
		top = 0,
		pin,
		children
	}: {
		title: string;
		large?: boolean;
		back?: { label: string; run: () => void };
		actions?: Snippet;
		hero?: Snippet;
		avatar?: boolean;
		/** phone: the actions sit in the large title's row (few, small ones), not in a bar above it */
		inline?: boolean;
		/** false: no bar at all – something else floats at the top (the search field on a phone) */
		chrome?: boolean;
		/** with chrome off: room kept at the top for what floats there (px, below the safe area) */
		top?: number;
		/** desktop: the large title stays where it is, and only what starts this far from the left
		   scrolls (the settings' area beside its list). The scroll edge covers just that part. */
		pin?: string;
		children: Snippet;
	} = $props();

	// Phones: a bar row is only kept where it holds something (a back button, actions). Otherwise the
	// large title starts right under the status bar, and the bar only appears once you scroll.
	const inlineActions = $derived(ui.phone && inline && !back && !!actions && large && !hero);
	const barless = $derived(ui.phone && !back && (!actions || inlineActions));
	// in a browser tab there is no status bar inset (the browser's own bar sits above): keep a little air
	const padTop = $derived(!chrome ? `calc(var(--safe-top) + ${top}px)` : barless ? 'max(calc(var(--safe-top) + 6px), 16px)' : undefined);

	let scroller: HTMLElement | undefined = $state();
	let solid = $state(false);

	// Scroll events fire far more often than frames are drawn: measure at most once per frame, and
	// keep what only changes with the layout (bar height, where the title starts) between frames.
	let frame = 0;
	let measured: { title: HTMLElement | null; bar: number; titleTop: number; titleH: number } | null = null;
	function measure(el: HTMLElement) {
		const title = el.querySelector<HTMLElement>('[data-title]');
		const bar = parseFloat(getComputedStyle(el).paddingTop) || 0;
		if (!title) return { title, bar, titleTop: 0, titleH: 0 };
		const r = title.getBoundingClientRect();
		return { title, bar, titleTop: r.top - el.getBoundingClientRect().top + el.scrollTop, titleH: r.height };
	}
	function update() {
		frame = 0;
		const el = scroller;
		if (!el) return;
		const y = el.scrollTop;
		if (y <= 2) {
			solid = false;
			return;
		}
		if (pin) {
			solid = true;
			return;
		}
		if (!measured || (measured.title && !measured.title.isConnected)) measured = measure(el);
		if (!measured.title) {
			solid = true;
			return;
		}
		// the title may start inside the bar (desktop: it shares the row with the buttons); it counts
		// as gone once it has scrolled past where it started, not as soon as it is under the bar
		const bottom = measured.titleTop + measured.titleH - y;
		solid = bottom < Math.min(measured.bar, Math.max(measured.titleTop, 0)) + 4;
	}
	function onscroll() {
		if (!frame) frame = requestAnimationFrame(update);
	}
	$effect(() => {
		const el = scroller;
		if (!el) return;
		// the layout changed (window size, Dynamic Type, the hero's content): measure again
		const ro = new ResizeObserver(() => {
			measured = null;
			onscroll();
		});
		ro.observe(el);
		const first = el.firstElementChild;
		if (first) ro.observe(first);
		return () => {
			ro.disconnect();
			cancelAnimationFrame(frame);
			frame = 0;
		};
	});
</script>

<div class="pg">
	{#if chrome}
		<NavBar title={pin ? '' : title} solid={solid || (!large && !hero)} {back} actions={inlineActions && !solid ? undefined : actions} edge={pin} />
	{:else}
		<!-- nothing but a soft edge under what floats at the top, once content slides beneath it -->
		<span class="top-edge" class:on={solid} style:height="calc(var(--safe-top) + {top + 24}px)" aria-hidden="true"></span>
	{/if}
	<div class="scroller" class:scrolled={solid || (!large && !hero)} class:pinned={!!pin} style:--pin={pin} bind:this={scroller} {onscroll} style:padding-top={padTop}>
		{#if hero}
			{@render hero()}
		{:else if large}
			<header class="large" class:pinned={!!pin}>
				<h1 class="t-large" data-title>{title}</h1>
				{#if inlineActions}<span class="inline-actions" class:gone={solid}>{@render actions?.()}</span>{/if}
				{#if avatar}<span class="av"><Avatar /></span>{/if}
			</header>
		{/if}
		<Settle>{@render children()}</Settle>
	</div>
</div>

<style>
	.pg {
		position: absolute;
		inset: 0;
		background: var(--bg);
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
	.large {
		display: flex;
		align-items: flex-end;
		justify-content: space-between;
		gap: 12px;
		padding: 0 16px 16px;
	}
	.av {
		margin-bottom: 2px;
	}
	.inline-actions {
		display: flex;
		align-items: center;
		gap: 8px;
		margin: 0 -4px 2px auto;
		/* as tall as its buttons before they arrive, or the title moves when they do */
		min-height: 44px;
		transition: opacity 200ms var(--ease);
	}
	/* the large title's row (with avatar) when there is no bar */
	.large:has(.inline-actions) {
		align-items: center;
	}
	.inline-actions.gone {
		opacity: 0;
		pointer-events: none;
	}
	.top-edge {
		position: absolute;
		z-index: 5;
		top: 0;
		left: 0;
		right: 0;
		pointer-events: none;
		background: linear-gradient(to bottom, color-mix(in srgb, var(--bg) 80%, transparent), transparent);
		-webkit-backdrop-filter: blur(10px) saturate(1.6);
		backdrop-filter: blur(10px) saturate(1.6);
		-webkit-mask-image: linear-gradient(to bottom, #000 55%, transparent);
		mask-image: linear-gradient(to bottom, #000 55%, transparent);
		opacity: 0;
		transition: opacity 260ms var(--ease);
	}
	.top-edge.on {
		opacity: 1;
	}
	@media (min-width: 721px) {
		/* with a visible scrollbar (mouse attached, or always on): keep its room on short pages
		   too, or everything moves sideways when one page scrolls and the next does not */
		.scroller {
			scrollbar-gutter: stable;
		}
		/* desktop: the large title shares the row with the buttons on the right instead of
		   sitting under an empty bar */
		.large {
			/* centred on the row of the buttons and the sidebar's header */
			margin-top: calc(var(--bar) * -1 + 23px);
			padding: 0 32px 24px;
			align-items: center;
		}
		.av {
			display: none;
		}
		/* sticks exactly where it sits at rest (its top margin), so it never moves */
		.large.pinned {
			position: sticky;
			top: calc(var(--bar) * -1 + 23px);
			z-index: 1;
			pointer-events: none;
		}
	}
</style>
