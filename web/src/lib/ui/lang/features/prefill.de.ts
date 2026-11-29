// German texts of the "prefill" feature. Keys start with "prefill.". en.ts of this feature must have the same keys.
type V = Record<string, string | number>;

export const prefillDe = {
	// 'prefill.example': 'Beispiel',
} satisfies Record<string, string | ((v: V) => string)>;
