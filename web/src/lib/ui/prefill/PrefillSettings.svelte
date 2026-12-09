<script lang="ts">
	import { cache } from '#lib/cache.svelte.ts';
	import { bytes, mbit, parseDecimal, serviceName, speed } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Segmented from '../Segmented.svelte';
	import Switch from '../Switch.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';
	import WeekStrip from './WeekStrip.svelte';
	import WindowSheet from './WindowSheet.svelte';
	import { daysText, hhmm, modeText, prefill, statusText, type Mode, type Priority, type Settings, type Window } from './prefill.svelte.ts';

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

	// the daily limit as typed: kept as text while someone types, saved when they leave the field
	let gbText = $state('');
	let gbError = $state(false);
	$effect(() => {
		if (s && !gbError && document.activeElement?.id !== 'daily-gb') gbText = s.daily_gb == null ? '' : s.daily_gb.toLocaleString(i18n.locale, { maximumFractionDigits: 1, useGrouping: false });
	});
	function setDaily(on: boolean) {
		if (!s) return;
		s.daily_gb = on ? (s.daily_gb ?? 50) : null;
		gbError = false;
		save();
	}
	function commitGb() {
		if (!s) return;
		const v = parseDecimal(gbText);
		if (!Number.isFinite(v) || v < 1 || v > 100000) {
			gbError = true;
			return;
		}
		gbError = false;
		const rounded = Math.round(v * 10) / 10;
		if (rounded === s.daily_gb) return;
		s.daily_gb = rounded;
		save();
	}

	// priority: which downloads skip the plan (the server's defaults until something is saved)
	const prio = $derived<Priority>(s?.priority ?? { purchase: true, request: false, manual: false, preload: false, played: false, played_days: 3 });
	function setPrio(p: Partial<Priority>) {
		if (!s) return;
		s.priority = { ...prio, ...p };
		save();
	}
	const PRIO: { key: 'purchase' | 'request' | 'manual' | 'preload' | 'played'; label: Parameters<typeof t>[0]; foot: Parameters<typeof t>[0] }[] = [
		{ key: 'purchase', label: 'prefill.prio.purchase', foot: 'prefill.prio.purchaseFoot' },
		{ key: 'request', label: 'prefill.prio.request', foot: 'prefill.prio.requestFoot' },
		{ key: 'manual', label: 'prefill.prio.manual', foot: 'prefill.prio.manualFoot' },
		{ key: 'preload', label: 'prefill.prio.preload', foot: 'prefill.prio.preloadFoot' },
		{ key: 'played', label: 'prefill.prio.played', foot: 'prefill.prio.playedFoot' }
	];

	/** "nur Updates · Steam, Epic" for a window limited to some downloads */
	function forText(w: Window): string {
		const parts: string[] = [];
		if (w.kinds?.length === 1) parts.push(t(w.kinds[0] === 'update' ? 'prefill.win.onlyUpdates' : 'prefill.win.onlyNew'));
		if (w.services?.length) parts.push(w.services.map(serviceName).join(', '));
		return parts.join(' · ');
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
						<span class="b t-foot t-2">{modeText(w.mode, w.mbit)}{#if forText(w)}{` · ${forText(w)}`}{/if}</span>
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
		<div class="section-head"><span class="caps">{t('prefill.daily.title')}</span></div>
		<div class="group">
			<div class="cell">
				<span class="grow">
					<span class="b">{t('prefill.daily.switch')}</span>
					{#if d}<span class="b t-foot t-2">{t('prefill.daily.today', { amount: bytes(d.status.today ?? 0) })}</span>{/if}
				</span>
				<Switch bind:checked={() => s?.daily_gb != null, setDaily} label={t('prefill.daily.switch')} />
			</div>
			{#if s.daily_gb != null}
				<label class="cell">
					<span class="grow">{t('prefill.daily.atMost')}</span>
					<input
						id="daily-gb"
						class="num"
						class:bad={gbError}
						type="text"
						inputmode="decimal"
						autocomplete="off"
						bind:value={gbText}
						oninput={() => (gbError = false)}
						onchange={commitGb}
						onkeydown={(e) => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()}
						aria-invalid={gbError}
					/>
					<span class="t-2">GB</span>
				</label>
			{/if}
		</div>
		<p class="section-foot" class:warn={gbError}>{gbError ? t('err.prefill_daily_invalid') : t('prefill.daily.foot')}</p>
	</section>

	<section class="section">
		<div class="section-head"><span class="caps">{t('prefill.prio.title')}</span></div>
		<div class="group">
			{#each PRIO as p (p.key)}
				<div class="cell">
					<span class="grow"><span class="b">{t(p.label)}</span><span class="b t-foot t-2">{p.key === 'played' ? t('prefill.prio.playedFoot', { n: prio.played_days }) : t(p.foot)}</span></span>
					<Switch bind:checked={() => prio[p.key], (v) => setPrio({ [p.key]: v })} label={t(p.label)} />
				</div>
			{/each}
			{#if prio.played}
				<div class="cell">
					<span class="grow">{t('prefill.prio.days')}</span>
					<span class="stepper">
						<button class="icon-btn sm" onclick={() => setPrio({ played_days: Math.max(1, prio.played_days - 1) })} disabled={prio.played_days <= 1} aria-label="−">−</button>
						<span class="value">{prio.played_days}</span>
						<button class="icon-btn sm" onclick={() => setPrio({ played_days: Math.min(60, prio.played_days + 1) })} disabled={prio.played_days >= 60} aria-label="+">+</button>
					</span>
				</div>
			{/if}
		</div>
		<p class="section-foot">{t('prefill.prio.foot')}</p>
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
	.stepper {
		display: inline-flex;
		align-items: center;
		gap: 10px;
	}
	.stepper .value {
		min-width: 2ch;
		text-align: center;
		font-variant-numeric: tabular-nums;
	}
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
