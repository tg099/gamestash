import type { LangPref } from './ui/i18n.svelte.ts';
import type { Accent, Look, Theme } from './ui/ui.svelte.ts';

/** the signed-in user */
export interface User {
	id: number;
	username: string;
	display_name: string;
	is_admin: boolean;
	must_change_password: boolean;
	theme: Theme;
	accent: Accent;
	look: Look;
	lang: LangPref;
}

/** a user as admins see them in the list */
export interface ManagedUser {
	id: number;
	username: string;
	display_name: string;
	is_admin: boolean;
	must_change_password: boolean;
	created_at: number;
	last_seen_at: number | null;
}
