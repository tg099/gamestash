<script lang="ts">
	import Glyph from './Glyph.svelte';
	import { t } from './i18n.svelte.ts';
	import { pageContext } from './Sheet.svelte';
	import { ui } from './ui.svelte.ts';

	// Top row of a pushed page (Sheet). The page's large title sits in its content; this row says where
	// the page was opened from and takes the page's one action ("Speichern") on the right.
	// Desktop: the path ("Einstellungen › Personen ›"), each step a way back; the page's own name joins
	// it once the large title has scrolled away. Phone: "‹ Personen" – back to where you came from –
	// and the name in the middle once the large title is gone.
	let {
		title,
		titleShown,
		confirm
	}: {
		title: string;
		/** the content shows the name itself (a game's hero): whether that has scrolled away by now */
		titleShown?: boolean;
		confirm?: { label: string; run: () => void; disabled?: boolean };
	} = $props();

	const pg = pageContext();
	const own = $derived(titleShown !== undefined);
	$effect.pre(() => pg?.setTitle(title, own));

	const crumbs = $derived(pg?.crumbs ?? []);
	const shown = $derived(own ? !!titleShown : !!pg?.titleGone);
	const parent = $derived(crumbs[crumbs.length - 1]?.label ?? t('common.back'));
</script>

<div class="sbar" class:phone={ui.phone}>
	{#if ui.phone}
		<div class="side">
			<button class="gbtn glass lq back" onclick={() => pg?.close()} aria-label={t('nav.back', { label: parent })}>
				<Glyph name="chevronLeft" size={20} weight={2.6} />
				<span class="clip">{parent}</span>
			</button>
		</div>
		<p class="title clip" class:hidden={!shown} aria-hidden={!shown || undefined}>{title}</p>
	{:else}
		<nav class="crumbs" aria-label={t('nav.path')}>
			{#each crumbs as c, i (i)}
				<button class="crumb clip" onclick={c.run}>{c.label}</button>
				<span class="sep" aria-hidden="true"><Glyph name="chevronRight" size={14} weight={2.4} /></span>
			{/each}
			<span class="here clip" class:hidden={!shown} aria-current="page">{title}</span>
		</nav>
	{/if}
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
		grid-template-columns: minmax(0, 1fr) auto;
		align-items: center;
		gap: 12px;
		max-width: var(--page-col, none);
		height: var(--bar);
		padding: 0 16px;
	}
	/* the buttons keep their words; the title in between gives way */
	.sbar.phone {
		grid-template-columns: auto minmax(0, 1fr) auto;
		gap: 8px;
	}
	.side {
		display: flex;
		min-width: 0;
	}
	.end {
		justify-content: flex-end;
	}
	.back {
		max-width: 58vw; /* a long name is cut, not the title pushed out */
		min-width: 0;
		padding: 0 14px 0 8px;
		gap: 2px;
		grid-template-columns: auto minmax(0, 1fr);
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
		justify-self: center;
		max-width: 100%;
		text-align: center;
		font-size: var(--f-body);
		font-weight: 600;
		transition: opacity 200ms var(--ease);
	}
	.hidden {
		opacity: 0;
	}

	/* ------------------------------------------------ desktop: the path */
	.crumbs {
		display: flex;
		align-items: center;
		gap: 4px;
		min-width: 0;
		font-size: var(--f-sub);
	}
	.crumb {
		flex: 0 1 auto;
		min-width: 0;
		min-height: 32px;
		padding: 0 8px;
		margin: 0 -4px;
		border-radius: 999px;
		color: var(--label-2);
		font-weight: 500;
		transition:
			background 160ms var(--ease),
			color 160ms var(--ease);
	}
	.crumb:first-child {
		margin-left: -8px;
	}
	.crumb:hover {
		background: var(--fill-3);
		color: var(--label);
	}
	.sep {
		display: inline-grid;
		flex: none;
		color: var(--label-3);
	}
	.here {
		flex: 0 2 auto;
		min-width: 0;
		font-weight: 600;
		transition: opacity 200ms var(--ease);
	}
	.here.hidden {
		flex: 0 0 0;
		max-width: 0;
		pointer-events: none;
	}

	/* a confirm that can't be used yet: plain and quiet, not a faded tint */
	.sbar :global(.gbtn:disabled) {
		opacity: 1;
		background: var(--fill-3);
		color: var(--label-3);
	}
	@media (min-width: 721px) {
		/* the row lines up with the sidebar's header, as on the tabs' pages; the path starts where
		   the title and the boxes below start */
		.sbar {
			padding: 16px 32px 0;
		}
	}
</style>
