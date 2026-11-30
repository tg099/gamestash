<script lang="ts">
	import { api, del, post } from '#lib/api.ts';
	import { bytes, num } from '#lib/format.ts';
	import Glyph from '../Glyph.svelte';
	import Sheet from '../Sheet.svelte';
	import SheetBar from '../SheetBar.svelte';
	import { t, type Key } from '../i18n.svelte.ts';
	import { ui } from '../ui.svelte.ts';

	// Rückwärts-Import: this browser runs on the PC where the game is installed. It reads the game
	// folder the person picks and sends Gamestash the plain bytes of the chunks the cache lacks; the
	// server checks, rebuilds and stores them. Nothing on the PC is written.
	let { open = $bindable(false), appId, game, ondone }: { open?: boolean; appId: number; game: string; ondone?: () => void } = $props();

	type Plan = { id: string; app_id: number; game: string; chunks: number; bytes: number; files: { path: string; size: number; chunks: { id: string; offset: number; length: number }[] }[]; depots: { depot_id: number; problem: string | null }[] };
	type Status = { id: string; total: number; done: number; mismatch: number; too_large: number; failed: number; queued: number; bytes: number; finished: boolean };

	let phase = $state<'intro' | 'preparing' | 'ready' | 'sending' | 'done'>('intro');
	let plan = $state<Plan | null>(null);
	let status = $state<Status | null>(null);
	let matched = $state(0);
	let missingNames = $state<string[]>([]);
	let sent = $state(0);
	let input: HTMLInputElement | undefined = $state();
	let abort: AbortController | null = null;
	let timer = 0;

	$effect(() => {
		if (!open) return;
		phase = 'intro';
		plan = null;
		status = null;
		matched = 0;
		missingNames = [];
		sent = 0;
		return () => stop(false);
	});

	async function prepare() {
		phase = 'preparing';
		try {
			plan = await post<Plan>(`/api/steam/games/${appId}/reverse`);
			phase = plan.chunks > 0 ? 'ready' : 'done';
		} catch (e) {
			ui.fail(e);
			phase = 'intro';
		}
	}

	/** the picked folder's files by path inside the game folder, lower case (Windows doesn't mind case) */
	function index(files: FileList, strip: number): Map<string, File> {
		const map = new Map<string, File>();
		for (const f of Array.from(files)) {
			const parts = (f.webkitRelativePath || f.name).split('/');
			map.set(parts.slice(strip).join('/').toLowerCase(), f);
		}
		return map;
	}

	async function picked() {
		if (!plan || !input?.files?.length) return;
		// the game folder itself, or the folder above it ("common"): whichever finds more
		const a = index(input.files, 1);
		const b = index(input.files, 2);
		const hits = (m: Map<string, File>) => plan!.files.filter((f) => m.has(f.path.toLowerCase())).length;
		const map = hits(b) > hits(a) ? b : a;
		const found = plan.files.filter((f) => map.has(f.path.toLowerCase()));
		matched = found.length;
		missingNames = plan.files.filter((f) => !map.has(f.path.toLowerCase())).slice(0, 3).map((f) => f.path);
		if (found.length === 0) return;
		await send(found.map((f) => ({ file: map.get(f.path.toLowerCase())!, chunks: f.chunks })));
	}

	async function send(work: { file: File; chunks: Plan['files'][number]['chunks'] }[]) {
		if (!plan) return;
		phase = 'sending';
		sent = 0;
		abort = new AbortController();
		const signal = abort.signal;
		const jobs = work.flatMap((w) => w.chunks.map((c) => ({ file: w.file, c })));
		let next = 0;
		poll();
		const worker = async () => {
			while (next < jobs.length && !signal.aborted) {
				const { file, c } = jobs[next++];
				try {
					await fetch(`/api/steam/reverse/${plan!.id}/chunks/${c.id}`, {
						method: 'POST',
						headers: { 'X-Gamestash': '1', 'Content-Type': 'application/octet-stream' },
						body: file.slice(c.offset, c.offset + c.length),
						credentials: 'same-origin',
						signal
					});
				} catch {
					if (signal.aborted) return;
				}
				sent++;
			}
		};
		// a few at a time: the browser's connections; the server builds on all its cores behind a queue
		await Promise.all(Array.from({ length: 6 }, worker));
		await refreshStatus();
		while (status && !status.finished && status.queued > 0 && !signal.aborted) {
			await new Promise((r) => setTimeout(r, 800));
			await refreshStatus();
		}
		clearInterval(timer);
		if (!signal.aborted) {
			phase = 'done';
			ondone?.();
		}
	}

	async function refreshStatus() {
		if (!plan) return;
		try {
			status = await api<Status>(`/api/steam/reverse/${plan.id}`);
		} catch {
			/* next round */
		}
	}

	function poll() {
		clearInterval(timer);
		timer = window.setInterval(refreshStatus, 1000);
	}

	function stop(close = true) {
		abort?.abort();
		clearInterval(timer);
		if (plan) del(`/api/steam/reverse/${plan.id}`).catch(() => {});
		if (close) open = false;
	}

	const total = $derived(plan?.chunks ?? 0);
	const problems = $derived((plan?.depots ?? []).filter((x) => x.problem));
	const share = $derived(status && total ? Math.min(1, (status.done + status.mismatch + status.too_large + status.failed) / total) : 0);
