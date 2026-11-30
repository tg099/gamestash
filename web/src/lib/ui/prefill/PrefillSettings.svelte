<script lang="ts">
	import { cache } from '#lib/cache.svelte.ts';
	import { mbit, speed } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Segmented from '../Segmented.svelte';
	import Switch from '../Switch.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import WeekStrip from './WeekStrip.svelte';
	import WindowSheet from './WindowSheet.svelte';
	import { daysText, hhmm, modeText, prefill, statusText, type Mode, type Settings, type Window } from './prefill.svelte.ts';

	// Settings page, admins: when and how fast Gamestash may load from the internet on its own.
	// Every change is saved at once.
	let { active }: { active: boolean } = $props();

	let s = $state<Settings | null>(null);
	let editing = $state<number | null>(null); // index, -1 = new
	let windowOpen = $state(false);

	$effect(() => {
		if (!active) return;
		prefill.settings().then((v) => (s = v), ui.fail);
		return prefill.use(true);
	});

	const d = $derived(prefill.data);
	const lat = $derived(d?.status.latency);

	let timer = 0;
	function save(now = false) {
		clearTimeout(timer);
		const run = async () => {
			if (!s) return;
			try {
				s = await prefill.saveSettings($state.snapshot(s));
				prefill.load();
			} catch (e) {
				ui.fail(e);
			}
		};
		if (now) run();
		else timer = window.setTimeout(run, 500);
	}

	function editWindow(i: number) {
		editing = i;
		windowOpen = true;
	}
	function putWindow(w: Window) {
		if (!s) return;
		if (editing === null || editing < 0) s.windows = [...s.windows, w];
		else s.windows = s.windows.map((x, i) => (i === editing ? w : x));
		save(true);
	}
	function dropWindow() {
		if (!s || editing === null || editing < 0) return;
		const i = editing;
		const removed = s.windows[i];
		s.windows = s.windows.filter((_, j) => j !== i);
		save(true);
		ui.say(t('prefill.win.deleted'), 'trash', 'good', () => {
			if (!s) return;
			s.windows = [...s.windows.slice(0, i), removed, ...s.windows.slice(i)];
			save(true);
		});
	}

	let outside = $state<Mode>('limited');
	$effect(() => {
		if (s) outside = s.outside;
	});
	$effect(() => {
		if (!s || outside === s.outside) return;
		s.outside = outside;
		if (outside === 'limited' && !s.outside_mbit) s.outside_mbit = 8;
		save(true);
	});

	const phaseKey = $derived(lat ? (d?.status.state === 'running' || lat.phase === 'learning' ? (`prefill.lat.${lat.phase}` as const) : 'prefill.lat.idle') : null);
	const ms = (v: number | null | undefined) => (v == null ? '–' : `${Math.round(v).toLocaleString(i18n.locale)} ms`);
</script>

{#if d}
	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.settings.now')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow">
					<span class="b">{statusText(d, speed)}</span>
					{#if cache.summary?.line_speed}<span class="b t-foot t-2">{t('prefill.settings.line', { speed: mbit(cache.summary.line_speed) })}</span>{/if}
				</span>
				{#if d.status.state === 'running'}<span class="value t-foot">{t('prefill.settings.connections', { n: d.status.connections })}</span>{/if}
			</div>
		</div>
	</section>
{/if}

{#if s}
	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.win.title')}</span></div>
		<div class="group">
			<div class="strip"><WeekStrip settings={s} zone={d?.status.zone} /></div>
			{#each s.windows as w, i}
				<button class="cell" style:--inset="60px" onclick={() => editWindow(i)}>
					<span class="tile-icon" style:background={w.mode === 'off' ? 'var(--tile-grey)' : w.mode === 'limited' ? 'var(--tile-indigo)' : 'var(--accent)'}>
						<Glyph name="clock" size={18} weight={2.2} />
					</span>
					<span class="grow">
						<span class="b">{daysText(w.days)} · {hhmm(w.start)}–{hhmm(w.end)}</span>
						<span class="b t-foot t-2">{modeText(w.mode, w.mbit)}</span>
					</span>
					<span class="chev"><Glyph name="chevronRight" size={18} weight={2.4} /></span>
				</button>
			{/each}
			<button class="cell" style:--inset="60px" onclick={() => editWindow(-1)}>
				<span class="tile-icon plus"><Glyph name="plus" size={18} weight={2.6} /></span>
				<span class="grow tintc">{t('prefill.win.add')}</span>
			</button>
		</div>
		<p class="section-foot">{t('prefill.win.foot', { zone: d?.status.zone ?? '' })}</p>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.outside.title')}</span></div>
		<div class="group pad">
			<Segmented
				bind:value={outside}
				label={t('prefill.outside.title')}
				options={[
					{ value: 'off', label: t('prefill.mode.off') },
					{ value: 'limited', label: t('prefill.mode.limited') },
					{ value: 'full', label: t('prefill.mode.full') }
				]}
			/>
			{#if s.outside === 'limited'}
				<label class="cell cap">
					<span class="grow">{t('prefill.win.atMost')}</span>
					<input class="num" type="number" inputmode="decimal" min="0.5" max="10000" step="0.5" bind:value={s.outside_mbit} oninput={() => save()} />
					<span class="t-2">Mbit/s</span>
				</label>
			{/if}
		</div>
		<p class="section-foot">{t('prefill.outside.foot')}</p>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.lat.title')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow"><span class="b">{t('prefill.live.switch')}</span><span class="b t-foot t-2">{t('prefill.live.foot')}</span></span>
				<Switch bind:checked={s.live_first} label={t('prefill.live.switch')} onchange={() => save(true)} />
			</div>
			<div class="cell">
				<span class="grow"><span class="b">{t('prefill.lat.switch')}</span><span class="b t-foot t-2">{t('prefill.lat.short')}</span></span>
				<Switch bind:checked={s.latency_control} label={t('prefill.lat.switch')} onchange={() => save(true)} />
			</div>
			{#if s.latency_control && lat}
				<div class="cell">
					<span class="grow">
						<span class="b">{t('prefill.lat.rtt', { now: ms(lat.current_ms), base: ms(lat.base_ms) })}</span>
						{#if phaseKey}<span class="b t-foot t-2">{t(phaseKey)}</span>{/if}
					</span>
					{#if lat.current_ms != null && lat.base_ms != null}
						{@const q = Math.max(0, lat.current_ms - lat.base_ms)}
						<span class="tag" class:good={q <= lat.target} class:warn={q > lat.target}>+{ms(q)}</span>
					{/if}
				</div>
			{/if}
		</div>
		<p class="section-foot">{t('prefill.lat.foot')}</p>
	</section>
{/if}

<WindowSheet bind:open={windowOpen} window={editing !== null && editing >= 0 && s ? s.windows[editing] : null} onsave={putWindow} ondelete={editing !== null && editing >= 0 ? dropWindow : undefined} />

<style>
	.strip {
		padding: 16px;
	}
	.pad {
		padding: 10px;
	}
	.cap {
		margin-top: 6px;
		padding: 6px 6px 0;
		min-height: 44px;
	}
	.tile-icon.plus {
		background: var(--fill-3);
		color: var(--label);
		box-shadow: none;
	}
	.num {
		width: 5.5em;
		padding: 6px 10px;
		border: 0;
		border-radius: 10px;
		outline: none;
		background: var(--fill-3);
		color: var(--label);
		font: inherit;
		font-variant-numeric: tabular-nums;
		text-align: right;
	}
	.num:focus-visible {
		box-shadow: 0 0 0 2px var(--accent);
	}
</style>
