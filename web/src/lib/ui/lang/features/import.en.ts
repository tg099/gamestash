// English texts of the "import" feature, same keys as import.de.ts.
import type { importDe } from './import.de.ts';

type V = Record<string, string | number>;

export const importEn: Record<keyof typeof importDe, string | ((v: V) => string)> = {
};
