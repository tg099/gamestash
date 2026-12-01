<script lang="ts">
	import { t } from '../i18n.svelte.ts';
	import { dayShort, minutes, type Mode, type Settings } from './prefill.svelte.ts';

	// The week at a glance: one bar per day, midnight to midnight, coloured by what applies when. Windows
	// for some downloads only (updates, a platform) aren't drawn: the bars show the plan for everything.
	let { settings, zone }: { settings: Settings; zone?: string } = $props();

	const STRICT: Record<Mode, number> = { off: 0, limited: 1, full: 2 };
	const general = $derived(settings.windows.filter((w) => !w.kinds && !w.services));

	/** the rule at a minute of a day, as the server decides it: the stricter window wins */
	function at(day: number, m: number): { mode: Mode; mbit: number | null } {
		const yesterday = day === 1 ? 7 : day - 1;
		let best: { mode: Mode; mbit: number | null } | null = null;
		for (const w of general) {
			const s = minutes(w.start);
			const e = minutes(w.end);
			const inside = s < e ? w.days.includes(day) && m >= s && m < e : (w.days.includes(day) && m >= s) || (w.days.includes(yesterday) && m < e);
			if (!inside) continue;
			const r = { mode: w.mode, mbit: w.mbit };
			if (!best || STRICT[r.mode] < STRICT[best.mode] || (r.mode === 'limited' && best.mode === 'limited' && (r.mbit ?? 0) < (best.mbit ?? 0))) best = r;
		}
		return best ?? { mode: settings.outside, mbit: settings.outside_mbit };
	}

	const days = $derived(
		[1, 2, 3, 4, 5, 6, 7].map((day) => {
			const cuts = new Set([0, 1440]);
			for (const w of general) {
				cuts.add(minutes(w.start));
				cuts.add(minutes(w.end));
			}
			const points = [...cuts].sort((a, b) => a - b);
			const parts: { from: number; to: number; mode: Mode; mbit: number | null }[] = [];
			for (let i = 0; i + 1 < points.length; i++) {
				const r = at(day, points[i]);
				const last = parts[parts.length - 1];
				if (last && last.mode === r.mode && last.mbit === r.mbit) last.to = points[i + 1];
				else parts.push({ from: points[i], to: points[i + 1], ...r });
			}
			return { day, parts };
		})
	);

	// now, in the server's time zone (that's where the windows count)
	const now = $derived.by(() => {
		try {
			const f = new Intl.DateTimeFormat('en-GB', { timeZone: zone, weekday: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
			const p = Object.fromEntries(f.formatToParts(new Date()).map((x) => [x.type, x.value]));
			const day = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'].indexOf(p.weekday) + 1;
			return day > 0 ? { day, m: Number(p.hour) * 60 + Number(p.minute) } : null;
		} catch {
			return null;
		}
	});
</script>

<div class="week" role="img" aria-label={t('prefill.week.label')}>
	{#each days as d (d.day)}
		<span class="day t-foot" class:today={now?.day === d.day}>{dayShort(d.day)}</span>
		<span class="track">
			{#each d.parts as p}
				<span class="part {p.mode}" style:left="{(p.from / 1440) * 100}%" style:width="{((p.to - p.from) / 1440) * 100}%"></span>
			{/each}
			{#if now?.day === d.day}<span class="now" style:left="{(now.m / 1440) * 100}%"></span>{/if}
		</span>
	{/each}
	<span></span>
	<span class="hours t-cap" aria-hidden="true"><span>0</span><span>6</span><span>12</span><span>18</span><span>24</span></span>
</div>
<p class="legend t-foot t-2">
	<span class="sw full"></span>{t('prefill.mode.full')}
	<span class="sw limited"></span>{t('prefill.mode.limited')}
	<span class="sw off"></span>{t('prefill.mode.off')}
</p>

<style>
	.week {
		display: grid;
		grid-template-columns: 2.2em 1fr;
		align-items: center;
		gap: 6px 10px;
	}
	.day {
		color: var(--label-2);
		font-weight: 500;
	}
	.day.today {
		color: var(--accent-text);
	}
	.track {
		position: relative;
		height: 14px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.part {
		position: absolute;
		top: 0;
		bottom: 0;
	}
	.part.full {
		background: var(--accent);
	}
	.part.limited {
		background: color-mix(in srgb, var(--accent) 38%, transparent);
	}
	.part.off {
		background: transparent;
	}
	.now {
		position: absolute;
		top: -2px;
		bottom: -2px;
		width: 2px;
		margin-left: -1px;
		border-radius: 1px;
		background: var(--label);
	}
	.hours {
		display: flex;
		justify-content: space-between;
		color: var(--label-3);
		font-size: var(--f-cap);
		font-variant-numeric: tabular-nums;
	}
	.legend {
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 6px;
		margin-top: 12px;
	}
	.sw {
		display: inline-block;
		width: 10px;
		height: 10px;
		border-radius: 3px;
	}
	.sw.limited,
	.sw.off {
		margin-left: 12px;
	}
	.sw.full {
		background: var(--accent);
	}
	.sw.limited {
		background: color-mix(in srgb, var(--accent) 38%, transparent);
	}
	.sw.off {
		background: var(--fill-3);
		box-shadow: inset 0 0 0 1px var(--sep);
	}
</style>
