// German texts of the "extras" feature. Keys start with "extras.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const extrasDe = {
	// 'extras.example': 'Beispiel',
} satisfies Record<string, string | ((v: V) => string)>;
