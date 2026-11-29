<script lang="ts">
	import { about, loadAbout } from '#lib/about.svelte.ts';
	import { app } from '#lib/state.svelte.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import EmptyState from '../EmptyState.svelte';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import Page from '../Page.svelte';
	import { t, type Key } from '../i18n.svelte.ts';

	// Home. Until the cache is running, admins see what is still to set up; everyone else a short note.
	loadAbout();

	type Step = { icon: GlyphName; title: Key; text: Key; done: boolean };
	const steps: Step[] = [
		{ icon: 'user', title: 'setup.account', text: 'setup.accountText', done: true },
		{ icon: 'disk', title: 'setup.storage', text: 'setup.storageText', done: false },
		{ icon: 'globe', title: 'setup.dns', text: 'setup.dnsText', done: false },
		{ icon: 'stash', title: 'setup.import', text: 'setup.importText', done: false }
	];
	const hello = $derived(t('home.hello', { name: app.user?.display_name.split(' ')[0] ?? '' }));
</script>

<Page title={t('tab.home')} avatar>
	{#if app.user?.is_admin && updates.fresh && updates.state}
		<div class="section">
			<button class="update glass lq" onclick={() => updates.open(about.source)}>
				<span class="tile-icon" style:background="var(--accent)"><Glyph name="sparkle" size={19} weight={2.1} /></span>
				<span class="grow">
					<span class="b strong">{t('update.available', { version: (updates.state.latest ?? '').toUpperCase() })}</span>
					<span class="b t-foot t-2">{t('update.current', { version: updates.state.current.toUpperCase() })} · {t('update.whatsNew')}</span>
				</span>
				<Glyph name="external" size={17} weight={2.2} />
			</button>
		</div>
	{/if}

	{#if app.user?.is_admin}
		<div class="section">
			<div class="section-head"><h2>{t('setup.title')}</h2></div>
			<ol class="group">
				{#each steps as s, i (s.title)}
					<li>
						<div class="cell step" style:--inset="66px">
							<span class="num" class:done={s.done} aria-hidden="true">
								{#if s.done}<Glyph name="check" size={16} weight={3} />{:else}{i + 1}{/if}
							</span>
							<span class="grow">
								<span class="b strong">{t(s.title)}</span>
								<span class="b t-foot t-2">{t(s.text)}</span>
							</span>
							<span class="tag" class:good={s.done}>{s.done ? t('setup.done') : t('setup.soon')}</span>
						</div>
					</li>
				{/each}
			</ol>
			<p class="section-foot">{t('setup.foot')}</p>
		</div>
	{:else}
		<EmptyState icon="stash" title={hello} text={t('home.userText')} />
	{/if}
</Page>

<style>
	.update {
		display: flex;
		align-items: center;
		gap: 14px;
		width: 100%;
		max-width: 620px;
		padding: 14px 18px;
		border-radius: var(--r-group);
		text-align: left;
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	.strong {
		font-weight: 600;
	}
	.step {
		align-items: flex-start;
		padding-top: 14px;
		padding-bottom: 14px;
	}
	.num {
		display: grid;
		place-items: center;
		flex: none;
		width: 32px;
		height: 32px;
		border-radius: 50%;
		background: var(--fill-3);
		color: var(--label-2);
		font-size: var(--f-sub);
		font-weight: 600;
		font-variant-numeric: tabular-nums;
	}
	.num.done {
		background: var(--accent);
		color: #fff;
	}
	.step .tag {
		flex: none;
		margin-top: 2px;
	}
	ol.group {
		max-width: 760px;
	}
</style>
