import { api } from '#lib/api.ts';
import type { ManagedUser } from '#lib/types.ts';

// Admins: everyone who can sign in.
class Users {
	list = $state<ManagedUser[]>([]);

	async load() {
		this.list = await api<ManagedUser[]>('/api/admin/users');
	}
}

export const users = new Users();
