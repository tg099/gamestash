// German texts of the "steam" feature. Keys start with "steam.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const steamDe = {
	// 'steam.example': 'Beispiel',
} satisfies Record<string, string | ((v: V) => string)>;
