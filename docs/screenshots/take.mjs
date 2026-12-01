#!/usr/bin/env node
// Takes the screenshots for the README from a running development setup (see CONTRIBUTING.md).
//
// It signs in by adding a short-lived session to the local database, opens each page in Chromium
// through Playwright, and removes the session again at the end. Every API answer is rewritten before
// the page sees it: names of people, Steam/Epic accounts and devices become neutral ones ("Alex" …),
// secrets are masked and the cache path becomes /cache. Nothing is written to the server: requests
// other than GET are blocked.
//
//   node docs/screenshots/take.mjs
//
// Environment (all optional):
//   GS_URL        the web UI, default http://localhost:5173 (npm run dev) — http://localhost:8080 works too
//   GS_DB         the database, default data/gamestash.db in the repository
//   GS_USER_ID    whose session to use, default the first admin
//   GS_OUT        output folder, default docs/screenshots
//   GS_LANGS      UI languages, default "en,de"
//   GS_SCHEMES    colour schemes, default "light,dark"
//   GS_ONLY       only these shots, e.g. "overview,phone"; also the way to get the extra ones
//                 ("downloads,themes"), which the README doesn't use
//   GS_SCALE      device scale factor, default 1.5 on the desktop and 2 on the phone
//   GS_SETTLE     milliseconds to wait after a page loaded, default 2500
//   GS_PLAYWRIGHT a folder where the playwright package is installed (default: web/ or the current folder)
//   GS_CHROMIUM   path to a Chromium/Chrome binary (default: the one Playwright installed)
//   GS_REDACT     extra words to replace, comma separated (e.g. a hostname that appears in the UI)

import { execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const env = process.env;
const BASE = (env.GS_URL || 'http://localhost:5173').replace(/\/$/, '');
const DB_FILE = path.resolve(env.GS_DB || path.join(ROOT, 'data', 'gamestash.db'));
const OUT = path.resolve(env.GS_OUT || path.join(ROOT, 'docs', 'screenshots'));
const LANGS = list(env.GS_LANGS, ['en', 'de']);
const SCHEMES = list(env.GS_SCHEMES, ['light', 'dark']);
const ONLY = list(env.GS_ONLY, []);
const SCALE = Number(env.GS_SCALE) || 0;
const SETTLE = Number(env.GS_SETTLE || 2500);

/** What to photograph. `phone`: a phone-sized viewport with touch. `extra`: only when named in GS_ONLY. */
const SHOTS = [
	{ name: 'overview', path: '/' },
	{ name: 'games', path: '/games' },
	{ name: 'settings', path: '/settings/internet' },
	{ name: 'phone', path: '/', phone: true },
	{ name: 'downloads', path: '/downloads', extra: true },
	{ name: 'themes', path: '/settings/themes', extra: true }
].filter((s) => (ONLY.length === 0 ? !s.extra : ONLY.includes(s.name)));

const DESKTOP = { viewport: { width: 1440, height: 900 } };
const PHONE = { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true };

/** Neutral names that replace real ones, in order of appearance. */
const PEOPLE = ['Alex', 'Sam', 'Robin', 'Kim', 'Jules', 'Charlie', 'Noah', 'Mia'];
const TAGS = ['nightowl', 'pixelfox', 'lagless', 'quickscope', 'bunnyhop', 'respawn', 'gg_wp', 'afk'];
const DEVICES = ['Desktop PC', 'Laptop', 'Living room PC', 'Steam Deck', 'Office PC', 'Kids PC', 'Mini PC', 'Workstation'];

function list(value, fallback) {
	const items = (value || '').split(',').map((s) => s.trim()).filter(Boolean);
	return items.length ? items : fallback;
}

// ---------------------------------------------------------------- database (node:sqlite, else the sqlite3 CLI)

async function openDb(file) {
	try {
		const { DatabaseSync } = await import('node:sqlite');
		const db = new DatabaseSync(file);
		db.exec('PRAGMA busy_timeout = 5000');
		return {
			all: (sql, ...p) => db.prepare(sql).all(...p),
			run: (sql, ...p) => void db.prepare(sql).run(...p),
			close: () => db.close()
		};
	} catch (e) {
		if (e?.code !== 'ERR_UNKNOWN_BUILTIN_MODULE' && e?.code !== 'ERR_MODULE_NOT_FOUND') throw e;
		const bind = (sql, p) => {
			let i = 0;
			return sql.replace(/\?/g, () => {
				const v = p[i++];
				return typeof v === 'number' ? String(v) : `'${String(v).replaceAll("'", "''")}'`;
			});
		};
		const exec = (sql) => execFileSync('sqlite3', ['-json', '-cmd', '.timeout 5000', file, sql], { encoding: 'utf8' }).trim();
		return {
			all: (sql, ...p) => {
				const out = exec(bind(sql, p));
				return out ? JSON.parse(out) : [];
			},
			run: (sql, ...p) => void exec(bind(sql, p)),
			close: () => {}
		};
	}
}

/** Rows of a table that may not exist in this version of the schema. */
function rows(db, sql) {
	try {
		return db.all(sql);
	} catch {
		return [];
	}
}

// ---------------------------------------------------------------- what gets replaced

/**
 * Pairs of [word, replacement] for everything personal the UI could show: people, linked accounts,
 * device names, the operating system user (paths). Longest first, so "Alex's PC" isn't half replaced.
 */
function collectRedactions(db) {
	const pairs = new Map();
	const add = (value, fake) => {
		const v = value == null ? '' : String(value).trim();
		if (v.length >= 3 && !pairs.has(v.toLowerCase())) pairs.set(v.toLowerCase(), [v, fake]);
	};
	rows(db, 'SELECT username, display_name FROM users ORDER BY id').forEach((u, i) => {
		const name = PEOPLE[i % PEOPLE.length];
		add(u.display_name, name);
		add(u.username, name.toLowerCase());
	});
	rows(db, 'SELECT steam_id, account_name, persona_name FROM steam_accounts ORDER BY id').forEach((a, i) => {
		add(a.persona_name, TAGS[i % TAGS.length]);
		add(a.account_name, `${TAGS[i % TAGS.length]}_${i + 1}`);
		add(a.steam_id, String(76561190000000000n + BigInt(i + 1)));
	});
	rows(db, 'SELECT account_id, display_name FROM epic_accounts ORDER BY id').forEach((a, i) => {
		add(a.display_name, TAGS[(i + 3) % TAGS.length]);
		add(a.account_id, `0000000000000000000000000000000${i + 1}`.slice(-32));
	});
	rows(db, 'SELECT name FROM manage_devices WHERE name IS NOT NULL ORDER BY first_seen').forEach((d, i) =>
		add(d.name, DEVICES[i % DEVICES.length])
	);
	add(os.userInfo().username, 'alex');
	add(os.hostname().replace(/\.local$/, ''), 'homeserver');
	for (const word of list(env.GS_REDACT, [])) add(word, '•••');
	return [...pairs.values()].sort((a, b) => b[0].length - a[0].length);
}

const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const SECRET_KEY = /token|secret|password|webhook|api_?key|chat_?id|topic/i;

function redactor(pairs) {
	const rules = pairs.map(([word, fake]) => [new RegExp(escape(word), 'gi'), fake]);
	const text = (s) => rules.reduce((acc, [re, fake]) => acc.replace(re, fake), s);
	const walk = (value, key = '') => {
		if (typeof value === 'string') {
			if (value && SECRET_KEY.test(key)) return '••••••••';
			if (key === 'cache_dir' || key === 'import_dir') return value ? (key === 'cache_dir' ? '/cache' : '/lancache') : value;
			return text(value);
		}
		if (Array.isArray(value)) return value.map((v) => walk(v, key));
		if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, walk(v, k)]));
		return value;
	};
	return { text, walk };
}

