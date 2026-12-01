// Taking over the old LanCache cache (admins): state from /api/admin/import, polled while a run is going.
import { api, post, type ApiError } from '#lib/api.ts';

export type Tally = { name: string; files: number; bytes: number };
export type Report = {
	mode: 'check' | 'import';
	started_at: number;
	finished_at: number | null;
	cancelled: boolean;
	error: string | null;
	files: number;
	bytes: number;
	found: number;
	found_bytes: number;
	imported: number;
	imported_bytes: number;
	recent: number;
	blocked_dirs: number;
	read_only: boolean;
	services: Tally[];
	skipped: Tally[];
};
export type ImportStatus = {
	dir: string | null;
	dir_exists: boolean;
	writable: boolean | null;
	completed_at: number | null;
	running: boolean;
	resumable: boolean;
	job: Report | null;
	rate: number | null;
	file_rate: number | null;
	eta_seconds: number | null;
	check: Report | null;
	result: Report | null;
};

class Importer {
	status = $state<ImportStatus | null>(null);
	open = $state(false);
	#timer = 0;

	async load() {
		try {
			this.status = await api<ImportStatus>('/api/admin/import');
		} catch (e) {
			// signed out (or no longer an admin): no more asking
			if ((e as ApiError).status === 401 || (e as ApiError).status === 403) {
				clearTimeout(this.#timer);
				this.status = null;
			}
			throw e;
		} finally {
			this.#poll();
		}
	}

	check = () => this.#begin('/api/admin/import/check');
	start = () => this.#begin('/api/admin/import/start');

	async cancel() {
		this.status = await post<ImportStatus>('/api/admin/import/cancel');
		this.#poll();
	}

	async #begin(path: string) {
		this.status = await post<ImportStatus>(path);
		this.#poll();
	}

	// once a second while the sheet shows a run, every 10 s while it runs out of sight
	#poll() {
		clearTimeout(this.#timer);
		if (!this.status?.running) return;
		this.#timer = window.setTimeout(() => this.load().catch(() => {}), this.open ? 1000 : 10000);
	}
}
export const importer = new Importer();
