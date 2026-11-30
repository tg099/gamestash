<script lang="ts">
	import { api, del, post } from '#lib/api.ts';
	import Field from '../Field.svelte';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t } from '../i18n.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { platforms } from './platforms.svelte.ts';

	// Linking an Epic account: Epic's own sign-in page in a new tab, then the line it shows pasted here.
	// Below, the accounts already linked (own ones; an admin sees everyone's).
	let code = $state('');
	let busy = $state(false);
	let error = $state('');
	let url = $state<string | null>(null);

	$effect(() => {
		if (!platforms.linkOpen) return;
		code = '';
		error = '';
		platforms.loadEpicAccounts();
		api<{ url: string }>('/api/epic/login').then((r) => (url = r.url), ui.fail);
	});

	async function link() {
		busy = true;
		error = '';
		try {
			const r = await post<{ id: number; display_name: string }>('/api/epic/accounts', { code });
			ui.say(t('plat.epic.linked', { name: r.display_name }));
			code = '';
			platforms.loadEpicAccounts();
			platforms.load('epicgames');
		} catch (e) {
			error = (e as Error).message;
		} finally {
			busy = false;
		}
	}

	function unlink(id: number, name: string) {
		ui.ask = {
			title: t('plat.epic.unlinkQ', { name }),
			message: t('plat.epic.unlinkMsg'),
			label: t('plat.epic.unlink'),
			run: async () => {
				try {
					await del(`/api/epic/accounts/${id}`);
					platforms.loadEpicAccounts();
					platforms.load('epicgames');
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}
</script>

<Sheet bind:open={platforms.linkOpen} label={t('plat.epic.linkTitle')}>
	{#snippet header()}
		<SheetBar title={t('plat.epic.linkTitle')} confirm={{ label: t('common.done'), run: () => (platforms.linkOpen = false) }} />
	{/snippet}
	<div class="body">
		<div class="section">
			<ol class="steps">
				<li>
					<p class="t-sub">{t('plat.epic.step1')}</p>
					<a class="pb pb-gray pb-small open" href={url ?? '#'} target="_blank" rel="noopener noreferrer" aria-disabled={!url}>
						<Glyph name="external" size={16} weight={2.4} />{t('plat.epic.open')}
					</a>
				</li>
				<li>
					<p class="t-sub">{t('plat.epic.step2')}</p>
					<Field label={t('plat.epic.code')} bind:value={code} mono {error} />
					<button class="pb pb-fill go" onclick={link} disabled={busy || code.trim().length < 32}>{t('plat.epic.go')}</button>
				</li>
			</ol>
			<p class="section-foot">{t('plat.epic.note')}</p>
		</div>

		{#if platforms.epicAccounts?.length}
			<div class="section">
				<div class="section-head"><span class="caps">{t('plat.epic.accounts')}</span></div>
				<ul class="group">
					{#each platforms.epicAccounts as a (a.id)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip">{a.display_name}</span>
									<span class="b t-foot t-2 clip" class:warn-text={a.state === 'signin'}>
										{a.state === 'signin' ? t('plat.epic.signin') : t('plat.epic.games', { n: a.games })}{!a.mine && a.user_name ? ` · ${t('plat.epic.of', { name: a.user_name })}` : ''}{a.synced_at ? ` · ${ago(a.synced_at)}` : ''}
									</span>
								</span>
								<button class="cell-pill" onclick={() => unlink(a.id, a.display_name)}>{t('plat.epic.unlink')}</button>
							</div>
						</li>
					{/each}
				</ul>
			</div>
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
	.steps {
		display: grid;
		gap: 20px;
		margin: 0 16px;
		padding-left: 20px;
	}
	.steps li {
		display: grid;
		gap: 10px;
	}
	.open {
		justify-self: start;
		gap: 6px;
	}
	.open[aria-disabled='true'] {
		pointer-events: none;
		opacity: 0.5;
	}
	.go {
		justify-self: stretch;
	}
</style>
