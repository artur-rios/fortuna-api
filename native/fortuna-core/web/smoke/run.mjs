// The web core's browser smoke test: runs a build of the core (ci/native-web.sh build, with the `smoke-panic` feature)
// in Chromium, Firefox and WebKit through Playwright, the way the app runs it: a dedicated module worker holding the
// Web Lock `fortuna-core`, with the database in OPFS. ci/native-web.sh smoke runs it in Playwright's image:
//
//   node run.mjs <core-dir>      <core-dir> holds worker.js, fortuna_core.js and fortuna_core_bg.wasm
//
// It serves this directory at / and <core-dir> at /core/ over HTTP on localhost (a secure context, so OPFS and Web
// Locks are there), then runs four scenarios in each browser, in one profile per browser:
//   persist      initialize, create the local account, authenticate, create an account and 20 transactions; reload
//                the page, initialize and authenticate again: GET /api/transactions returns the 20, and the OPFS
//                root holds the pool's directory, .opfs-sahpool.
//   second tab   while page 1 holds the core, page 2's first request answers openElsewhere and page 1 still answers;
//                once page 1 is closed, a new worker on page 2 takes the core.
//   panic        fortuna_smoke_panic answers crashed with the panic's message, and so does the next request; a new
//                worker re-initializes and the 20 transactions are still there.
//   precision    a transaction of 123456789012345.6789 comes back in GET's body as those exact digits.
// Each scenario prints a PASS or FAIL line; the exit code is 1 when any failed. BROWSERS=chromium,firefox,webkit (the
// default) picks the browsers.
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';

import { chromium, firefox, webkit } from 'playwright';

const SECRET = 'correct-horse-battery-staple';
const DISPLAY_NAME = 'Local User';
const TRANSACTIONS = 20;
const PRECISE_AMOUNT = '123456789012345.6789';
const SCENARIO_TIMEOUT_MS = 180000;
// The OPFS pool's directory, which src/web.rs pins: it must never move without a data migration.
const POOL_DIRECTORY = '.opfs-sahpool';

const types = { chromium, firefox, webkit };
const mime = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.wasm': 'application/wasm',
};

if (process.argv.length !== 3) {
  console.error('usage: node run.mjs <core-dir>');
  process.exit(2);
}
const coreDir = path.resolve(process.argv[2]);
const pageDir = import.meta.dirname;
for (const file of ['worker.js', 'fortuna_core.js', 'fortuna_core_bg.wasm']) {
  if (!fs.existsSync(path.join(coreDir, file))) {
    console.error(`run.mjs: ${coreDir} has no ${file}: build it with ci/native-web.sh build`);
    process.exit(2);
  }
}
const browsers = (process.env.BROWSERS || 'chromium,firefox,webkit').split(',');

// ---- The page's server ----

function resolveFile(pathname) {
  const [root, rest] = pathname.startsWith('/core/') ? [coreDir, pathname.slice('/core/'.length)] : [pageDir, pathname];
  const file = path.resolve(root, `.${path.posix.sep}${rest}`);
  return file.startsWith(root + path.sep) ? file : null;
}

const server = http.createServer((request, response) => {
  const file = resolveFile(decodeURIComponent(new URL(request.url, 'http://localhost').pathname));
  if (file === null || !fs.existsSync(file) || !fs.statSync(file).isFile()) {
    response.writeHead(404).end();
    return;
  }
  response.writeHead(200, {
    'Content-Type': mime[path.extname(file)] ?? 'application/octet-stream',
    'Cache-Control': 'no-store',
  });
  fs.createReadStream(file).pipe(response);
});
await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
const url = `http://localhost:${server.address().port}/index.html`;

// ---- Talking to the page ----

function describe(reply) {
  return reply.error ? `error ${reply.error.kind}: ${reply.error.message}` : `${reply.status} ${reply.body.slice(0, 400)}`;
}

/** The reply's parsed body, when its status is `status`; else it throws, naming the request. */
function expectStatus(reply, status, what) {
  if (reply.status !== status) {
    throw new Error(`${what}: expected ${status}, got ${describe(reply)}`);
  }
  return JSON.parse(reply.body);
}

function expectError(reply, kind, what) {
  if (reply.error?.kind !== kind) {
    throw new Error(`${what}: expected error ${kind}, got ${describe(reply)}`);
  }
  return reply.error;
}

const call = (page, symbol, request) => page.evaluate(([s, r]) => window.smoke.call(s, r), [symbol, request]);
const start = (page) => page.evaluate(() => window.smoke.start());
const restart = (page) => page.evaluate(() => window.smoke.restart());

