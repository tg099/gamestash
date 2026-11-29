// German texts of the "manage" feature. Keys start with "manage.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const manageDe = {
	// 'manage.example': 'Beispiel',
} satisfies Record<string, string | ((v: V) => string)>;
