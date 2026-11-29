<script lang="ts">
	import { cache } from '#lib/cache.svelte.ts';
	import { mbit, speed } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Segmented from '../Segmented.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import Switch from '../Switch.svelte';
	import { i18n, t } from '../i18n.svelte.ts';
	import { ago, copyText, ui } from '../ui.svelte.ts';
	import WeekStrip from './WeekStrip.svelte';
	import WindowSheet from './WindowSheet.svelte';
	import { daysText, hhmm, modeText, prefill, statusText, type ApiKey, type Mode, type Settings, type Window } from './prefill.svelte.ts';

	// Admins: when and how fast Gamestash may load from the internet, and the keys Home Assistant uses
	// for game mode. Every change is saved at once, like a settings app.
	let { open = $bindable(false) }: { open?: boolean } = $props();

	let s = $state<Settings | null>(null);
	let keys = $state<ApiKey[]>([]);
	let fresh = $state<{ name: string; key: string } | null>(null);
	let naming = $state(false);
	let keyName = $state('Home Assistant');
	let editing = $state<number | null>(null); // index, -1 = new
	let windowOpen = $state(false);

	$effect(() => {
		if (!open) return;
		fresh = null;
		naming = false;
		prefill.settings().then((v) => (s = v), ui.fail);
		prefill.keys().then((v) => (keys = v), () => {});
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

	async function createKey() {
		const name = keyName.trim();
		if (!name) return;
		try {
			const k = await prefill.createKey(name);
			fresh = { name: k.name, key: k.key };
			naming = false;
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

	const phaseKey = $derived(lat ? (d?.status.state === 'running' || lat.phase === 'learning' ? (`prefill.lat.${lat.phase}` as const) : 'prefill.lat.idle') : null);
	const ms = (v: number | null | undefined) => (v == null ? '–' : `${Math.round(v).toLocaleString(i18n.locale)} ms`);
</script>

<Sheet bind:open label={t('prefill.settings.title')}>
	{#snippet header()}
		<SheetBar title={t('prefill.settings.title')} leading={{ label: t('common.back'), icon: 'chevronLeft', run: () => (open = false) }} />
	{/snippet}
	<div class="wrap">
		{#if d}
			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="grow">{statusText(d, speed)}</span>
						{#if d.status.state === 'running'}<span class="value t-foot">{t('prefill.settings.connections', { n: d.status.connections })}</span>{/if}
					</div>
					{#if cache.summary?.line_speed}
						<div class="cell">
							<span class="grow">{t('prefill.settings.line')}</span>
							<span class="value">{mbit(cache.summary.line_speed)}</span>
						</div>
					{/if}
				</div>
			</div>
		{/if}

		{#if s}
			<div class="section">
				<div class="section-head"><span class="caps">{t('prefill.win.title')}</span></div>
				<div class="group">
					<div class="strip"><WeekStrip settings={s} zone={d?.status.zone} /></div>
					{#each s.windows as w, i}
						<button class="cell" style:--inset="62px" onclick={() => editWindow(i)}>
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
					<button class="cell" style:--inset="62px" onclick={() => editWindow(-1)}>
						<span class="tile-icon plus"><Glyph name="plus" size={18} weight={2.6} /></span>
						<span class="grow tintc">{t('prefill.win.add')}</span>
					</button>
				</div>
				<p class="section-foot">{t('prefill.win.foot', { zone: d?.status.zone ?? '' })}</p>
			</div>

			<div class="section">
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
				</div>
				{#if s.outside === 'limited'}
					<div class="group cap">
						<label class="cell">
							<span class="grow">{t('prefill.win.atMost')}</span>
							<input class="num" type="number" inputmode="decimal" min="0.5" max="10000" step="0.5" bind:value={s.outside_mbit} oninput={() => save()} />
							<span class="t-2">Mbit/s</span>
						</label>
					</div>
				{/if}
				<p class="section-foot">{t('prefill.outside.foot')}</p>
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('prefill.lat.title')}</span></div>
				<div class="group">
					<div class="cell">
						<span class="grow">{t('prefill.lat.switch')}</span>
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
			</div>

			<div class="section">
				<div class="group">
					<div class="cell">
						<span class="grow">{t('prefill.live.switch')}</span>
						<Switch bind:checked={s.live_first} label={t('prefill.live.switch')} onchange={() => save(true)} />
					</div>
				</div>
				<p class="section-foot">{t('prefill.live.foot')}</p>
			</div>

			<div class="section">
				<div class="section-head"><span class="caps">{t('prefill.keys.title')}</span></div>
				<div class="group">
					{#each keys as k (k.id)}
						<div class="cell" style:--inset="62px">
							<span class="tile-icon" style:background="var(--tile-slate)"><Glyph name="key" size={17} weight={2.2} /></span>
							<span class="grow">
								<span class="b clip">{k.name}</span>
								<span class="b t-foot t-2">{k.last_used_at ? t('prefill.keys.used', { ago: ago(k.last_used_at) }) : t('prefill.keys.unused')}</span>
							</span>
							<button class="gbtn round glass lq" onclick={() => revoke(k)} aria-label={t('prefill.keys.revokeNamed', { name: k.name })} title={t('prefill.keys.revoke')}>
								<Glyph name="trash" size={17} weight={2.2} />
							</button>
						</div>
					{/each}
					{#if naming}
						<div class="cell" style:--inset="62px">
							<span class="tile-icon plus"><Glyph name="key" size={17} weight={2.2} /></span>
							<!-- svelte-ignore a11y_autofocus (opened by the button just tapped) -->
							<input
								class="in"
								bind:value={keyName}
								maxlength="60"
								autofocus
								aria-label={t('prefill.keys.name')}
								placeholder={t('prefill.keys.name')}
								onkeydown={(e) => e.key === 'Enter' && createKey()}
							/>
							<button class="cell-pill" onclick={createKey} disabled={!keyName.trim()}>{t('prefill.keys.create')}</button>
						</div>
					{:else}
						<button class="cell" style:--inset="62px" onclick={() => (naming = true)}>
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
				<div class="group code">
					<pre class="mono">{example}</pre>
					<button class="gbtn round glass lq copy" onclick={() => copyText(example)} aria-label={t('prefill.keys.copyExample')} title={t('prefill.keys.copyExample')}><Glyph name="copy" size={17} weight={2.2} /></button>
				</div>
				<p class="section-foot">{t('prefill.keys.exampleFoot')}</p>
			</div>
		{/if}
	</div>
</Sheet>

<WindowSheet bind:open={windowOpen} window={editing !== null && editing >= 0 && s ? s.windows[editing] : null} onsave={putWindow} ondelete={editing !== null && editing >= 0 ? dropWindow : undefined} />

<style>
	.wrap {
		padding: 4px 0 calc(var(--safe-bottom) + 40px);
	}
	.strip {
		padding: 16px 18px 14px;
	}
	.pad {
		padding: 10px;
	}
	.cap {
		margin-top: 10px;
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
		margin-top: 14px;
	}
	.code pre {
		margin: 0;
		padding: 14px 60px 14px 18px;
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
</style>
