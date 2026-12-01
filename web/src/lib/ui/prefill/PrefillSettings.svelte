<script lang="ts">
	import { cache } from '#lib/cache.svelte.ts';
	import { mbit, parseDecimal, speed } from '#lib/format.ts';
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

	// the stored settings, once each time the page opens; the engine's state follows along every 2 s
	$effect(() => {
		if (!active) return;
		prefill.settings().then(fill, ui.fail);
	});
	$effect(() => {
		if (active) return prefill.use(true);
	});

	const d = $derived(prefill.data);
	const lat = $derived(d?.status.latency);

	// the cap outside the windows as typed: kept as text while someone types, saved when they leave the field
	let mbitText = $state('');
	let mbitError = $state(false);
	const mbitShown = (v: number | null) => (v == null ? '' : v.toLocaleString(i18n.locale, { maximumFractionDigits: 1, useGrouping: false }));

	/** the stored settings on screen; `typed` keeps what is being typed into the speed field */
	function fill(v: Settings, typed = false) {
		const typing = typed && !!s && mbitText !== mbitShown(s.outside_mbit);
		s = v;
		if (typing) return;
		mbitText = mbitShown(v.outside_mbit);
		mbitError = false;
	}

	let busy = Promise.resolve();
	/** saves the whole settings; one save after the other, so an older answer never overwrites a newer choice */
	function save() {
		if (!s) return;
		const body = $state.snapshot(s);
		busy = busy.then(async () => {
			try {
				const saved = await prefill.saveSettings(body);
				// only take the answer if nothing was changed meanwhile
				if (s && JSON.stringify($state.snapshot(s)) === JSON.stringify(body)) fill(saved, true);
				prefill.load();
			} catch (e) {
				ui.fail(e);
				// back to what is stored
				await prefill.settings().then((v) => fill(v, true), () => {});
			}
		});
	}

	function commitMbit() {
		if (!s) return;
		const v = parseDecimal(mbitText);
		if (!Number.isFinite(v) || v < 0.5 || v > 10000) {
			mbitError = true;
			return;
		}
		mbitError = false;
		const rounded = Math.round(v * 10) / 10;
		mbitText = mbitShown(rounded);
		if (rounded === s.outside_mbit) return;
		s.outside_mbit = rounded;
		save();
	}

	function setOutside(m: Mode) {
		if (!s || m === s.outside) return;
		s.outside = m;
		if (m === 'limited' && !s.outside_mbit) {
			s.outside_mbit = 8;
			mbitText = mbitShown(8);
		}
		save();
	}

	function editWindow(i: number) {
		editing = i;
		windowOpen = true;
	}
	function putWindow(w: Window) {
		if (!s) return;
		if (editing === null || editing < 0) s.windows = [...s.windows, w];
		else s.windows = s.windows.map((x, i) => (i === editing ? w : x));
		save();
	}
	function dropWindow() {
		if (!s || editing === null || editing < 0) return;
		const i = editing;
		const removed = s.windows[i];
		s.windows = s.windows.filter((_, j) => j !== i);
		save();
		ui.say(t('prefill.win.deleted'), 'trash', 'good', () => {
			if (!s) return;
			s.windows = [...s.windows.slice(0, i), removed, ...s.windows.slice(i)];
			save();
		});
	}

	const phaseKey = $derived(lat ? (d?.status.state === 'running' || lat.phase === 'learning' ? (`prefill.lat.${lat.phase}` as const) : 'prefill.lat.idle') : null);
	const ms = (v: number | null | undefined) => (v == null ? '–' : `${Math.round(v).toLocaleString(i18n.locale)} ms`);
</script>

<!-- only while there is something to say: "nothing to preload" is no news -->
{#if d && d.status.state !== 'idle'}
	<section class="section">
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
				<button class="cell" style:--inset="56px" onclick={() => editWindow(i)}>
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
			<button class="cell" style:--inset="56px" onclick={() => editWindow(-1)}>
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
				bind:value={() => s!.outside, setOutside}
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
					<input
						class="num"
						class:bad={mbitError}
						type="text"
						inputmode="decimal"
						autocomplete="off"
						bind:value={mbitText}
						oninput={() => (mbitError = false)}
						onchange={commitMbit}
						onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()}
						aria-invalid={mbitError}
					/>
					<span class="t-2">Mbit/s</span>
				</label>
				{#if mbitError}<p class="t-foot warn-text err">{t('err.prefill_mbit_invalid')}</p>{/if}
			{/if}
		</div>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.lat.title')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow"><span class="b">{t('prefill.live.switch')}</span><span class="b t-foot t-2">{t('prefill.live.foot')}</span></span>
				<Switch bind:checked={s.live_first} label={t('prefill.live.switch')} onchange={() => save()} />
			</div>
			<div class="cell">
				<span class="grow"><span class="b">{t('prefill.lat.switch')}</span><span class="b t-foot t-2">{t('prefill.lat.short')}</span></span>
				<Switch bind:checked={s.latency_control} label={t('prefill.lat.switch')} onchange={() => save()} />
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
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.order.title')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow"><span class="b">{t('prefill.order.switch')}</span></span>
				<Switch bind:checked={s.smart_order} label={t('prefill.order.switch')} onchange={() => save()} />
			</div>
		</div>
		<p class="section-foot">{t('prefill.order.foot')}</p>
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
	.num.bad {
		box-shadow: 0 0 0 1.5px var(--red);
	}
	.err {
		padding: 4px 6px 0;
	}
</style>
