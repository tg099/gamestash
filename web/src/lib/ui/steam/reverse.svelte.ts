// Rückwärts-Import, running: taking games over from this PC's files, one after the other. It lives here and
// not in a sheet, so it keeps going while the sheet is closed and the person looks around the app; only
// leaving or reloading the page ends it (the browser asks first). What is done stays done: a new run
// carries on with what is still missing. The server only checks and stores what it gets and packs it
// afterwards by itself: once everything is sent, the PC can be switched off.
import { api, del, post } from '#lib/api.ts';
import { steam } from './steam.svelte.ts';

export type Chunk = { id: string; offset: number; length: number };
export type Plan = { id: string; chunks: number; bytes: number; files: { path: string; chunks: Chunk[] }[]; depots: { depot_id: number; problem: string | null }[] };
type Status = { done: number; mismatch: number; no_room: number; bytes: number };

/** a game to take over, with its folder's files by path inside it (lower case); several candidates when unsure which level was picked */
export type Source = { app_id: number; name: string; files: Map<string, File>[] };
export type Result = { app_id: number; name: string; taken: number; done: number; mismatch: number; noRoom: number; problems: string[]; error: string | null; nothing: boolean; found: number; files: number };
export type Current = { app_id: number; name: string; index: number; count: number; step: 'prepare' | 'send'; sent: number; total: number; need: number; needBytes: number };

/** the server only checks and stores each chunk: a few more at a time keep the network busy */
const PARALLEL = 6;
const TRIES = 8;
const UPLOAD_TIMEOUT = 180_000;

const sleep = (ms: number, signal: AbortSignal) =>
	new Promise<void>((resolve) => {
		const t = setTimeout(resolve, ms);
		signal.addEventListener('abort', () => (clearTimeout(t), resolve()), { once: true });
	});

function timeout(signal: AbortSignal, ms: number): AbortSignal {
	const any = (AbortSignal as unknown as { any?: (s: AbortSignal[]) => AbortSignal }).any;
	return any && 'timeout' in AbortSignal ? any([signal, AbortSignal.timeout(ms)]) : signal;
}

class Stopped extends Error {}

class ReverseRun {
	running = $state(false);
	current = $state<Current | null>(null);
	results = $state<Result[]>([]);
	/** the run ended by itself (not stopped) */
	finished = $state(false);

	#abort: AbortController | null = null;
	#session: string | null = null;
	#wake: { release: () => Promise<void> } | null = null;
	/** counted here, shown a few times a second: redrawing for every chunk makes a big run sluggish */
	#sent = 0;
	#tick = 0;

	get taken() {
		return this.results.reduce((s, r) => s + r.taken, 0);
	}

	/** progress of the game being taken over, 0…1 */
	get share() {
		const c = this.current;
		return c && c.total ? Math.min(1, c.sent / c.total) : 0;
	}

