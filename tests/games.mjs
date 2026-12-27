// Run like session.mjs against the web UI. The library and all API responses are local fixtures.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';

const { chromium } = createRequire(resolve(process.env.GS_PLAYWRIGHT || 'web', 'package.json'))('playwright');
const browser = await chromium.launch({ executablePath: process.env.GS_CHROMIUM });
try {
	const size = 13_600_000_000;
	const games = [
		{ name: 'Almost', cached: size - 1_200_000, follow: true },
		{ name: 'Full', cached: size, follow: false },
		{ name: 'Waiting', cached: 0, follow: true },
		{ name: 'Empty', cached: 0, follow: false }
	].map((game, i) => ({ ...game, id: String(i + 1), app_id: i + 1, size, complete: game.cached === size, exact: true, owners: [] }));
	const page = await browser.newPage({ baseURL: process.env.GS_URL || 'http://localhost:5173', locale: 'de' });
	page.setDefaultTimeout(5000);
	const errors = [];
	page.on('pageerror', (e) => errors.push(e.message));
	const user = { id: 1, display_name: 'Sam', username: 'sam', is_admin: false, must_change_password: false };
	await page.route('**/api/**', (route) => route.fulfill({ status: 503 }));
	await page.route('**/api/auth/state', (route) => route.fulfill({ json: { setup_needed: false, user } }));
	await page.route('**/api/steam/games', (route) => route.fulfill({ json: { games, accounts: 1, connected: 1 } }));
	await page.route('**/api/steam/games/1', (route) => route.fulfill({ json: {
		game: games[0], settings: { branch: 'public' }, depots: [], requests: [], languages: [], branches: [], dlcs: []
	} }));
	await page.route('**/api/platforms/riot/games', (route) => route.fulfill({ json: { games } }));
	await page.goto('/games');
	const chip = (name) => page.getByRole('radio', { name, exact: true });
	const names = () => page.locator('.card > .name').allTextContents();
	await chip('Alle 4').waitFor();
	await page.getByRole('button', { name: 'Almost, Es fehlen 1,2 MB' }).click();
	await page.getByText('Es fehlen 1,2 MB von 13,6 GB', { exact: true }).waitFor();
	await page.reload();
	for (const width of [1280, 390]) {
		await page.setViewportSize({ width, height: 900 });
		if (width === 390) await chip('Riot').click();
		await chip('Nicht im Cache 2').click();
		assert.deepEqual(await names(), ['Waiting', 'Empty']);
		await chip('Nicht aktuell gehalten 2').click();
		assert.deepEqual(await names(), ['Full', 'Empty']);
		const search = page.getByRole('searchbox');
		await search.fill('emP');
		assert.deepEqual(await names(), ['Empty']);
		await search.clear();
		await chip('Im Cache 2').click();
		assert.deepEqual(await names(), ['Almost', 'Full']);
		await chip('Aktuell gehalten 2').click();
		assert.deepEqual(await names(), ['Almost', 'Waiting']);
		assert.ok(await page.locator('.chips').evaluate((el) => el.scrollWidth <= el.clientWidth));
		if (width === 1280) {
			await chip('Als Liste').click();
			await chip('Nicht im Cache 2').click();
			assert.deepEqual(await page.locator('.rows .strong').allTextContents(), ['Waiting', 'Empty']);
			await chip('Als Raster').click();
		}
	}
	assert.deepEqual(errors, []);
} finally {
	await browser.close();
}
