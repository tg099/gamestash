// English texts of the "extras" feature, same keys as extras.de.ts.
import type { extrasDe } from './extras.de.ts';

type V = Record<string, string | number>;

export const extrasEn: Record<keyof typeof extrasDe, string | ((v: V) => string)> = {
};
