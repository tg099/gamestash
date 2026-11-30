<script lang="ts">
	import Glyph from '../Glyph.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, copyText, ui } from '../ui.svelte.ts';
	import { prefill, type ApiKey } from './prefill.svelte.ts';

	// Settings page, admins: keys with which Home Assistant (or a script) switches game mode.
	let { active }: { active: boolean } = $props();

	let keys = $state<ApiKey[]>([]);
	let fresh = $state<{ name: string; key: string } | null>(null);
	let naming = $state(false);
	let keyName = $state('Home Assistant');
	let showExample = $state(false);

	$effect(() => {
		if (!active) return;
		prefill.keys().then((v) => (keys = v), () => {});
	});

	async function createKey() {
		const name = keyName.trim();
		if (!name) return;
		try {
			const k = await prefill.createKey(name);
			fresh = { name: k.name, key: k.key };
			naming = false;
			showExample = true;
			keys = await prefill.keys();
		} catch (e) {
			ui.fail(e);
		}
	}
	function revoke(k: ApiKey) {
		ui.ask = {
			title: t('prefill.keys.revokeQ', { name: k.name }),
			message: t('prefill.keys.revokeMsg'),
			label: t('prefill.keys.revoke'),
			run: async () => {
				try {
					await prefill.revokeKey(k.id);
					keys = await prefill.keys();
					if (fresh?.name === k.name) fresh = null;
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}

	const origin = typeof location !== 'undefined' ? location.origin : 'http://gamestash:8080';
	const example = $derived(
		`rest_command:\n  gamestash_spielmodus:\n    url: "${origin}/api/gamemode"\n    method: post\n    headers:\n      X-Api-Key: "${fresh?.key ?? 'gs_…'}"\n    content_type: "application/json"\n    payload: '{"active": {{ active }}, "reason": "{{ reason }}"}'`
	);
</script>

<section class="section">
	<div class="section-head"><span class="caps">{t('prefill.keys.title')}</span></div>
	<div class="group">
		{#each keys as k (k.id)}
			<div class="cell" style:--inset="60px">
				<span class="tile-icon" style:background="var(--tile-slate)"><Glyph name="key" size={17} weight={2.2} /></span>
				<span class="grow">
					<span class="b clip">{k.name}</span>
					<span class="b t-foot t-2">{k.last_used_at ? t('prefill.keys.used', { ago: ago(k.last_used_at) }) : t('prefill.keys.unused')}</span>
				</span>
				<button class="icon-btn sm" onclick={() => revoke(k)} aria-label={t('prefill.keys.revokeNamed', { name: k.name })} title={t('prefill.keys.revoke')}>
					<Glyph name="trash" size={18} weight={2} />
				</button>
			</div>
		{/each}
		{#if naming}
			<div class="cell" style:--inset="60px">
				<span class="tile-icon plus"><Glyph name="key" size={17} weight={2.2} /></span>
				<!-- svelte-ignore a11y_autofocus (opened by the button just tapped) -->
				<input class="in" bind:value={keyName} maxlength="60" autofocus aria-label={t('prefill.keys.name')} placeholder={t('prefill.keys.name')} onkeydown={(e) => e.key === 'Enter' && createKey()} />
				<button class="cell-pill" onclick={createKey} disabled={!keyName.trim()}>{t('prefill.keys.create')}</button>
			</div>
		{:else}
			<button class="cell" style:--inset="60px" onclick={() => (naming = true)}>
				<span class="tile-icon plus"><Glyph name="plus" size={18} weight={2.6} /></span>
				<span class="grow tintc">{t('prefill.keys.add')}</span>
			</button>
		{/if}
	</div>
	{#if fresh}
		<div class="group new">
			<div class="cell">
				<code class="grow key mono">{fresh.key}</code>
				<button class="gbtn round glass lq" onclick={() => copyText(fresh!.key)} aria-label={t('prefill.keys.copy')} title={t('prefill.keys.copy')}><Glyph name="copy" size={18} weight={2.2} /></button>
			</div>
		</div>
		<p class="section-foot">{t('prefill.keys.once', { name: fresh.name })}</p>
	{:else}
		<p class="section-foot">{t('prefill.keys.foot')}</p>
	{/if}
	{#if showExample}
		<div class="group code">
			<pre class="mono">{example}</pre>
			<button class="gbtn round glass lq copy" onclick={() => copyText(example)} aria-label={t('prefill.keys.copyExample')} title={t('prefill.keys.copyExample')}><Glyph name="copy" size={17} weight={2.2} /></button>
		</div>
		<p class="section-foot">{t('prefill.keys.exampleFoot')}</p>
	{:else}
		<button class="link t-foot" onclick={() => (showExample = true)}>{t('prefill.keys.showExample')}</button>
	{/if}
</section>

<style>
	.tile-icon.plus {
		background: var(--fill-3);
		color: var(--label);
		box-shadow: none;
	}
	.new {
		margin-top: 10px;
	}
	.key {
		font-size: var(--f-foot);
		word-break: break-all;
		user-select: all;
	}
	.code {
		position: relative;
		margin-top: 12px;
	}
	.code pre {
		margin: 0;
		padding: 16px 60px 16px 16px;
		overflow-x: auto;
		font-size: var(--f-cap);
		line-height: 1.5;
		color: var(--label-2);
		white-space: pre;
	}
	.code .copy {
		position: absolute;
		top: 8px;
		right: 8px;
	}
	.link {
		display: block;
		padding: 8px 16px 0;
		color: var(--accent-text);
		text-align: left;
	}
</style>
