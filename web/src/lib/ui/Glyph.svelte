<script lang="ts" module>
	// Symbol-style glyphs on a 24px grid (shared with Crossfade, plus a few for games and storage).
	// Stroke weight follows the text weight they sit next to.
	const P = {
		home: 'M4 10.5 12 4l8 6.5V19a1 1 0 0 1-1 1h-4.5v-5.5h-5V20H5a1 1 0 0 1-1-1v-8.5Z',
		games: 'M7.5 8h9a4.5 4.5 0 0 1 4.5 4.5v2.3a2.7 2.7 0 0 1-4.9 1.6L15 15h-6l-1.1 1.4A2.7 2.7 0 0 1 3 14.8v-2.3A4.5 4.5 0 0 1 7.5 8ZM8 10.5v3M6.5 12h3M15.5 11.4h.01M17.3 13h.01',
		downloads: 'M12 3.8v10M8 10l4 4 4-4M5 15.5v2.7A1.8 1.8 0 0 0 6.8 20h10.4a1.8 1.8 0 0 0 1.8-1.8v-2.7',
		stash: 'M5 11.5v6a1.8 1.8 0 0 0 1.8 1.8h10.4a1.8 1.8 0 0 0 1.8-1.8v-6M5 11.5h14M12 4v9M9 10l3 3 3-3',
		disk: 'M5 5.5h14a1 1 0 0 1 1 1v11a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1v-11a1 1 0 0 1 1-1ZM4 13.5h16M16.5 16h.01',
		monitor: 'M5 4.5h14a1.5 1.5 0 0 1 1.5 1.5v9a1.5 1.5 0 0 1-1.5 1.5H5A1.5 1.5 0 0 1 3.5 15V6A1.5 1.5 0 0 1 5 4.5ZM9 20h6M12 16.5V20',
		globe: 'M12 20.5a8.5 8.5 0 1 0 0-17 8.5 8.5 0 0 0 0 17ZM3.5 12h17M12 3.5c2.3 2.3 3.4 5.2 3.4 8.5s-1.1 6.2-3.4 8.5c-2.3-2.3-3.4-5.2-3.4-8.5s1.1-6.2 3.4-8.5Z',
		search: 'M10.8 17.6a6.8 6.8 0 1 0 0-13.6 6.8 6.8 0 0 0 0 13.6ZM20 20l-4.4-4.4',
		plus: 'M12 5v14M5 12h14',
		play: 'M8 5.6v12.8a.8.8 0 0 0 1.2.7l10-6.4a.8.8 0 0 0 0-1.4l-10-6.4a.8.8 0 0 0-1.2.7Z',
		pause: 'M7 5h3.2v14H7zM13.8 5H17v14h-3.2z',
		check: 'm5.5 12.5 4.2 4.2L18.5 7.5',
		alert: 'M12 9v4.2M12 16.6v.1M10.3 4.6 3.4 17a2 2 0 0 0 1.7 3h13.8a2 2 0 0 0 1.7-3L13.7 4.6a2 2 0 0 0-3.4 0Z',
		bell: 'M6.5 16.5V11a5.5 5.5 0 0 1 11 0v5.5l1.5 2h-14l1.5-2ZM10.2 20.5a2 2 0 0 0 3.6 0',
		chevronLeft: 'M14.5 5 7.5 12l7 7',
		chevronRight: 'm9.5 5 7 7-7 7',
		chevronDown: 'm6 9.5 6 6 6-6',
		x: 'M6.5 6.5l11 11M17.5 6.5l-11 11',
		trash: 'M5 7h14M9.5 7V5h5v2M7 7l.8 11.2a1.2 1.2 0 0 0 1.2 1.1h6a1.2 1.2 0 0 0 1.2-1.1L17 7',
		refresh: 'M19 9.5A7.5 7.5 0 0 0 5.6 7.6M5 14.5a7.5 7.5 0 0 0 13.4 1.9M19 4.5v5h-5M5 19.5v-5h5',
		user: 'M12 12a3.8 3.8 0 1 0 0-7.6 3.8 3.8 0 0 0 0 7.6ZM5 20c.9-3.2 3.7-5 7-5s6.1 1.8 7 5',
		users: 'M9 11a3.2 3.2 0 1 0 0-6.4A3.2 3.2 0 0 0 9 11ZM3.5 19c.7-2.8 2.9-4.3 5.5-4.3s4.8 1.5 5.5 4.3M16 11.2a2.8 2.8 0 1 0-.6-5.5M17 14.8c1.8.4 3 1.7 3.5 3.7',
		sparkle: 'M12 3.5c.6 4.4 2.1 5.9 6.5 6.5-4.4.6-5.9 2.1-6.5 6.5-.6-4.4-2.1-5.9-6.5-6.5 4.4-.6 5.9-2.1 6.5-6.5ZM18.5 15.5c.3 1.9.9 2.5 2.8 2.8-1.9.3-2.5.9-2.8 2.8-.3-1.9-.9-2.5-2.8-2.8 1.9-.3 2.5-.9 2.8-2.8Z',
		external: 'M13.5 4.5h6v6M19.5 4.5 11 13M17 13.5V18a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 5 18V9a1.5 1.5 0 0 1 1.5-1.5H11',
		copy: 'M9 9V6.5A1.5 1.5 0 0 1 10.5 5h7A1.5 1.5 0 0 1 19 6.5v7a1.5 1.5 0 0 1-1.5 1.5H15M6.5 9h7A1.5 1.5 0 0 1 15 10.5v7a1.5 1.5 0 0 1-1.5 1.5h-7A1.5 1.5 0 0 1 5 17.5v-7A1.5 1.5 0 0 1 6.5 9Z',
		undo: 'M9 8.5 5 12.5l4 4M5 12.5h9.5a4.5 4.5 0 0 1 0 9H12',
		key: 'M14.5 13.5a4.5 4.5 0 1 0-4-2.4L4 17.6V20h2.5v-2h2v-2h2l1.5-1.5a4.5 4.5 0 0 0 2.5-1Z',
		logout: 'M10 4.5H6.5a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2H10M15 8l4 4-4 4M19 12H9.5',
		shield: 'M12 3.8 5 6.5v5.3c0 4.2 3 7.2 7 8.4 4-1.2 7-4.2 7-8.4V6.5l-7-2.7Z',
		bolt: 'M13 3 5 13.5h6l-1 7.5 8-10.5h-6l1-7.5Z',
		pulse: 'M3.5 12.5h3.8l2.2-5.5 4 11 2.4-5.5h4.6',
		more: 'M6 12h.01M12 12h.01M18 12h.01',
		clock: 'M12 20.5a8.5 8.5 0 1 0 0-17 8.5 8.5 0 0 0 0 17ZM12 7.5V12l3 2',
		arrowUp: 'M12 19V5.5M6.5 11 12 5.5l5.5 5.5',
		sliders: 'M5 7h9M18 7h1M5 17h1M10 17h9M16 5v4M8 15v4',
		grid: 'M5 5h5.5v5.5H5zM13.5 5H19v5.5h-5.5zM5 13.5h5.5V19H5zM13.5 13.5H19V19h-5.5z',
		list: 'M9 7h11M9 12h11M9 17h11M4.5 7h.01M4.5 12h.01M4.5 17h.01',
		grip: 'M5 8.5h14M5 12h14M5 15.5h14',
		link: 'M10.5 13.5a4 4 0 0 0 5.7 0l2.6-2.6a4 4 0 0 0-5.7-5.7l-1 1M13.5 10.5a4 4 0 0 0-5.7 0l-2.6 2.6a4 4 0 0 0 5.7 5.7l1-1'
	} as const;
	export type GlyphName = keyof typeof P;
	const FILLED = new Set<GlyphName>(['play', 'pause']);
</script>

<script lang="ts">
	let { name, size = 22, weight = 1.9 }: { name: GlyphName; size?: number; weight?: number } = $props();
</script>

<svg
	class="glyph"
	width={size}
	height={size}
	viewBox="0 0 24 24"
	fill="none"
	stroke="currentColor"
	stroke-width={name === 'more' ? weight * 1.6 : weight}
	stroke-linecap="round"
	stroke-linejoin="round"
	aria-hidden="true"
>
	<path d={P[name]} fill={FILLED.has(name) ? 'currentColor' : 'none'} stroke={FILLED.has(name) ? 'none' : 'currentColor'} />
</svg>

<style>
	.glyph {
		flex: none;
		display: block;
	}
</style>
