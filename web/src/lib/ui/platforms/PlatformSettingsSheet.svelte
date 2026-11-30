<script lang="ts">
	import { api, post, put } from '#lib/api.ts';
	import { serviceName } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import ModePicker from '../steam/ModePicker.svelte';
	import type { Mode } from '../steam/steam.svelte.ts';
	import { platforms, type PSettings, type Service } from './platforms.svelte.ts';

	// A platform's defaults for all its games: how updates are handled and (Battle.net) the languages.
	let { service }: { service: Service } = $props();
	let s = $state<PSettings | null>(null);
	let syncing = $state(false);
	const LOCALES = ['deDE', 'enUS', 'enGB', 'frFR', 'esES', 'itIT', 'plPL', 'ruRU', 'ptBR', 'koKR', 'zhTW', 'zhCN'];
	const MODES: Mode[] = $derived(service === 'blizzard' ? ['auto', 'ask', 'never'] : ['auto', 'played', 'ask', 'never']);
	const textOf = (m: Mode) => (m === 'auto' || m === 'played' ? `plat.mode.${m}Text` : `steam.mode.${m}Text`) as Key;
	const lib = $derived(platforms.libraries[service]);

	$effect(() => {
		if (!platforms.settingsOpen) return;
		api<PSettings>(`/api/platforms/${service}/settings`).then((r) => (s = r), ui.fail);
	});

	async function save(next: PSettings) {
		const before = s;
		s = next;
		try {
			await put(`/api/platforms/${service}/settings`, next);
		} catch (e) {
			s = before;
			ui.fail(e);
		}
	}

	function toggleLocale(l: string) {
		if (!s) return;
		const cur = s.choices ?? ['deDE'];
		const next = cur.includes(l) ? cur.filter((x) => x !== l) : [...cur, l];
		if (next.length) save({ ...s, choices: next });
	}

	async function sync() {
		syncing = true;
		try {
			await post(`/api/platforms/${service}/sync`);
			await platforms.load(service);
		} catch (e) {
			ui.fail(e);
		} finally {
			syncing = false;
		}
	}
</script>

<Sheet bind:open={platforms.settingsOpen} label={t('plat.set.title', { platform: serviceName(service) })}>
	{#snippet header()}
		<SheetBar title={t('plat.set.title', { platform: serviceName(service) })} confirm={{ label: t('common.done'), run: () => (platforms.settingsOpen = false) }} />
	{/snippet}
	<div class="body">
		{#if s}
			<div class="section">
				<div class="section-head"><span class="caps">{t('plat.set.updates')}</span></div>
				<ModePicker mode={s.update_mode} days={s.played_days} modes={MODES} {textOf} onchange={(m, n) => s && save({ ...s, update_mode: m, played_days: n })} />
			</div>
			{#if service === 'blizzard'}
				<div class="section">
					<div class="section-head"><span class="caps">{t('plat.set.languages')}</span></div>
					<ul class="group">
						{#each LOCALES as l (l)}
							{@const on = (s.choices ?? ['deDE']).includes(l)}
							<li>
								<button class="cell" role="checkbox" aria-checked={on} onclick={() => toggleLocale(l)}>
									<span class="grow mono">{l}</span>
									{#if on}<span class="tick"><Glyph name="check" size={18} weight={2.6} /></span>{/if}
								</button>
							</li>
						{/each}
					</ul>
					<p class="section-foot">{t('plat.set.languagesFoot')}</p>
				</div>
			{/if}
		{/if}
		<div class="section">
			<div class="group">
				<button class="cell" onclick={sync} disabled={syncing}>
					<span class="grow">
						<span class="b tintc">{t('plat.set.sync')}</span>
						<span class="b t-foot t-2">{lib?.synced_at ? t('plat.set.synced', { ago: ago(lib.synced_at) }) : t('plat.set.never')}</span>
					</span>
					{#if syncing}<Glyph name="refresh" size={18} weight={2.4} />{/if}
				</button>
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
	.tick {
		color: var(--accent-text);
	}
	.mono {
		font-family: var(--mono, ui-monospace, monospace);
	}
</style>
