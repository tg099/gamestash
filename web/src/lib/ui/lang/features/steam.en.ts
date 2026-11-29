// English texts of the "steam" feature, same keys as steam.de.ts.
import type { steamDe } from './steam.de.ts';

type V = Record<string, string | number>;

export const steamEn: Record<keyof typeof steamDe, string | ((v: V) => string)> = {
};
