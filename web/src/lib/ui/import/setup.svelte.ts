// Optional steps of the overview's setup checklist the admins put away (one list for the instance).
import { api, put } from '#lib/api.ts';

export type SetupHint = 'import';

class SetupHints {
	/** null until loaded: nothing optional shows before we know it wasn't put away */
	hidden = $state<SetupHint[] | null>(null);

	async load() {
		this.hidden = (await api<{ hidden: SetupHint[] }>('/api/admin/setup')).hidden;
	}

	async set(hint: SetupHint, hide: boolean) {
		const next: SetupHint[] = [...(this.hidden ?? []).filter((h) => h !== hint), ...(hide ? [hint] : [])];
		const before = this.hidden;
		this.hidden = next;
		try {
			this.hidden = (await put<{ hidden: SetupHint[] }>('/api/admin/setup', { hidden: next })).hidden;
		} catch (e) {
			this.hidden = before;
			throw e;
		}
	}
}
export const setupHints = new SetupHints();
