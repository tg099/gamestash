// German texts of the "import" feature. Keys start with "import.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const importDe = {
	// 'import.example': 'Beispiel',
} satisfies Record<string, string | ((v: V) => string)>;
