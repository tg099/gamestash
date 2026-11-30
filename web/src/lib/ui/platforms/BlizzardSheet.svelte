<script lang="ts">
	import { del, post } from '#lib/api.ts';
	import Field from '../Field.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import { platforms } from './platforms.svelte.ts';

	// Which Battle.net games Gamestash knows. No account: the admin picks them; nothing loads before a click.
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
			await platforms.loadBlizzardProducts();
			platforms.load('blizzard');
		} catch (e) {
			if (c === code.trim()) error = (e as Error).message;
			else ui.fail(e);
		} finally {
			busy = null;
		}
	}
</script>

<Sheet bind:open={platforms.pickOpen} label={t('plat.bnet.title')}>
	{#snippet header()}
		<SheetBar title={t('plat.bnet.title')} confirm={{ label: t('common.done'), run: () => (platforms.pickOpen = false) }} />
	{/snippet}
	<div class="body">
		<div class="section">
			<p class="section-foot first">{t('plat.bnet.text')}</p>
			<ul class="group">
				{#each platforms.blizzardProducts ?? [] as p (p.code)}
					<li>
						<div class="cell">
							<span class="grow">
								<span class="b clip">{p.name}</span>
								<span class="b t-foot t-2 mono">{p.code}</span>
							</span>
							<Switch checked={p.added} label={p.name} onchange={(v) => set(p.code, v)} />
						</div>
					</li>
				{/each}
			</ul>
		</div>
		<div class="section">
			<div class="section-head"><span class="caps">{t('plat.bnet.other')}</span></div>
			<div class="other">
				<Field label={t('plat.bnet.code')} bind:value={code} mono hint={t('plat.bnet.codeHint')} {error} />
				<button class="pb pb-fill" onclick={() => set(code.trim(), true)} disabled={busy !== null || !code.trim()}>{t('plat.bnet.add')}</button>
			</div>
		</div>
	</div>
</Sheet>

<style>
	.body {
		padding: 2px 0 calc(var(--safe-bottom) + 32px);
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
