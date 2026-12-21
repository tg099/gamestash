// Run against the web UI with Playwright installed as in CONTRIBUTING.md (README screenshots).
// GS_URL=http://localhost:5173 node tests/session.mjs
// All API calls are intercepted. No account or running backend is needed.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';

const { chromium } = createRequire(resolve(process.env.GS_PLAYWRIGHT || 'web', 'package.json'))('playwright');
const browser = await chromium.launch({ executablePath: process.env.GS_CHROMIUM });
try {
	const page = await browser.newPage({ baseURL: process.env.GS_URL || 'http://localhost:5173', locale: 'en' });
	page.setDefaultTimeout(8000);
	const user = { id: 1, display_name: 'Sam', username: 'sam', is_admin: false, must_change_password: false };
	const state = { setup_needed: false, user };
	let loginVisits = 0;
	page.on('framenavigated', (frame) => {
		if (new URL(frame.url()).pathname === '/login') loginVisits++;
	});
	await page.route('**/api/**', (route) => route.fulfill({ status: 503 }));
	await page.route('**/api/auth/state', (route) => route.fulfill({ json: state }));

	await page.goto('/downloads');
	await page.locator('.side-me').waitFor();
	for (const fail of [
		(route) => route.abort('connectionreset'),
		(route) => route.fulfill({ status: 503 }),
		(route) => route.fulfill({ contentType: 'text/html', body: '<html>Proxy sign-in</html>' }),
		(route) => route.fulfill({ json: { setup_needed: false } })
	]) {
		await page.route('**/api/auth/state', fail, { times: 1 });
		await page.reload();
		await page.getByRole('button', { name: 'Try again' }).waitFor();
		await page.locator('.side-me').waitFor();
		assert.equal(new URL(page.url()).pathname, '/downloads');
		assert.equal(loginVisits, 0);
	}

	// Only the app's own unauthorized response ends an active session.
	for (const error of [null, 'unauthenticated']) {
		await page.route('**/api/cache/summary', (route) => route.fulfill({ status: 401, json: { error } }), { times: 1 });
		await page.reload();
		if (error) await page.waitForURL('**/login?**');
		else await page.locator('.side-me').waitFor();
	}
	assert.equal(loginVisits, 1);

	state.user = null;
	await page.goto('/downloads?from=test');
	await page.waitForURL('**/login?**');
	assert.equal(new URL(page.url()).searchParams.get('next'), '/downloads?from=test');
} finally {
	await browser.close();
}
