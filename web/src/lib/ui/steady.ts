// Text that changes every second (speeds, progress, time left) wraps onto one line, then two, then
// one again as its numbers grow and shrink, and everything below moves with it. `use:steady` lets
// such an element grow but not shrink back while its width and its wording stay the same: a new
// width, or other words around the numbers ("Lädt mit …" → "Pausiert"), start over.
// the words of five letters or more: numbers and units (KB/s → MB/s, Min. → Std.) don't count
const wording = (node: HTMLElement) => ((node.textContent ?? '').match(/\p{L}{5,}/gu) ?? []).join(' ');

export function steady(node: HTMLElement) {
	let width = -1;
	let words = wording(node);
	let tallest = 0;
	let raf = 0;
	let nextMin: string | null = null;
	const schedule = (value: string) => {
		nextMin = value;
		if (raf) return;
		raf = requestAnimationFrame(() => {
			raf = 0;
			if (nextMin !== null) {
				node.style.minHeight = nextMin;
				nextMin = null;
			}
		});
	};
	const reset = () => {
		tallest = 0;
		schedule('');
	};
	const ro = new ResizeObserver(() => {
		const w = node.offsetWidth;
		if (w !== width) {
			width = w;
			reset();
			return;
		}
		const h = node.offsetHeight;
		if (h > tallest) {
			tallest = h;
			schedule(`${h}px`);
		}
	});
	const mo = new MutationObserver(() => {
		const next = wording(node);
		if (next === words) return;
		words = next;
		reset();
	});
	ro.observe(node);
	mo.observe(node, { characterData: true, childList: true, subtree: true });
	return {
		destroy: () => {
			if (raf) cancelAnimationFrame(raf);
			ro.disconnect();
			mo.disconnect();
		}
	};
}
