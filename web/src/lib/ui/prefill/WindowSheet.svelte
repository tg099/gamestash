<script lang="ts">
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { untrack } from 'svelte';
	import { parseDecimal, serviceName } from '#lib/format.ts';
	import { i18n, t } from '../i18n.svelte.ts';
	import { dayShort, minutes, PLATFORMS, type Kind, type Mode, type Window } from './prefill.svelte.ts';

	// One time window: which days, from when to when, how fast, and for which downloads. Native time
	// pickers, which are the most pleasant thing on a phone; days and platforms as rows of toggles.
	let {
		open = $bindable(false),
		window: initial,
		onsave,
		ondelete
	}: { open?: boolean; window: Window | null; onsave: (w: Window) => void; ondelete?: () => void } = $props();

	let days = $state<number[]>([]);
	let start = $state('01:00');
	let end = $state('08:00');
	let mode = $state<Mode>('full');
	let mbitText = $state('8');
	let kind = $state<'all' | Kind>('all');
	/** the platforms it is for; empty: all */
	let services = $state<string[]>([]);

	// starts from the window each time the sheet opens (not again while it is open)
	$effect(() => {
		if (!open) return;
		untrack(() => {
			days = initial ? [...initial.days] : [1, 2, 3, 4, 5, 6, 7];
			start = initial?.start ?? '01:00';
			end = initial?.end ?? '08:00';
			mode = initial?.mode ?? 'full';
			mbitText = (initial?.mbit ?? 8).toLocaleString(i18n.locale, { maximumFractionDigits: 1, useGrouping: false });
			kind = initial?.kinds?.length === 1 ? initial.kinds[0] : 'all';
			services = initial?.services ? [...initial.services] : [];
		});
	});

	const mbit = $derived(parseDecimal(mbitText));
	const mbitOk = $derived(Number.isFinite(mbit) && mbit >= 0.5 && mbit <= 10000);
	const valid = $derived(days.length > 0 && /^\d\d:\d\d$/.test(start) && /^\d\d:\d\d$/.test(end) && (mode !== 'limited' || mbitOk));
	const overnight = $derived(minutes(end) <= minutes(start));

	function toggleService(p: string) {
		services = services.includes(p) ? services.filter((x) => x !== p) : [...services, p];
		// every platform is the same as no limit
		if (services.length === PLATFORMS.length) services = [];
	}

	function toggle(d: number) {
		days = days.includes(d) ? days.filter((x) => x !== d) : [...days, d].sort((a, b) => a - b);
	}

	function save() {
		if (!valid) return;
		onsave({
			days: [...days].sort((a, b) => a - b),
			start,
			end,
			mode,
			mbit: mode === 'limited' ? Math.round(mbit * 10) / 10 : null,
			kinds: kind === 'all' ? null : [kind],
			services: services.length ? [...services] : null
		});
		open = false;
	}
</script>