async function open(page) {
  await page.goto(url);
  await page.waitForFunction(() => window.smoke !== undefined);
}

/** Replaces the page's worker until one holds the core; returns how many it took. */
async function takeCore(page, what) {
  const { attempts, reply } = await restart(page);
  expectStatus(reply, 200, `${what}: fortuna_version`);
  return attempts;
}

async function initialize(page) {
  expectStatus(
    await call(page, 'fortuna_initialize', { databasePath: 'fortuna.db', localAuthEnabled: true, tokenLifetimeSeconds: 3600 }),
    200,
    'fortuna_initialize',
  );
}

async function authenticate(page) {
  const auth = expectStatus(
    await call(page, 'fortuna_api_local_accounts_authenticate_post', { body: { name: DISPLAY_NAME, secret: SECRET } }),
    200,
    'POST /api/local-accounts/authenticate',
  );
  return auth.data.token;
}

async function transactions(page, token) {
  const reply = await call(page, 'fortuna_api_transactions_get', { token, query: { PageNumber: 1, PageSize: 100 } });
  const body = expectStatus(reply, 200, 'GET /api/transactions');
  return { raw: reply.body, totalItems: body.data.totalItems, items: body.data.items };
}

function expectCount(listed, count, what) {
  if (listed.totalItems !== count || listed.items.length !== count) {
    throw new Error(`${what}: expected ${count} transactions, got totalItems ${listed.totalItems}, ${listed.items.length} items`);
  }
}

/**
 * Fails unless the OPFS root holds the pool's directory. Every browser's local data lives there (src/web.rs), so a
 * build that moved it would open an empty database for every existing user.
 */
async function expectPoolDirectory(page) {
  const found = await page.evaluate(async (directory) => {
    const root = await navigator.storage.getDirectory();
    try {
      await root.getDirectoryHandle(directory);
      return true;
    } catch {
      return false;
    }
  }, POOL_DIRECTORY);
  if (!found) throw new Error(`the OPFS root has no ${POOL_DIRECTORY} directory`);
}

// ---- The scenarios ----

const scenarios = [
  [
    'persist',
    async (state) => {
      const page = state.page1;
      await open(page);
      await takeCore(page, 'first start');
      await initialize(page);
      expectStatus(
        await call(page, 'fortuna_api_local_accounts_post', { body: { displayName: DISPLAY_NAME, secret: SECRET, storageMode: 1 } }),
        201,
        'POST /api/local-accounts',
      );
      let token = await authenticate(page);
      const account = expectStatus(
        await call(page, 'fortuna_api_accounts_post', {
          token,
          body: { name: 'Wallet', institution: null, accountType: 1, currencyCode: 'BRL', openingBalance: 0 },
        }),
        201,
        'POST /api/accounts',
      );
      state.accountId = account.data.id;
      const category = expectStatus(
        await call(page, 'fortuna_api_categories_post', { token, body: { name: 'Groceries', color: '#112233' } }),
        201,
        'POST /api/categories',
      );
      state.categoryId = category.data.id;
      for (let i = 0; i < TRANSACTIONS; i += 1) {
        expectStatus(
          await call(page, 'fortuna_api_transactions_post', {
            token,
            body: {
              financialAccountId: state.accountId,
              direction: 2,
              amount: 10 + i,
              description: `Purchase ${i}`,
              occurredOn: `2026-12-${String(1 + i).padStart(2, '0')}`,
              categoryId: state.categoryId,
            },
          }),
          201,
          `POST /api/transactions #${i + 1}`,
        );
      }

      await page.reload();
      await page.waitForFunction(() => window.smoke !== undefined);
      const attempts = await takeCore(page, 'after reload');
      await initialize(page);
      token = await authenticate(page);
      expectCount(await transactions(page, token), TRANSACTIONS, 'after reload');
      await expectPoolDirectory(page);
      state.token = token;
      return `${TRANSACTIONS} transactions after reload in OPFS ${POOL_DIRECTORY} (new worker took the core on attempt ${attempts})`;
    },
  ],
  [
    'second tab',
    async (state) => {
      const page2 = await state.context.newPage();
      state.page2 = page2;
      await open(page2);
      await start(page2);
      const refused = expectError(await call(page2, 'fortuna_version', '{}'), 'openElsewhere', 'page 2 first request');
      expectCount(await transactions(state.page1, state.token), TRANSACTIONS, 'page 1 while page 2 is open');
      await state.page1.close();
      const attempts = await takeCore(page2, 'page 2 after page 1 closed');
      await initialize(page2);
      state.token = await authenticate(page2);
      return `page 2: openElsewhere ("${refused.message}"), page 1: 200; after closing page 1, page 2's new worker: 200 (attempt ${attempts})`;
    },
  ],
  [
    'panic',
    async (state) => {
      const page = state.page2;
      const crashed = expectError(await call(page, 'fortuna_smoke_panic', '{}'), 'crashed', 'fortuna_smoke_panic');
      if (!crashed.message.includes('smoke panic')) {
        throw new Error(`fortuna_smoke_panic: the message does not name the panic: ${crashed.message}`);
      }
      expectError(await call(page, 'fortuna_version', '{}'), 'crashed', 'the request after the panic');
      const attempts = await takeCore(page, 'after the panic');
      await initialize(page);
      state.token = await authenticate(page);
      expectCount(await transactions(page, state.token), TRANSACTIONS, 'after the panic');
      return `crashed (${JSON.stringify(crashed.message)}), next request crashed too; new worker (attempt ${attempts}): ${TRANSACTIONS} transactions`;
    },
  ],
  [
    'precision',
    async (state) => {
      const page = state.page2;
      // Written by hand: JSON.stringify would round the amount to a double first.
      const request =
        `{"token":${JSON.stringify(state.token)},"body":{"financialAccountId":${JSON.stringify(state.accountId)},` +
        `"direction":1,"amount":${PRECISE_AMOUNT},"description":"Precise","occurredOn":"2026-12-19",` +
        `"categoryId":${JSON.stringify(state.categoryId)}}}`;
      expectStatus(await call(page, 'fortuna_api_transactions_post', request), 201, 'POST /api/transactions (precise)');
      const listed = await transactions(page, state.token);
      if (!listed.raw.includes(PRECISE_AMOUNT)) {
        throw new Error(`GET /api/transactions: the body does not contain ${PRECISE_AMOUNT}: ${listed.raw.slice(0, 400)}`);
      }
      const at = listed.raw.indexOf(PRECISE_AMOUNT);
      return `GET body has ...${listed.raw.slice(Math.max(0, at - 12), at + PRECISE_AMOUNT.length + 1)}...`;
    },
  ],
];

