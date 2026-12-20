<script lang="ts">
	import { steady } from '../steady.ts';
	import { about, loadAbout } from '#lib/about.svelte.ts';
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, mbit, percent, speed, waited } from '#lib/format.ts';
	import { app } from '#lib/state.svelte.ts';
	import { updates } from '#lib/updates.svelte.ts';
	import ReviewCard from '../extras/ReviewCard.svelte';
	import { extras } from '../extras/extras.svelte.ts';
	import Glyph, { type GlyphName } from '../Glyph.svelte';
	import StorageNotice from '../StorageNotice.svelte';
	import Page from '../Page.svelte';
	import PlatformBars from '../PlatformBars.svelte';
	import Switch from '../Switch.svelte';
	import GameModeCard from '../prefill/GameModeCard.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { importer } from '../import/importer.svelte.ts';
	import { setupHints } from '../import/setup.svelte.ts';
	import { ago, nav, ui } from '../ui.svelte.ts';
	import { ManageHome, ManageLink } from '../manage/index.ts';

	// Home: how full the cache is, what it saved, what's on it. Admins also see what is left to set up
	// and downloads Gamestash can't assign to a platform.
	loadAbout();
	$effect(() => {
		if (!app.user?.is_admin) return;
		importer.load().catch(() => {});
		setupHints.load().catch(() => {});
	});
	const s = $derived(cache.summary);
	const live = $derived(cache.live);
	const fill = $derived(s && s.limit_bytes > 0 ? s.used_bytes / s.limit_bytes : 0);
	const todayAll = $derived(s ? s.today.hit + s.today.miss : 0);
	// a download counts as running until it has been quiet for a while (the server moves it to
	// "recent" then), not only while a request is open: that flips between Steam's chunks every
	// moment, and the card came and went with it, moving everything below
	const busy = $derived(!!live && live.sessions.length > 0);

	type Step = { icon: GlyphName; title: Key; text: Key; done: boolean };
	const steps = $derived<Step[]>([
		{ icon: 'user', title: 'setup.account', text: 'setup.accountText', done: true },
		{ icon: 'disk', title: 'setup.storage', text: 'setup.storageText', done: !!s },
		{ icon: 'globe', title: 'setup.dns', text: 'setup.dnsText', done: !!s?.traffic_seen }
	]);
	const setupLeft = $derived(steps.filter((x) => !x.done).length);
	const nextStep = $derived(steps.findIndex((x) => !x.done));
	// taking over an old LanCache is optional: offered while setting up, afterwards only while an old
	// cache folder is mounted, and never again once an admin said there is none
	const imp = $derived(importer.status);
	const offerImport = $derived(
		!!imp && !imp.completed_at && !!setupHints.hidden && !setupHints.hidden.includes('import') && (setupLeft > 0 || imp.dir_exists || imp.running)
	);
	const showSetup = $derived(!!s && !cache.summaryError && !!app.user?.is_admin && (setupLeft > 0 || offerImport));

	async function hideImport() {
		try {
			await setupHints.set('import', true);
			ui.say(t('setup.importHidden'), 'check', 'good', () => setupHints.set('import', false).catch(ui.fail));
		} catch (e) {
			ui.fail(e);
		}
	}
	const unknownOpen = $derived(cache.unknown.filter((u) => !u.cache || u.bytes > 0));

	async function toggleUnknown(host: string, on: boolean) {
		try {
			await cache.setUnknown(host, on);
			ui.say(on ? t('unknown.on', { host }) : t('unknown.off', { host }));
		} catch (e) {
			ui.fail(e);
		}
	}
</script>

