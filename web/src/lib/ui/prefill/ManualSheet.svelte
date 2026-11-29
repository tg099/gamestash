<script lang="ts">
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { prefill } from './prefill.svelte.ts';

	// Admins: load any files on a cached domain ahead, by their addresses. Handy to try the engine, or for
	// a big download someone will start later. Steam's chunks come from the Steam connection instead.
	let { open = $bindable(false) }: { open?: boolean } = $props();
	let title = $state('');
	let urls = $state('');
	let busy = $state(false);
	const count = $derived(urls.split(/\s+/).filter(Boolean).length);

	$effect(() => {
		if (!open) return;
		title = '';
		urls = '';
	});

	async function save() {
		if (!count || busy) return;
		busy = true;
		try {
			await prefill.manual(title.trim(), urls);
			await prefill.load();
			ui.say(t('prefill.manual.queued', { n: count }), 'downloads');
			open = false;
		} catch (e) {
			ui.fail(e);
		} finally {
			busy = false;
		}
	}
</script>

<Sheet bind:open label={t('prefill.manual.title')}>
	{#snippet header()}
		<SheetBar
			title={t('prefill.manual.title')}
			leading={{ label: t('common.cancel'), run: () => (open = false) }}
			confirm={{ label: t('prefill.manual.go'), run: save, disabled: !count || busy }}
		/>
	{/snippet}
	<div class="wrap">
		<div class="section">
			<div class="group">
				<label class="cell">
					<span class="lbl">{t('prefill.manual.name')}</span>
					<input class="in" bind:value={title} placeholder={t('prefill.manual.namePh')} maxlength="100" autocomplete="off" />
				</label>
			</div>
		</div>
		<div class="section">
			<div class="section-head"><span class="caps">{t('prefill.manual.urls')}</span></div>
			<div class="group">
				<textarea
					class="urls mono"
					bind:value={urls}
					rows="8"
					spellcheck="false"
					autocapitalize="off"
					aria-label={t('prefill.manual.urls')}
					placeholder="http://officecdn.microsoft.com/pr/…/i640.cab"
				></textarea>
			</div>
			<p class="section-foot">{t('prefill.manual.hint')}</p>
		</div>
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.urls {
		display: block;
		width: 100%;
		min-height: 180px;
		padding: 14px 18px;
		border: 0;
		outline: none;
		resize: vertical;
		background: none;
		color: var(--label);
		font-size: var(--f-foot);
		line-height: 1.5;
	}
	.urls::placeholder {
		color: var(--label-3);
	}
</style>
