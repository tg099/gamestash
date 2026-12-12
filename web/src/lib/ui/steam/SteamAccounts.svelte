<script lang="ts">
	import { del, post } from '#lib/api.ts';
	import { num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Switch from '../Switch.svelte';
	import { t } from '../i18n.svelte.ts';
	import { prefill } from '../prefill/prefill.svelte.ts';
	import { ago, ui } from '../ui.svelte.ts';
	import { steam, type Account } from './steam.svelte.ts';

	// Settings page: the Steam accounts linked to this Gamestash user (admins also see the others'),
	// how they are connected, linking another one and unlinking.
	let { active }: { active: boolean } = $props();
	$effect(() => {
		if (active) steam.loadAccounts();
	});
	const list = $derived(steam.accounts ?? []);
	const mine = $derived(list.filter((a) => a.mine));
	const others = $derived(list.filter((a) => !a.mine));

	function stateText(a: Account): string {
		if (a.playing) {
			const game = a.playing.name ?? t('steam.gm.appFallback', { id: a.playing.app_id });
			return a.playing.ignored ? t('steam.acc.playingIgnored', { game }) : t('steam.acc.playing', { game });
		}
		switch (a.state) {
			case 'connected':
				return t('steam.acc.connected', { n: num(a.games) });
			case 'connecting':
				return t('steam.acc.connecting');
			case 'offline':
				if (a.error === 'replaced') return t('steam.acc.replaced');
				return a.retry_at ? t('steam.acc.retry', { s: Math.max(1, Math.round(a.retry_at - Date.now() / 1000)) }) : t('steam.acc.offline');
			default:
				return t('steam.acc.signin');
		}
	}

	function unlink(a: Account) {
		ui.ask = {
			title: t('steam.acc.unlinkQ', { name: a.persona_name ?? a.account_name }),
			message: t('steam.acc.unlinkText'),
			label: t('steam.acc.unlink'),
			run: async () => {
				try {
					await del(`/api/steam/accounts/${a.id}`);
					ui.say(t('steam.acc.unlinked'));
					await steam.loadAccounts();
					steam.load();
				} catch (e) {
					ui.fail(e);
				}
			}
		};
	}

	async function reconnect(a: Account) {
		if (a.state === 'signin') return (steam.linkOpen = true);
		try {
			await post(`/api/steam/accounts/${a.id}/reconnect`);
			setTimeout(() => steam.loadAccounts(), 1500);
		} catch (e) {
			ui.fail(e);
		}
	}
	async function setGameMode(a: Account, on: boolean) {
		try {
			await steam.setAccountGameMode(a.id, !on);
			await Promise.all([steam.loadAccounts(), steam.load(), prefill.load()]);
		} catch (e) {
			ui.fail(e);
			await steam.loadAccounts();
		}
	}
</script>

{#snippet accountCard(a: Account)}
	<ul class="group acc-group">
		<li>
			<div class="cell" style:--inset="56px">
				<span class="tile-icon" style:background={a.state === 'connected' ? 'var(--tile-blue)' : a.state === 'signin' ? 'var(--tile-orange)' : 'var(--tile-grey)'}>
					<Glyph name="games" size={19} weight={2.1} />
				</span>
				<span class="grow">
					<span class="b clip">{a.persona_name ?? a.account_name}{#if !a.mine && a.user_name}<span class="t-2"> · {a.user_name}</span>{/if}</span>
					<span class="b t-foot t-2" class:warn-text={a.state === 'signin'}>
						<span class="dot" class:on={a.state === 'connected'} class:warn={a.state === 'signin'} aria-hidden="true"></span>{stateText(a)}{#if a.state === 'connected' && a.synced_at} · {t('steam.acc.synced', { ago: ago(a.synced_at) })}{/if}
					</span>
				</span>
				{#if a.state === 'signin' || a.state === 'offline'}
					<button class="cell-pill" onclick={() => reconnect(a)}>{a.state === 'signin' ? t('steam.acc.signinAgain') : t('steam.acc.reconnect')}</button>
				{/if}
				<button class="icon-btn sm" onclick={() => unlink(a)} aria-label={t('steam.acc.unlinkQ', { name: a.persona_name ?? a.account_name })} title={t('steam.acc.unlink')}>
					<Glyph name="trash" size={18} weight={2} />
				</button>
			</div>
		</li>
		<li>
			<div class="cell" style:--inset="16px">
				<span class="grow">
					<span class="b">{t('steam.acc.gameMode')}</span>
					<span class="b t-foot t-2">{t('steam.acc.gameModeText')}</span>
				</span>
				<Switch bind:checked={() => !a.ignore_game_mode, (v) => setGameMode(a, v)} label={t('steam.acc.gameMode')} />
			</div>
		</li>
	</ul>
{/snippet}

<section class="section">
	<!-- a heading only when it has to tell mine from the others -->
	{#if others.length}<div class="section-head"><span class="caps">{t('steam.acc.mine')}</span></div>{/if}
	{#each mine as a (a.id)}{@render accountCard(a)}{/each}
	<ul class="group link-group">
		<li>
			<button class="cell" style:--inset="56px" onclick={() => (steam.linkOpen = true)}>
				<span class="tile-icon" style:background="var(--accent)"><Glyph name="plus" size={18} weight={2.4} /></span>
				<span class="grow tintc">{mine.length ? t('steam.acc.linkAnother') : t('steam.acc.link')}</span>
			</button>
		</li>
	</ul>
	<p class="section-foot">{t('steam.acc.foot')}</p>
</section>

{#if others.length}
	<section class="section">
		<div class="section-head"><span class="caps">{t('steam.acc.others')}</span></div>
		{#each others as a (a.id)}{@render accountCard(a)}{/each}
	</section>
{/if}


<style>
	.acc-group + .acc-group,
	.acc-group + .link-group {
		margin-top: 12px;
	}
	.dot {
		display: inline-block;
		width: 7px;
		height: 7px;
		margin-right: 6px;
		border-radius: 50%;
		background: var(--label-3);
		vertical-align: 1px;
	}
	.dot.on {
		background: var(--green);
	}
	.dot.warn {
		background: var(--orange);
	}
</style>
