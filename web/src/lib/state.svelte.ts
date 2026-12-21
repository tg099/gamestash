// Data of the signed-in user.
import { api, post, session } from './api.ts';
import { cache } from './cache.svelte.ts';
import type { User } from './types.ts';
import { t } from './ui/i18n.svelte.ts';
import { ui } from './ui/ui.svelte.ts';
import { users } from './ui/users.svelte.ts';
import { updates } from './updates.svelte.ts';

class AppState {
	ready = $state(false);
	setupNeeded = $state(false);
	user = $state<User | null>(null);
	/** the session ended while the app was open: the sign-in page says so */
	expired = $state(false);

	constructor() {
		session.lost = () => {
			if (!this.user) return;
			ui.closeAll();
			this.signedOut();
			this.expired = true;
		};
	}

	async boot(signal: AbortSignal) {
		const s = await api<{ setup_needed: boolean; user: User | null }>('/api/auth/state', { signal });
		// A proxy can return an HTML page with status 200. Only an explicit null means signed out.
		if (typeof s?.setup_needed !== 'boolean' || (s.user !== null && typeof s.user?.id !== 'number'))
			throw new Error(t('err.offline'));
		this.setupNeeded = s.setup_needed;
		if (s.user) await this.signedIn(s.user);
		this.ready = true;
	}

	async signedIn(user: User) {
		this.user = user;
		ui.applyPrefs(user, user.lang);
		if (user.must_change_password) return; // nothing else until the start password is replaced
		this.expired = false;
		if (user.is_admin) updates.load();
		cache.start(user.is_admin);
	}

	async signOut() {
		await post('/api/auth/logout').catch(() => {});
		ui.closeAll();
		this.signedOut();
	}

	signedOut() {
		this.user = null;
		updates.state = null;
		users.list = [];
		cache.stop();
	}
}

export const app = new AppState();
