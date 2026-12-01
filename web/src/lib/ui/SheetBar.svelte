<script lang="ts">
	import Glyph from './Glyph.svelte';
	import { t } from './i18n.svelte.ts';
	import { pageContext } from './Sheet.svelte';

	// Top bar of a pushed page (Sheet): back on the left, the title in the middle, the page's one
	// action on the right as a plain word ("Speichern"). There is always a way back, also when the
	// page doesn't name one: it closes the page.
	let {
		title,
		titleShown = true,
		leading,
		confirm
	}: {
		title: string;
		/** false while the same title is still visible in the content below (it fades in once that scrolls away) */
		titleShown?: boolean;
		/** what Back says and does (default: "Back", closes the page); `icon` is no longer used */
		leading?: { label: string; icon?: 'x' | 'chevronLeft'; run: () => void };
		confirm?: { label: string; run: () => void; disabled?: boolean };
	} = $props();

	const pg = pageContext();
	const backLabel = $derived(leading?.label ?? t('common.back'));
	function back() {
		if (leading) leading.run();
		else pg?.close();
	}
</script>

<div class="sbar">
	<div class="side">
		<button class="gbtn glass lq back" onclick={back} title={backLabel}>
			<Glyph name="chevronLeft" size={20} weight={2.6} />
			<span class="clip">{backLabel}</span>
		</button>
	</div>
	<p class="title clip" class:hidden={!titleShown} aria-hidden={!titleShown || undefined}>{title}</p>
	<div class="side end">
		{#if confirm}
			<button class="gbtn glass tint lq act" onclick={confirm.run} disabled={confirm.disabled}>{confirm.label}</button>
		{/if}
	</div>
</div>

<style>
	.sbar {
		position: relative;
		display: grid;
		grid-template-columns: minmax(0, 1fr) auto minmax(0, 1fr);
		align-items: center;
		gap: 8px;
		max-width: var(--page-col, none);
		height: var(--bar);
		margin: 0 auto;
		padding: 0 16px;
	}
	.side {
		display: flex;
		min-width: 0;
	}
	.end {
		justify-content: flex-end;
	}
	.back {
		max-width: 100%;
		min-width: 0;
		padding: 0 14px 0 8px;
		gap: 2px;
	}
	.back .clip {
		min-width: 0;
	}
	.act {
		max-width: 100%;
		padding: 0 18px;
		font-weight: 600;
	}
	.title {
		max-width: min(46vw, 420px);
		text-align: center;
		font-size: var(--f-body);
		font-weight: 600;
		transition: opacity 200ms var(--ease);
	}
	.title.hidden {
		opacity: 0;
	}
	/* a confirm that can't be used yet: plain and quiet, not a faded tint */
	.sbar :global(.gbtn:disabled) {
		opacity: 1;
		background: var(--fill-3);
		color: var(--label-3);
	}
	@media (min-width: 721px) {
		/* the row lines up with the sidebar's header, as on the tabs' pages */
		.sbar {
			padding: 16px 32px 0;
		}
	}
</style>