<Page title={t('tab.home')} avatar>
	{#if cache.summaryError}
		<StorageNotice corrupt={cache.summaryError === 'corrupt'} retry={() => cache.load()} />
	{/if}
	{#if app.user?.is_admin && updates.fresh && updates.state}
		<div class="section">
			<button class="update glass press" onclick={() => updates.open(about.source)}>
				<span class="tile-icon" style:background="var(--accent)"><Glyph name="sparkle" size={19} weight={2.1} /></span>
				<span class="grow">
					<span class="b strong">{t('update.available', { version: (updates.state.latest ?? '').toUpperCase() })}</span>
					<span class="b t-foot t-2">{t('update.current', { version: updates.state.current.toUpperCase() })} · {t('update.whatsNew')}</span>
				</span>
				<Glyph name="external" size={17} weight={2.2} />
			</button>
		</div>
	{/if}

	{#if s}
		<div class="section kpi-wrap">
			<div class="kpis">
				<div class="kpi group">
					<p class="label">{t('home.stored')}</p>
					<p class="value">{bytes(s.used_bytes)}</p>
					<div
						class="meter"
						class:warn={fill > 0.9}
						role="meter"
						aria-valuemin="0"
						aria-valuemax={s.limit_bytes}
						aria-valuenow={s.used_bytes}
						aria-label={t('home.storedOf', { limit: bytes(s.limit_bytes) })}
						title={percent(s.used_bytes, s.limit_bytes)}
					>
						<span style:width={fill > 0 ? `max(4px, ${Math.min(100, fill * 100)}%)` : '0'}></span>
					</div>
					<p class="sub">{t('home.storedOf', { limit: bytes(s.limit_bytes) })}</p>
				</div>
				<div class="kpi group">
					<p class="label">{t('home.today')}</p>
					<p class="value">{bytes(s.today.hit)}</p>
					<p class="sub">
						{#if todayAll > 0}{t('home.todayShare', { share: percent(s.today.hit, todayAll), miss: bytes(s.today.miss) })}{:else}{t('home.todayNone')}{/if}
					</p>
				</div>
				<div class="kpi group">
					<p class="label">{t('home.saved')}</p>
					<p class="value">{s.saved_seconds ? waited(s.saved_seconds.all) : '–'}</p>
					<p class="sub">
						{#if s.saved_seconds}{t('home.savedAt', { line: mbit(s.line_speed), week: waited(s.saved_seconds.week) })}{:else}{t('home.savedLater')}{/if}
					</p>
				</div>
			</div>
		</div>

		<GameModeCard />

		{#if live && busy}
			<div class="section">
				<button class="now glass press" onclick={() => nav.select('downloads')}>
					<span class="pulse" aria-hidden="true"></span>
					<span class="grow" use:steady>{t('home.now', { hit: speed(live.sessions.reduce((a, x) => a + x.hit_speed, 0)), miss: speed(live.internet_speed) })}</span>
					<Glyph name="chevronRight" size={18} weight={2.4} />
				</button>
			</div>
		{/if}
	{/if}

	<!-- the rest side by side as the window allows; every block opens with a heading, so boxes in
	     neighbouring columns start on one line -->
	<div class="flow">
		{#if showSetup}
			<div class="section">
				<div class="section-head"><h2>{t('setup.title')}</h2></div>
				{#if setupLeft > 0}
					<ol class="group">
						{#each steps as st, i (st.title)}
							<li>
								<div class="cell step" class:done={st.done} style:--inset="60px">
									<span class="num" class:next={i === nextStep} aria-hidden="true">
										{#if st.done}<Glyph name="check" size={14} weight={2.6} />{:else}{i + 1}{/if}
									</span>
									<span class="grow">
										<span class="b strong">{t(st.title)}</span>
										<span class="b t-foot t-2">{t(st.text)}</span>
										{#if st.title === 'setup.dns' && !st.done}
											<span class="acts"><button class="pb pb-gray pb-small" onclick={() => (extras.dnsSetupOpen = true)}>{t('setup.dnsGo')}</button></span>
										{/if}
									</span>
									<span class="sr">{st.done ? t('setup.done') : t('setup.open')}</span>
								</div>
							</li>
						{/each}
					</ol>
					{#if s && !s.traffic_seen}<p class="section-foot">{t('setup.dnsFoot', { port: s.cache_port })}</p>{/if}
				{/if}
				<!-- apart from the numbered steps: nothing waits for it -->
				{#if offerImport && imp}
					<div class="group" class:apart={setupLeft > 0}>
						<div class="cell step">
							<span class="num opt" aria-hidden="true"><Glyph name="stash" size={15} weight={2.2} /></span>
							<span class="grow">
								<span class="b strong">{t('setup.import')} <span class="tag">{t('setup.optional')}</span></span>
								<span class="b t-foot t-2">{t('setup.importText')}</span>
								<span class="acts">
									<button class="pb pb-gray pb-small" onclick={() => nav.openSettings('import')}>
										{imp.running ? t('import.cellRunning') : t('setup.importGo')}
									</button>
									{#if !imp.running}<button class="text-btn quiet" onclick={hideImport}>{t('setup.noLancache')}</button>{/if}
								</span>
							</span>
						</div>
					</div>
				{/if}
			</div>
		{/if}

		<ManageHome />

		<ReviewCard />

		{#if s && (!s.database_corrupt || s.services.length)}
			<div class="section">
				<div class="section-head"><h2>{t('home.platforms')}</h2>{#if s.services.length}<ManageLink />{/if}</div>
				{#if s.services.length}
					<PlatformBars services={s.services} total={s.used_bytes} />
				{:else}
					<div class="group">
						<div class="cell empty" style:--inset="60px">
							<span class="tile-icon" style:background="var(--tile-grey)"><Glyph name="disk" size={18} weight={2.2} /></span>
							<span class="grow">
								<span class="b strong">{t('home.platformsEmpty')}</span>
								<span class="b t-foot t-2">{t('home.platformsEmptyText')}</span>
							</span>
						</div>
					</div>
				{/if}
			</div>
		{/if}

		{#if app.user?.is_admin && unknownOpen.length}
			<div class="section">
				<div class="section-head"><h2>{t('unknown.title')}</h2></div>
				<ul class="group">
					{#each unknownOpen as u (u.host)}
						<li>
							<div class="cell">
								<span class="grow">
									<span class="b clip mono host">{u.host}</span>
									<span class="b t-foot t-2">{t('unknown.meta', { size: bytes(u.bytes), ago: ago(u.last_seen) })}</span>
								</span>
								<Switch bind:checked={() => u.cache, (v) => toggleUnknown(u.host, v)} label={t('unknown.cache', { host: u.host })} />
							</div>
						</li>
					{/each}
				</ul>
				<p class="section-foot">{t('unknown.foot')}</p>
			</div>
		{/if}
	</div>
</Page>

<style>
	.update,
	.now {
		display: flex;
		align-items: center;
		gap: 12px;
		width: 100%;
		padding: 16px;
		border-radius: var(--r-group);
		text-align: left;
	}
	.grow {
		flex: 1;
		min-width: 0;
	}
	/* the speeds change every second: digits of one width, so the line doesn't wrap back and forth */
	.now .grow {
		font-variant-numeric: tabular-nums;
	}
	.strong {
		font-weight: 500;
	}
	.kpis {
		display: grid;
		grid-template-columns: 1.5fr 1fr 1fr;
		gap: 12px;
	}
	/* sized by the room the column has, not the window (the sidebar takes its share) */
	.kpi-wrap {
		container-type: inline-size;
	}
	@container (max-width: 680px) {
		.kpis {
			grid-template-columns: 1fr 1fr;
		}
		.kpis > :first-child {
			grid-column: 1 / -1;
		}
	}
	@container (max-width: 300px) {
		.kpis {
			grid-template-columns: 1fr;
		}
	}
	.kpi {
		display: grid;
		align-content: start;
		gap: 4px;
		padding: 16px 20px 20px;
	}
	@container (max-width: 400px) {
		.kpi {
			padding: 16px;
		}
		.kpi .value {
			font-size: var(--f-t2);
		}
	}
	.label {
		font-size: var(--f-sub);
		color: var(--label-2);
	}
	.value {
		margin-bottom: 4px;
		font-size: var(--f-t1);
		font-weight: 600;
		letter-spacing: var(--tr-t1);
		font-variant-numeric: tabular-nums;
	}
	.sub {
		font-size: var(--f-foot);
		color: var(--label-2);
		line-height: 1.35;
	}
	.meter {
		height: 8px;
		margin: 4px 0;
		border-radius: 999px;
		background: color-mix(in srgb, var(--accent) 16%, transparent);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
	}
	.meter.warn {
		background: color-mix(in srgb, var(--orange) 18%, transparent);
	}
	.meter.warn span {
		background: var(--orange);
	}
	.pulse {
		flex: none;
		width: 10px;
		height: 10px;
		border-radius: 50%;
		background: var(--accent);
		animation: pulse 1.2s ease-in-out infinite alternate;
	}
	@keyframes pulse {
		to {
			opacity: 0.35;
		}
	}
	@media (prefers-reduced-motion: reduce) {
		.pulse {
			animation: none;
		}
	}
	.step {
		align-items: flex-start;
		padding-top: 16px;
		padding-bottom: 16px;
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
	/* done: a quiet tick, the row steps back; the next open step is the one that asks for attention */
	.done .num {
		background: color-mix(in srgb, var(--green) 14%, transparent);
		color: var(--green-text);
	}
	.done .strong {
		font-weight: 400;
		color: var(--label-2);
	}
	.num.next {
		background: transparent;
		box-shadow: inset 0 0 0 1.5px var(--accent);
		color: var(--accent-text);
	}
	/* optional: a dashed ring, never "next", never counted */
	.num.opt {
		background: transparent;
		box-shadow: none;
		border: 1.5px dashed var(--label-3);
	}
	.strong .tag {
		margin-left: 6px;
		vertical-align: 2px;
	}
	.acts {
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 4px 16px;
		margin-top: 12px;
	}
	.apart {
		margin-top: 16px;
	}
	.text-btn.quiet {
		min-height: 36px;
		font-size: var(--f-sub);
	}
	.empty {
		padding-top: 14px;
		padding-bottom: 14px;
	}
	/* headings with and without a button ("Manage") take the same height: the boxes under them line up
	   across the columns */
	.flow :global(.section-head) {
		min-height: 48px;
	}
	.host {
		font-size: var(--f-sub);
	}
</style>