</script>

<Sheet bind:open label={t('rev.title')}>
	{#snippet header()}
		<SheetBar title={t('rev.title')} leading={{ label: t('common.cancel'), run: () => stop() }} />
	{/snippet}
	<div class="body">
		<div class="section">
			<div class="group pad">
				<p class="t-sub">{t('rev.intro', { game })}</p>
				<p class="t-foot t-2">{t('rev.where')}</p>
			</div>
			<p class="section-foot warn-text">{t('rev.test')}</p>
		</div>

		{#if phase === 'intro' || phase === 'preparing'}
			<div class="section">
				<button class="pb pb-fill wide" onclick={prepare} disabled={phase === 'preparing'}>{phase === 'preparing' ? t('rev.preparing') : t('rev.prepare')}</button>
			</div>
		{/if}

		{#if plan}
			<div class="section">
				<div class="group pad">
					<p class="strong">{plan.chunks > 0 ? t('rev.need', { n: num(plan.chunks), size: bytes(plan.bytes) }) : t('rev.nothing')}</p>
					{#each problems as p (p.depot_id)}
						<p class="t-foot warn-text">{t(`rev.problem.${p.problem}` as Key)}</p>
					{/each}
				</div>
			</div>
		{/if}

		{#if phase === 'ready'}
			<div class="section">
				<input class="hidden" type="file" multiple bind:this={input} onchange={picked} {...{ webkitdirectory: true }} />
				<button class="pb pb-fill wide" onclick={() => input?.click()}><Glyph name="disk" size={18} weight={2.2} />{matched ? t('rev.again') : t('rev.pick')}</button>
				<p class="section-foot">{t('rev.pickHint')}</p>
				{#if matched === 0 && missingNames.length}<p class="section-foot warn-text">{t('rev.notFound', { list: missingNames.join(', ') })}</p>{/if}
			</div>
		{/if}

		{#if phase === 'sending' || phase === 'done'}
			<div class="section">
				<div class="group pad">
					<p class="t-foot t-2">{t('rev.matched', { n: num(matched), total: num(plan?.files.length ?? 0) })}</p>
					<div class="meter" role="progressbar" aria-valuemin="0" aria-valuemax="1" aria-valuenow={share}><span style:width="{share * 100}%"></span></div>
					{#if status}
						{#if phase === 'done'}
							<p class="strong">{t('rev.done', { n: num(status.done), size: bytes(status.bytes) })}</p>
						{:else}
							<p class="t-sub">{t('rev.progress', { done: num(status.done), total: num(total), size: bytes(status.bytes) })}</p>
						{/if}
						{#if status.mismatch}<p class="t-foot t-2">{t('rev.mismatch', { n: num(status.mismatch) })}</p>{/if}
						{#if status.too_large}<p class="t-foot t-2">{t('rev.tooLarge', { n: num(status.too_large) })}</p>{/if}
						{#if status.failed}<p class="t-foot warn-text">{t('rev.failed', { n: num(status.failed) })}</p>{/if}
					{:else}
						<p class="t-sub">{t('rev.sending')}</p>
					{/if}
				</div>
			</div>
			{#if phase === 'done'}
				<div class="section"><button class="pb pb-fill wide" onclick={() => (open = false)}>{t('common.done')}</button></div>
			{/if}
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
	.pad {
		display: grid;
		gap: 8px;
		padding: 16px 20px;
	}
	.strong {
		font-weight: 500;
	}
	.wide {
		width: calc(100% - 32px);
		margin: 0 16px;
		gap: 8px;
	}
	.hidden {
		display: none;
	}
	.meter {
		height: 8px;
		border-radius: 999px;
		background: var(--fill-3);
		overflow: hidden;
	}
	.meter span {
		display: block;
		height: 100%;
		border-radius: 999px;
		background: var(--accent);
		transition: width 0.4s ease;
	}
</style>
