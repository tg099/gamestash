<script lang="ts" module>
	export interface Action {
		label: string;
		role?: 'destructive' | 'default';
		run: () => void;
	}
</script>

<script lang="ts">
	import { t } from './i18n.svelte.ts';
	import { onDestroy, tick, untrack } from 'svelte';
	import { Spring } from './motion.ts';
	import { nav, pages } from './ui.svelte.ts';

	// A question for the few genuinely destructive moments (and a short list of actions): a bar docked
	// at the bottom of the content area, like the bar for unsaved changes. Nothing is blocked or dimmed;
	// Escape or "Cancel" puts it away, and moving elsewhere does too.
	let {
		open = $bindable(false),
		title,
		message = '',
		actions
	}: { open?: boolean; title: string; message?: string; actions: Action[] } = $props();

	let mounted = $state(false);
	let p = $state(0);
	let first: HTMLButtonElement | undefined = $state();
	let restore: HTMLElement | null = null;
	const spring = new Spring(0, (v) => (p = v), 0.002);
	onDestroy(() => spring.stop());
	// two of these can be mounted (the app's and the queue's): ids of their own
	const uid = $props.id();

	$effect(() => {
		const o = open;
		untrack(async () => {
			if (o) {
				restore = document.activeElement as HTMLElement | null;
				mounted = true;
				await tick();
				if (!open) return;
				first?.focus({ preventScroll: true });
				spring.to(1, { response: 0.32 });
			} else if (mounted) {
				const done = await spring.to(0, { response: 0.24 });
				if (done) {
					mounted = false;
					if (restore?.isConnected) restore.focus({ preventScroll: true });
				}
			}
		});
	});

	// a question about what was on screen: once the place changes (another tab, a page opened or
	// closed), it no longer belongs to anything
	let where = '';
	const here = () => `${nav.tab}|${nav.sub}|${pages.depth}`;
	$effect(() => {
		const now = here();
		const o = open;
		untrack(() => {
			if (!o) where = '';
			else if (!where) where = now;
			else if (where !== now) open = false;
		});
	});

	function choose(a?: Action) {
		open = false;
		a?.run();
	}
	function onkeydown(e: KeyboardEvent) {
		if (open && e.key === 'Escape') {
			e.preventDefault();
			e.stopPropagation();
			open = false;
		}
	}

	// above the pages and the tab bar, outside anything that could be made inert under it
	function portal(node: HTMLElement) {
		document.body.appendChild(node);
		return { destroy: () => node.remove() };
	}
</script>

<svelte:window {onkeydown} />

{#if mounted}
	<div class="dock" use:portal style:--p={p}>
		<div class="bar glass strong" role="alertdialog" aria-modal="false" aria-labelledby="{uid}-title" aria-describedby={message ? `${uid}-msg` : undefined} inert={!open}>
			<div class="text">
				<p id="{uid}-title" class="title">{title}</p>
				{#if message}<p id="{uid}-msg" class="msg">{message}</p>{/if}
			</div>
			<div class="acts">
				<button class="pb pb-gray" onclick={() => choose()}>{t('common.cancel')}</button>
				{#each actions as a, i}
					{#if i === 0}
						<button bind:this={first} class="pb {a.role === 'destructive' ? 'danger-fill' : 'pb-gray'}" onclick={() => choose(a)}>{a.label}</button>
					{:else}
						<button class="pb {a.role === 'destructive' ? 'danger-fill' : 'pb-gray'}" onclick={() => choose(a)}>{a.label}</button>
					{/if}
				{/each}
			</div>
		</div>
	</div>
{/if}

<style>
	/* the dock is the bar's own strip at the bottom of the content area (right of the sidebar):
	   what scrolls beneath fades into it; it takes no taps itself */
	.dock {
		position: fixed;
		z-index: 400;
		left: var(--side);
		right: 0;
		bottom: 0;
		padding: 32px 16px max(16px, var(--safe-bottom));
		background: linear-gradient(to bottom, transparent, color-mix(in srgb, var(--bg) 85%, transparent) 32px);
		opacity: min(1, calc(var(--p) * 1.4));
		pointer-events: none;
	}
	.bar {
		pointer-events: auto;
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 12px 16px;
		max-width: 736px;
		margin: 0 auto;
		padding: 12px 12px 12px 22px;
		border-radius: 28px;
		transform: translate3d(0, calc((1 - var(--p)) * 28px), 0);
	}
	.text {
		flex: 1 1 260px;
		min-width: 0;
	}
	.title {
		font-size: var(--f-body);
		font-weight: 600;
	}
	.msg {
		margin-top: 2px;
		font-size: var(--f-foot);
		line-height: 1.35;
		color: var(--label-2);
	}
	.acts {
		display: flex;
		flex-wrap: wrap;
		justify-content: flex-end;
		gap: 8px;
		margin-left: auto;
	}
	.pb {
		min-height: 40px;
		padding: 0 18px;
		font-size: var(--f-sub);
	}
	.danger-fill {
		background: var(--red);
		color: #fff;
	}
	@media (max-width: 720px) {
		/* above the floating tab bar, which brings its own edge */
		.dock {
			padding: 24px 12px 0;
			bottom: calc(var(--safe-bottom) + 10px + 64px + 8px);
			background: none;
		}
		.bar {
			padding: 16px;
		}
		/* text over the buttons, the buttons sharing the width */
		.acts {
			width: 100%;
			margin-left: 0;
		}
		.acts .pb {
			flex: 1 1 0;
			min-height: 44px;
			padding: 0 12px;
			white-space: normal;
			text-align: center;
			line-height: 1.2;
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.bar {
			transform: none;
		}
	}
</style>
