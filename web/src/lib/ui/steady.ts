// Text that changes every second (speeds, progress, time left) wraps onto one line, then two, then
// one again as its numbers grow and shrink, and everything below moves with it. `use:steady` lets
// such an element grow but not shrink back while its width stays the same; a new width starts over.
export function steady(node: HTMLElement) {
	let width = -1;
	let tallest = 0;
	const ro = new ResizeObserver(() => {
		const w = node.offsetWidth;
		if (w !== width) {
			width = w;
			tallest = 0;
			node.style.minHeight = '';
		}
		const h = node.offsetHeight;
		if (h > tallest) {
			tallest = h;
			node.style.minHeight = `${h}px`;
		}
	});
	ro.observe(node);
	return { destroy: () => ro.disconnect() };
}
