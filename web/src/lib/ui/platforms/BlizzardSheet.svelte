<script lang="ts">
	import { del, post } from '#lib/api.ts';
	import Field from '../Field.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { platforms } from './platforms.svelte.ts';

	// Battle.net games Gamestash doesn't know by itself, added by product code. The known ones are always
	// in the library; nothing loads before a click.
	let code = $state('');
	let busy = $state<string | null>(null);
	let error = $state('');

	$effect(() => {
		if (!platforms.pickOpen) return;
		code = '';
		error = '';
		platforms.loadBlizzardProducts();
	});

	async function set(c: string, on: boolean) {
		busy = c;
		error = '';
		try {
			if (on) await post('/api/blizzard/products', { code: c });
			else await del(`/api/blizzard/products/${encodeURIComponent(c)}`);
			if (on) code = '';
			await platforms.loadBlizzardProducts();
			platforms.load('blizzard');
		} catch (e) {
			if (on) error = (e as Error).message;
			else ui.fail(e);
		} finally {
			busy = null;
		}
	}
</script>

<Sheet bind:open={platforms.pickOpen} label={t('plat.bnet.title')}>
	{#snippet header()}
		<SheetBar title={t('plat.bnet.title')} />
	{/snippet}
	<div class="body">
		{#if platforms.blizzardProducts?.length}
			<div class="section">
				<div class="section-head"><span class="caps">{t('plat.bnet.added')}</span></div>
				<ul class="group">
					{#each platforms.blizzardProducts as p (p.code)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip">{p.name}</span>
									<span class="b t-foot t-2 mono">{p.code}</span>
								</span>
								<button class="pb" onclick={() => set(p.code, false)} disabled={busy !== null}>{t('plat.bnet.remove')}</button>
							</div>
						</li>
					{/each}
				</ul>
			</div>
		{/if}
		<div class="section">
			<div class="section-head"><span class="caps">{t('plat.bnet.other')}</span></div>
			<p class="section-foot first">{t('plat.bnet.text')}</p>
			<div class="other">
				<Field label={t('plat.bnet.code')} bind:value={code} mono hint={t('plat.bnet.codeHint')} {error} />
				<button class="pb pb-fill" onclick={() => set(code.trim(), true)} disabled={busy !== null || !code.trim()}>{t('plat.bnet.add')}</button>
			</div>
		</div>
	</div>
</Sheet>

<style>
	.body {
		padding: 2px 0 8px;
	}
	.section {
		margin-bottom: 24px;
	}
	.first {
		margin-top: 0;
		margin-bottom: 12px;
	}
	.mono {
		font-family: var(--mono, ui-monospace, monospace);
	}
	.other {
		display: grid;
		gap: 12px;
		margin: 0 16px;
	}
</style>
