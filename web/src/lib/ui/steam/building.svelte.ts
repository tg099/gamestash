// What PCs sent and the server is still packing into Steam's chunks (it goes on without the PC, also
// after a restart), and the games it packed since it started.
import { untrack } from 'svelte';
import { api, del } from '#lib/api.ts';
import { cache } from '#lib/cache.svelte.ts';

export type Building = { app_id: number; name: string; queued: number; queued_bytes: number; done: number; bytes: number; too_large: number; failed: number; fetching: boolean };

class ReverseBuilding {
	list = $state<Building[]>([]);
	#users = 0;
	#off: (() => void) | null = null;

	get busy() {
		return this.list.some((b) => b.queued > 0);
	}

	async load() {
		try {
			this.list = await api<Building[]>('/api/steam/reverse/building');
		} catch {
			/* not an admin, or offline: nothing to show */
		}
	}

	/** while a page shows it: loads now and on every change of the queue (call from an $effect) */
	use(): () => void {
		if (this.#users++ === 0)
			untrack(() => {
				this.load();
				this.#off = cache.onChange(['jobs'], () => this.load(), 1500);
			});
		return () => {
			if (--this.#users === 0) {
				this.#off?.();
				this.#off = null;
			}
		};
	}

	async clear() {
		await del('/api/steam/reverse/building').catch(() => {});
		await this.load();
	}
}

export const building = new ReverseBuilding();