// ---------------------------------------------------------------- Playwright

async function loadPlaywright() {
	const bases = [env.GS_PLAYWRIGHT, path.join(ROOT, 'web'), process.cwd()].filter(Boolean);
	for (const base of bases) {
		try {
			return createRequire(path.join(path.resolve(base), 'package.json'))('playwright');
		} catch {
			// next place
		}
	}
	try {
		return await import('playwright');
	} catch {
		console.error(
			'Playwright is not installed. In web/: npm install --no-save playwright && npx playwright install chromium\n' +
				'(or point GS_PLAYWRIGHT at a folder where it is installed)'
		);
		process.exit(1);
	}
}

/** In the page: the live view comes over server-sent events, which can't be rewritten in transit. */
function patchEventSource(rules) {
	const compiled = rules.map(([source, fake]) => [new RegExp(source, 'gi'), fake]);
	const text = (s) => (typeof s === 'string' ? compiled.reduce((acc, [re, fake]) => acc.replace(re, fake), s) : s);
	const wrap = (e) => new MessageEvent(e.type, { data: text(e.data), lastEventId: e.lastEventId, origin: e.origin });
	const Native = window.EventSource;
	if (!Native) return;
	class Redacted extends Native {
		#handler = null;
		#wrapped = null;
		addEventListener(type, fn, opts) {
			if (typeof fn !== 'function') return super.addEventListener(type, fn, opts);
			const w = (e) => fn.call(this, e instanceof MessageEvent ? wrap(e) : e);
			return super.addEventListener(type, w, opts);
		}
		get onmessage() {
			return this.#handler;
		}
		set onmessage(fn) {
			if (this.#wrapped) super.removeEventListener('message', this.#wrapped);
			this.#handler = fn;
			this.#wrapped = typeof fn === 'function' ? (e) => fn.call(this, wrap(e)) : null;
			if (this.#wrapped) super.addEventListener('message', this.#wrapped);
		}
	}
	window.EventSource = Redacted;
}

// ---------------------------------------------------------------- run

const db = await openDb(DB_FILE);
const userId = Number(env.GS_USER_ID) || rows(db, 'SELECT id FROM users WHERE is_admin = 1 ORDER BY id LIMIT 1')[0]?.id;
if (!userId) {
	console.error(`No admin account in ${DB_FILE}. Start the app once and create one.`);
	process.exit(1);
}
const pairs = collectRedactions(db);
const { text, walk } = redactor(pairs);

const token = randomBytes(32).toString('base64url');
const hash = createHash('sha256').update(token).digest('hex');
const now = Math.floor(Date.now() / 1000);
db.run('INSERT INTO sessions (token_hash, user_id, created_at, last_seen_at, expires_at) VALUES (?, ?, ?, ?, ?)', hash, userId, now, now, now + 3600);
let cleaned = false;
const cleanup = () => {
	if (cleaned) return;
	cleaned = true;
	try {
		db.run('DELETE FROM sessions WHERE token_hash = ?', hash);
		db.close();
	} catch (e) {
		console.error(`Couldn't remove the temporary session (token_hash ${hash}): ${e.message}`);
	}
};
process.on('SIGINT', () => {
	cleanup();
	process.exit(130);
});

try {
	const res = await fetch(`${BASE}/api/auth/state`, { headers: { cookie: `gs_session=${token}` } });
	if (!(await res.json()).user) throw new Error(`the server at ${BASE} didn't accept the session. Is GS_DB (${DB_FILE}) its database?`);
} catch (e) {
	cleanup();
	console.error(`Can't sign in: ${e.message}`);
	process.exit(1);
}

const { chromium } = await loadPlaywright();
const browser = await chromium.launch(env.GS_CHROMIUM ? { executablePath: env.GS_CHROMIUM } : {});
const blocked = new Set();
const failed = [];
let written = 0;

try {
	for (const lang of LANGS) {
		for (const scheme of SCHEMES) {
			for (const device of [false, true]) {
				const shots = SHOTS.filter((s) => !!s.phone === device);
				if (shots.length === 0) continue;
				const context = await browser.newContext({
					...(device ? PHONE : DESKTOP),
					deviceScaleFactor: SCALE || (device ? 2 : 1.5),
					colorScheme: scheme,
					reducedMotion: 'reduce',
					locale: lang === 'de' ? 'de-DE' : 'en-US',
					timezoneId: 'Europe/Berlin'
				});
				const url = new URL(BASE);
				await context.addCookies([{ name: 'gs_session', value: token, domain: url.hostname, path: '/', httpOnly: true, sameSite: 'Lax' }]);
				await context.addInitScript(patchEventSource, pairs.map(([word, fake]) => [escape(word), fake]));
				await context.route(
					(u) => u.pathname.startsWith('/api/'),
					async (route) => {
						const req = route.request();
						const p = new URL(req.url()).pathname;
						if (req.method() !== 'GET' && req.method() !== 'HEAD') {
							blocked.add(`${req.method()} ${p}`);
							return route.fulfill({ status: 403, contentType: 'application/json', body: '{"error":"forbidden"}' });
						}
						if (p === '/api/cache/live') return route.continue();
						const res = await route.fetch();
						const type = res.headers()['content-type'] || '';
						if (!type.includes('json')) return route.fulfill({ response: res, body: text(await res.text()) });
						let body = walk(await res.json());
						// the UI's own settings would otherwise show the owner's theme and language
						if (p === '/api/auth/state' && body.user) {
							body = { ...body, user: { ...body.user, lang, theme: 'system', look: 'standard', accent: '' } };
						}
						return route.fulfill({ response: res, json: body });
					}
				);
				const page = await context.newPage();
				for (const shot of shots) {
					const file = path.join(OUT, lang, `${shot.name}-${scheme}.png`);
					mkdirSync(path.dirname(file), { recursive: true });
					// a dev server that is rebuilding or restarting gets a second chance
					for (let attempt = 1; ; attempt++) {
						try {
							await page.goto(BASE + shot.path, { waitUntil: 'load', timeout: 90_000 });
							await page.waitForSelector('main', { timeout: 30_000 });
							await page.evaluate(() => document.fonts.ready);
							await page.waitForTimeout(SETTLE);
							await page.screenshot({ path: file });
							written++;
							console.log(path.relative(ROOT, file));
							break;
						} catch (e) {
							if (attempt < 2) continue;
							const debug = file.replace(/\.png$/, '.failed.png');
							await page.screenshot({ path: debug }).catch(() => {});
							failed.push(`${path.relative(ROOT, file)}: ${e.message.split('\n')[0]} (see ${path.basename(debug)})`);
							console.error(`FAILED ${path.relative(ROOT, file)}`);
							break;
						}
					}
				}
				await context.close();
			}
		}
	}
} finally {
	await browser.close();
	cleanup();
}

if (blocked.size) console.log(`Blocked (read-only run): ${[...blocked].join(', ')}`);
console.log(`${written} screenshots in ${path.relative(ROOT, OUT) || '.'}`);
if (failed.length) {
	console.error(`${failed.length} failed:\n  ${failed.join('\n  ')}`);
	process.exitCode = 1;
}
