<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import ReverseProgress from './ReverseProgress.svelte';
	import { reverse } from './reverse.svelte.ts';

	// Rückwärts-Import of one game: this browser runs on the PC where it is installed. It reads the game
	// folder the person picks; the run itself (asking for the plan, sending the chunks the cache lacks)
	// goes on in the background, also when this sheet is closed. Nothing on the PC is written.
	let { open = $bindable(false), appId, game, ondone }: { open?: boolean; appId: number; game: string; ondone?: () => void } = $props();

	let input: HTMLInputElement | undefined = $state();

	/** the picked folder's files by path inside the game folder, lower case (Windows doesn't mind case) */
	function index(files: FileList, strip: number): Map<string, File> {
		const map = new Map<string, File>();
		for (const f of Array.from(files)) {
			const parts = (f.webkitRelativePath || f.name).split('/');
			map.set(parts.slice(strip).join('/').toLowerCase(), f);
		}
		return map;
	}

	async function picked() {
		if (!input?.files?.length) return;
		// the game folder itself, or the folder above it ("common"): the run takes whichever finds more
		const files = [index(input.files, 1), index(input.files, 2)];
		input.value = '';
		await reverse.start([{ app_id: appId, name: game, files }]);
		ondone?.();
	}

	// this game's run (or its result); another run going on blocks a second one
	const mine = $derived(reverse.current?.app_id === appId || (!reverse.running && reverse.results.some((r) => r.app_id === appId)));
	const other = $derived(reverse.running && reverse.current?.app_id !== appId);
</script>

<Sheet bind:open label={t('rev.title')}>
	{#snippet header()}
		<SheetBar title={t('rev.title')} confirm={{ label: t('common.done'), run: () => (open = false) }} />
	{/snippet}
	<div class="body">
		{#if mine}
			<ReverseProgress />
			{#if !reverse.running}
				<div class="section"><button class="pb pb-gray wide" onclick={() => reverse.reset()}>{t('rev.again')}</button></div>
			{/if}
		{:else}
			<div class="section">
				<div class="group pad">
					<p class="t-sub">{t('rev.intro', { game })}</p>
					<p class="t-foot t-2">{t('rev.where')}</p>
				</div>
				<p class="section-foot warn-text">{t('rev.test')}</p>
			</div>
			{#if other}
				<div class="section"><p class="section-foot first">{t('rev.lib.busy', { game: reverse.current?.name ?? '' })}</p></div>
				<ReverseProgress results={false} />
			{:else}
				<div class="section">
					<input class="hidden" type="file" multiple bind:this={input} onchange={picked} {...{ webkitdirectory: true }} />
					<button class="pb pb-fill wide" onclick={() => input?.click()}><Glyph name="disk" size={18} weight={2.2} />{t('rev.pick')}</button>
					<p class="section-foot">{t('rev.pickHint')}</p>
				</div>
			{/if}
		{/if}
	</div>
</Sheet>

<style>
	.body {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
	}
	.section {
		margin-bottom: 24px;
	}
	.pad {
		display: grid;
		gap: 8px;
		padding: 16px 20px;
	}
	.wide {
		width: calc(100% - 32px);
		margin: 0 16px;
		gap: 8px;
	}
	.hidden {
		display: none;
	}
</style>