<Sheet bind:open label={initial ? t('prefill.win.edit') : t('prefill.win.add')}>
	{#snippet header()}
		<SheetBar title={initial ? t('prefill.win.edit') : t('prefill.win.add')} confirm={{ label: t('common.save'), run: save, disabled: !valid }} />
	{/snippet}
	<div class="wrap">
		<div class="section">
			<div class="section-head"><span class="caps">{t('prefill.win.days')}</span></div>
			<div class="group pad">
				<div class="days" role="group" aria-label={t('prefill.win.days')}>
					{#each [1, 2, 3, 4, 5, 6, 7] as d}
						<button type="button" class="day" aria-pressed={days.includes(d)} onclick={() => toggle(d)}>{dayShort(d)}</button>
					{/each}
				</div>
				<div class="presets">
					<button type="button" class="text-btn" onclick={() => (days = [1, 2, 3, 4, 5, 6, 7])}>{t('prefill.days.all')}</button>
					<button type="button" class="text-btn" onclick={() => (days = [1, 2, 3, 4, 5])}>{t('prefill.days.weekdays')}</button>
					<button type="button" class="text-btn" onclick={() => (days = [6, 7])}>{t('prefill.days.weekend')}</button>
				</div>
			</div>
			{#if !days.length}<p class="section-foot warn">{t('prefill.win.noDays')}</p>{/if}
		</div>

		<div class="section">
			<div class="group">
				<label class="cell">
					<span class="grow">{t('prefill.win.from')}</span>
					<input class="time" type="time" bind:value={start} required />
				</label>
				<label class="cell">
					<span class="grow">{t('prefill.win.to')}</span>
					<input class="time" type="time" bind:value={end} required />
				</label>
			</div>
			<p class="section-foot">{overnight ? (start === end ? t('prefill.win.wholeDay') : t('prefill.win.overnight')) : t('prefill.win.timesHint')}</p>
		</div>

		<div class="section">
			<div class="section-head"><span class="caps">{t('prefill.win.speed')}</span></div>
			<div class="group pad">
				<Segmented
					bind:value={mode}
					label={t('prefill.win.speed')}
					options={[
						{ value: 'full', label: t('prefill.mode.full') },
						{ value: 'limited', label: t('prefill.mode.limited') },
						{ value: 'off', label: t('prefill.mode.off') }
					]}
				/>
			</div>
			{#if mode === 'limited'}
				<div class="group cap">
					<label class="cell">
						<span class="grow">{t('prefill.win.atMost')}</span>
						<input class="num" class:bad={!mbitOk} type="text" inputmode="decimal" autocomplete="off" bind:value={mbitText} aria-invalid={!mbitOk} />
						<span class="t-2">Mbit/s</span>
					</label>
				</div>
				{#if !mbitOk}<p class="section-foot warn">{t('err.prefill_mbit_invalid')}</p>{/if}
			{/if}
			<p class="section-foot">{t(mode === 'full' ? 'prefill.win.fullHint' : mode === 'limited' ? 'prefill.win.limitedHint' : 'prefill.win.offHint')}</p>
		</div>

		<div class="section">
			<div class="section-head"><span class="caps">{t('prefill.win.for')}</span></div>
			<div class="group pad">
				<Segmented
					bind:value={kind}
					label={t('prefill.win.for')}
					options={[
						{ value: 'all', label: t('prefill.win.forAll') },
						{ value: 'update', label: t('prefill.win.forUpdates') },
						{ value: 'new', label: t('prefill.win.forNew') }
					]}
				/>
				<div class="plats" role="group" aria-label={t('prefill.win.platforms')}>
					{#each PLATFORMS as p (p)}
						<button type="button" class="pick" aria-pressed={services.includes(p)} onclick={() => toggleService(p)}>{serviceName(p)}</button>
					{/each}
				</div>
			</div>
			<p class="section-foot">{services.length ? t('prefill.win.platformsSome') : t('prefill.win.platformsAll')}</p>
		</div>

		{#if initial && ondelete}
			<div class="section">
				<div class="group">
					<button
						class="cell center"
						onclick={() => {
							ondelete();
							open = false;
						}}><span class="grow danger">{t('prefill.win.delete')}</span></button
					>
				</div>
			</div>
		{/if}
	</div>
</Sheet>

<style>
	.wrap {
		padding: 4px 0 8px;
	}
	.pad {
		padding: 12px;
	}
	.days {
		display: grid;
		grid-template-columns: repeat(7, 1fr);
		gap: 6px;
	}
	.day {
		justify-self: center;
		width: min(100%, 46px);
		aspect-ratio: 1;
		border-radius: 50%;
		background: var(--fill-3);
		color: var(--label);
		font-size: var(--f-sub);
		font-weight: 500;
		transition:
			background 160ms var(--ease),
			color 160ms var(--ease);
	}
	.day[aria-pressed='true'] {
		background: var(--accent);
		color: #fff;
	}
	.presets {
		display: flex;
		flex-wrap: wrap;
		justify-content: center;
		gap: 4px 16px;
		margin-top: 6px;
	}
	.presets .text-btn {
		min-height: 36px;
		font-size: var(--f-sub);
	}
	.time,
	.num {
		border: 0;
		outline: none;
		background: var(--fill-3);
		color: var(--label);
		font: inherit;
		font-variant-numeric: tabular-nums;
		padding: 6px 10px;
		border-radius: 10px;
	}
	.time:focus-visible,
	.num:focus-visible {
		box-shadow: 0 0 0 2px var(--accent);
	}
	.num {
		width: 5.5em;
		text-align: right;
	}
	.num.bad {
		box-shadow: 0 0 0 1.5px var(--red);
	}
	.cap {
		margin-top: 10px;
	}
	.plats {
		display: flex;
		flex-wrap: wrap;
		gap: 6px;
		margin-top: 12px;
	}
</style>
