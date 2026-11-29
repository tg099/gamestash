// English texts of the "prefill" feature, same keys as prefill.de.ts.
import type { prefillDe } from './prefill.de.ts';

type V = Record<string, string | number>;

export const prefillEn: Record<keyof typeof prefillDe, string | ((v: V) => string)> = {
};