	async start(games: Source[]) {
		if (this.running || !games.length) return;
		this.running = true;
		this.finished = false;
		this.results = [];
		const abort = (this.#abort = new AbortController());
		window.addEventListener('beforeunload', this.#leave);
		try {
			this.#wake = (await (navigator as Navigator & { wakeLock?: { request: (t: 'screen') => Promise<{ release: () => Promise<void> }> } }).wakeLock?.request('screen')) ?? null;
		} catch {
			/* the PC may go to sleep: then it carries on when it wakes */
		}
		this.#tick = window.setInterval(() => {
			if (this.current && this.current.sent !== this.#sent) this.current.sent = this.#sent;
		}, 250);
		try {
			for (let i = 0; i < games.length && !abort.signal.aborted; i++) {
				const g = games[i];
				this.current = { app_id: g.app_id, name: g.name, index: i, count: games.length, step: 'prepare', sent: 0, total: 0, need: 0, needBytes: 0 };
				let result: Result;
				try {
					result = await this.#take(g, abort.signal);
				} catch (e) {
					// stopped, or signed out: the run ends here
					if (abort.signal.aborted || e instanceof Stopped || (e as { status?: number }).status === 401) break;
					result = { app_id: g.app_id, name: g.name, taken: 0, done: 0, mismatch: 0, noRoom: 0, problems: [], error: errorCode(e), nothing: false, found: 0, files: 0 };
				}
				this.results.push(result);
				// the library shows the new numbers as each game is through
				steam.load();
			}
			this.finished = !abort.signal.aborted;
		} finally {
			clearInterval(this.#tick);
			window.removeEventListener('beforeunload', this.#leave);
			this.#wake?.release().catch(() => {});
			this.#wake = null;
			this.current = null;
			this.running = false;
			this.#abort = null;
		}
	}

	stop() {
		this.#abort?.abort();
		if (this.#session) del(`/api/steam/reverse/${this.#session}`).catch(() => {});
		this.#session = null;
	}

	/** results and the end screen go; for a new run */
	reset() {
		if (this.running) return;
		this.results = [];
		this.finished = false;
	}

	#leave = (e: BeforeUnloadEvent) => {
		e.preventDefault();
		e.returnValue = '';
	};

	/** one game: plan, send; a lost session (server restarted) starts over with what is still missing */
	async #take(g: Source, signal: AbortSignal): Promise<Result> {
		const r: Result = { app_id: g.app_id, name: g.name, taken: 0, done: 0, mismatch: 0, noRoom: 0, problems: [], error: null, nothing: false, found: 0, files: 0 };
		for (let round = 0; round < 4; round++) {
			if (signal.aborted) throw new Stopped();
			this.current = { ...this.current!, step: 'prepare' };
			const plan = await post<Plan>(`/api/steam/games/${g.app_id}/reverse`);
			this.#session = plan.id;
			try {
				if (round === 0) {
					r.problems = plan.depots.filter((d) => d.problem).map((d) => d.problem!);
					this.current = { ...this.current!, need: plan.chunks, needBytes: plan.bytes };
				}
				if (!plan.chunks) {
					r.nothing = round === 0;
					return r;
				}
				// the game folder itself or the folder above it: whichever finds more
				const hits = (m: Map<string, File>) => plan.files.filter((f) => m.has(f.path.toLowerCase())).length;
				const files = g.files.reduce((best, m) => (hits(m) > hits(best) ? m : best), g.files[0]);
				const jobs = plan.files.flatMap((f) => {
					const file = files.get(f.path.toLowerCase());
					return file ? f.chunks.map((c) => ({ file, c })) : [];
				});
				if (round === 0) {
					r.files = plan.files.length;
					r.found = plan.files.filter((f) => files.has(f.path.toLowerCase())).length;
				}
				if (!jobs.length) return r;
				this.#sent = 0;
				this.current = { ...this.current!, step: 'send', sent: 0, total: jobs.length };
				const gone = await this.#send(plan.id, jobs, signal);
				if (signal.aborted) throw new Stopped();
				if (gone) continue;
				const st = await status(plan.id, signal);
				if (signal.aborted) throw new Stopped();
				if (!st) continue;
				r.taken += st.bytes;
				r.done += st.done;
				r.mismatch += st.mismatch;
				r.noRoom += st.no_room;
				return r;
			} finally {
				del(`/api/steam/reverse/${plan.id}`).catch(() => {});
				this.#session = null;
			}
		}
		r.error = 'lost';
		return r;
	}

	/** sends every chunk, a few at a time, each tried again on errors. True if the server lost the session. */
	async #send(session: string, jobs: { file: File; c: Chunk }[], signal: AbortSignal): Promise<boolean> {
		let next = 0;
		let gone = false;
		let full = false;
		const worker = async () => {
			while (next < jobs.length && !signal.aborted && !gone && !full) {
				const { file, c } = jobs[next++];
				const outcome = await upload(session, file, c, signal);
				// the cache disk is full: everything else would be turned away as well
				if (outcome === 'full') full = true;
				if (outcome === 'gone') {
					// the chunk isn't wanted (fine) or the session is gone (the server restarted): which one?
					if (!(await alive(session))) gone = true;
				}
				this.#sent++;
			}
		};
		// a few at a time: the server builds on all its cores behind a queue and holds requests while it is full
		await Promise.all(Array.from({ length: PARALLEL }, worker));
		return gone;
	}
}

async function upload(session: string, file: File, c: Chunk, signal: AbortSignal): Promise<'ok' | 'gone' | 'full' | 'skipped'> {
	for (let attempt = 1; ; attempt++) {
		if (signal.aborted) return 'skipped';
		let status = 0;
		try {
			const res = await fetch(`/api/steam/reverse/${session}/chunks/${c.id}`, {
				method: 'POST',
				headers: { 'X-Gamestash': '1', 'Content-Type': 'application/octet-stream' },
				body: file.slice(c.offset, c.offset + c.length),
				credentials: 'same-origin',
				signal: timeout(signal, UPLOAD_TIMEOUT)
			});
			status = res.status;
			// read to the end, so the connection is free for the next one
			const text = await res.text().catch(() => '');
			if (res.ok) return 'ok';
			if (status === 404) return 'gone';
			if (status === 409 && text.includes('reverse_no_room')) return 'full';
			if (status === 401) throw new Stopped();
			// anything else the server said no to won't get better by asking again
			if (status < 500 && status !== 408 && status !== 429) return 'skipped';
		} catch (e) {
			if (e instanceof Stopped) throw e;
			// the network, a timeout, the file no longer readable: try again
		}
		if (attempt >= TRIES) return 'skipped';
		await sleep(Math.min(30_000, 1000 * 2 ** attempt), signal);
	}
}

/** what the server got of this run; null if it lost the session (restarted) or the run was stopped */
async function status(session: string, signal: AbortSignal): Promise<Status | null> {
	for (;;) {
		if (signal.aborted) return null;
		try {
			return await api<Status>(`/api/steam/reverse/${session}`);
		} catch (e) {
			// only a lost session starts over; auth loss stops the run
			const st = (e as { status?: number }).status;
			if (st === 404) return null;
			if (st === 401 || st === 403) throw new Stopped();
			await sleep(3000, signal);
		}
	}
}

async function alive(session: string): Promise<boolean> {
	try {
		await api(`/api/steam/reverse/${session}`);
		return true;
	} catch (e) {
		return (e as { status?: number }).status !== 404;
	}
}

function errorCode(e: unknown): string {
	const code = (e as { code?: string; error?: string })?.code ?? (e as { error?: string })?.error;
	return typeof code === 'string' ? code : 'failed';
}

export const reverse = new ReverseRun();
