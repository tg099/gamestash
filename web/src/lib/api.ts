import { errorText, t } from './ui/i18n.svelte.ts';

export class ApiError extends Error {
	constructor(
		message: string,
		public status: number,
		public code?: string
	) {
		super(message);
	}
}

type Opts = { method?: string; body?: unknown; signal?: AbortSignal };

/** set by the app: a request found the session gone (expired, or signed out on another device) */
export const session: { lost: (() => void) | null } = { lost: null };

// What a page shows is still on its way: reads in flight (and the live view's first frame). A page
// waits for them before it shows (Settle), so nothing it renders moves once you can see it.
let loading = 0;
export const loads = {
	begin: () => void loading++,
	end: () => void (loading = Math.max(0, loading - 1))
};

/** resolves once no read has been in flight for two frames (what they brought is drawn), or after `max` ms */
export function settled(max = 1200): Promise<void> {
	return new Promise((done) => {
		const until = performance.now() + max;
		let calm = 0;
		const check = () => {
			calm = loading === 0 ? calm + 1 : 0;
			if (calm >= 2 || performance.now() >= until) done();
			else requestAnimationFrame(check);
		};
		requestAnimationFrame(check);
	});
}

/** All requests carry X-Gamestash, which the server requires for state-changing calls (CSRF). */
export async function api<T = any>(path: string, opts: Opts = {}): Promise<T> {
	const read = !opts.method && opts.body === undefined;
	if (read) loads.begin();
	try {
		return await request<T>(path, opts);
	} finally {
		if (read) loads.end();
	}
}

async function request<T>(path: string, opts: Opts): Promise<T> {
	let res: Response;
	try {
		res = await fetch(path, {
			method: opts.method ?? (opts.body !== undefined ? 'POST' : 'GET'),
			headers: {
				'X-Gamestash': '1',
				...(opts.body !== undefined ? { 'Content-Type': 'application/json' } : {})
			},
			body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined,
			credentials: 'same-origin',
			signal: opts.signal
		});
	} catch (e) {
		// a cancelled request stays a cancellation; anything else means the server can't be reached
		if ((e as Error)?.name === 'AbortError') throw e;
		throw new ApiError(t('err.offline'), 0);
	}
	let data: any = null;
	let text = '';
	try {
		text = await res.text();
	} catch (e) {
		// the connection broke while the answer was arriving: the same as not reaching the server
		if ((e as Error)?.name === 'AbortError') throw e;
		throw new ApiError(t('err.offline'), 0);
	}
	if (text) {
		try {
			data = JSON.parse(text);
		} catch {
			data = text;
		}
	}
	if (!res.ok) {
		// the sign-in itself answers 401 for a wrong password: that is no lost session
		const lost = res.status === 401 && !path.startsWith('/api/auth/login');
		if (lost) session.lost?.();
		const code: string | undefined = typeof data?.error === 'string' ? data.error : undefined;
		let msg = errorText(code);
		if (lost) msg = t('err.session');
		else if (!code && res.status >= 502 && res.status <= 504) msg = t('err.offline');
		else if (!code) msg = t('err.status', { status: res.status });
		throw new ApiError(msg, res.status, code);
	}
	return data as T;
}

export const post = <T = any>(path: string, body: unknown = {}) => api<T>(path, { method: 'POST', body });
export const put = <T = any>(path: string, body: unknown = {}) => api<T>(path, { method: 'PUT', body });
export const del = <T = any>(path: string) => api<T>(path, { method: 'DELETE' });
