// English texts of the "manage" feature, same keys as manage.de.ts.
import type { manageDe } from './manage.de.ts';

type V = Record<string, string | number>;

export const manageEn: Record<keyof typeof manageDe, string | ((v: V) => string)> = {
};