function withTimeout(promise, what) {
  let timer;
  const timeout = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error(`${what}: did not finish in ${SCENARIO_TIMEOUT_MS} ms`)), SCENARIO_TIMEOUT_MS);
  });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

// ---- Run ----

let failures = 0;
let passes = 0;
for (const name of browsers) {
  const type = types[name];
  if (type === undefined) {
    console.error(`run.mjs: unknown browser ${name}`);
    process.exit(2);
  }
  const launchOptions = { headless: true, args: name === 'chromium' ? ['--disable-dev-shm-usage'] : [] };
  let version = '?';
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), `fortuna-smoke-${name}-`));
  const log = [];
  let context;
  try {
    const probe = await type.launch(launchOptions);
    version = probe.version();
    await probe.close();
    context = await type.launchPersistentContext(profile, launchOptions);
    context.on('console', (message) => log.push(`${message.type()}: ${message.text()}`));
    context.on('weberror', (error) => log.push(`pageerror: ${error.error()}`));
    const state = { context, page1: context.pages()[0] ?? (await context.newPage()) };
    let failed = null;
    for (const [scenario, run] of scenarios) {
      const label = `${name} ${version}  ${scenario}`;
      if (failed !== null) {
        failures += 1;
        console.log(`SKIP ${label}: after the failure of ${failed}`);
        continue;
      }
      const started = Date.now();
      try {
        const detail = await withTimeout(run(state), scenario);
        passes += 1;
        console.log(`PASS ${label}: ${detail} [${Date.now() - started} ms]`);
      } catch (error) {
        failures += 1;
        failed = scenario;
        console.log(`FAIL ${label}: ${error.message}`);
      }
    }
    if (failed !== null && log.length > 0) {
      console.log(`  ${name} console (last 30 lines):`);
      for (const line of log.slice(-30)) {
        console.log(`    ${line}`);
      }
    }
  } catch (error) {
    failures += scenarios.length;
    console.log(`FAIL ${name} ${version}: the browser did not run: ${error.message}`);
  } finally {
    await context?.close().catch(() => {});
    fs.rmSync(profile, { recursive: true, force: true });
  }
}
server.close();
console.log(`smoke: ${passes} passed, ${failures} failed or skipped (${browsers.length} browsers x ${scenarios.length} scenarios)`);
process.exit(failures === 0 ? 0 : 1);
