// Tests of the web core's worker protocol (worker.js), run by Node's test runner without a browser:
// `node --test native/fortuna-core/web/`. The Web Lock manager and the core's exports are stubbed.
import assert from 'node:assert/strict';
import { test } from 'node:test';

import { createHandler, holdCoreLock, listen } from './worker.js';

/** A stand-in for `navigator.locks`: grants `fortuna-core` once, to whoever asks first. */
function fakeLocks() {
  const requests = [];
  let held = false;
  return {
    requests,
    request(name, options, callback) {
      requests.push({ name, options });
      if (held) {
        return Promise.resolve(callback(null));
      }
      held = true;
      // A granted lock is held until the promise the callback returns settles.
      return Promise.resolve(callback({ name, mode: 'exclusive' }));
    },
  };
}

/** A core whose exports work, each replaced by the test as needed. */
function fakeCore(overrides = {}) {
  return {
    init: async () => {},
    installOpfs: async () => {},
    call: (symbol, request) => [200, `{"symbol":"${symbol}","request":${request}}`],
    ...overrides,
  };
}

test('given the lock is free when the worker starts then it is held and requests reach the core', async () => {
  const locks = fakeLocks();
  const handle = createHandler({ lock: () => holdCoreLock(locks), ...fakeCore() });

  const reply = await handle({ id: 1, symbol: 'fortuna_version', request: '{}' });

  assert.deepEqual(reply, { id: 1, status: 200, body: '{"symbol":"fortuna_version","request":{}}' });
  assert.deepEqual(locks.requests, [{ name: 'fortuna-core', options: { ifAvailable: true } }]);
});

test('given another tab holds the lock when a request arrives then it answers openElsewhere', async () => {
  const locks = fakeLocks();
  createHandler({ lock: () => holdCoreLock(locks), ...fakeCore() });
  let initialized = false;
  const second = createHandler({
    lock: () => holdCoreLock(locks),
    ...fakeCore({
      init: async () => {
        initialized = true;
      },
    }),
  });

  const first = await second({ id: 7, symbol: 'fortuna_version', request: '{}' });
  const again = await second({ id: 8, symbol: 'fortuna_health', request: '{}' });

  assert.equal(first.id, 7);
  assert.equal(first.error.kind, 'openElsewhere');
  assert.match(first.error.message, /another tab/);
  assert.equal(again.id, 8);
  assert.equal(again.error.kind, 'openElsewhere');
  assert.equal(initialized, false, 'a worker without the lock never starts the core');
});

test('given OPFS cannot be installed when a request arrives then it answers storageUnavailable with the error', async () => {
  let calls = 0;
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({
      installOpfs: async () => {
        throw new Error('NotAllowedError: OPFS is not available in private browsing');
      },
      call: () => {
        calls += 1;
        return [200, '{}'];
      },
    }),
  });

  const first = await handle({ id: 1, symbol: 'fortuna_initialize', request: '{}' });
  const second = await handle({ id: 2, symbol: 'fortuna_version', request: '{}' });

  assert.deepEqual(first, {
    id: 1,
    error: {
      kind: 'storageUnavailable',
      message: 'NotAllowedError: OPFS is not available in private browsing',
    },
  });
  assert.equal(second.error.kind, 'storageUnavailable');
  assert.equal(calls, 0, 'the core is never called without its storage');
});

test('given the core module cannot load when a request arrives then it answers crashed, and so does every later request', async () => {
  let calls = 0;
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({
      init: async () => {
        throw new TypeError('Failed to fetch dynamically imported module');
      },
      call: () => {
        calls += 1;
        return [200, '{}'];
      },
    }),
  });

  const reply = await handle({ id: 3, symbol: 'fortuna_version', request: '{}' });
  const second = await handle({ id: 4, symbol: 'fortuna_version', request: '{}' });

  // Not storageUnavailable: a network failure is not the browser refusing storage, and crashed makes the app start a
  // fresh worker, which loads the module again, on the next call.
  assert.deepEqual(reply.error, {
    kind: 'crashed',
    message: 'Failed to fetch dynamically imported module',
  });
  assert.equal(second.error.kind, 'crashed');
  assert.equal(calls, 0, 'a core that did not load is never called');
});

test('given the browser has no Web Locks when a request arrives then it answers storageUnavailable', async () => {
  const handle = createHandler({ lock: () => holdCoreLock(undefined), ...fakeCore() });

  const reply = await handle({ id: 6, symbol: 'fortuna_version', request: '{}' });

  assert.equal(reply.id, 6);
  assert.equal(reply.error.kind, 'storageUnavailable');
});

test('given the core traps when called then it answers crashed with the panic, and so does every later request', async (t) => {
  t.after(() => {
    delete globalThis.fortunaPanic;
  });
  let calls = 0;
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({
      call: (symbol) => {
        calls += 1;
        if (symbol === 'fortuna_api_transactions_post') {
          globalThis.fortunaPanic = 'panicked at src/lib.rs:1:1: smoke panic';
          throw new WebAssembly.RuntimeError('unreachable');
        }
        return [200, '{}'];
      },
    }),
  });

  const before = await handle({ id: 1, symbol: 'fortuna_version', request: '{}' });
  const trapped = await handle({ id: 2, symbol: 'fortuna_api_transactions_post', request: '{}' });
  const after = await handle({ id: 3, symbol: 'fortuna_version', request: '{}' });

  assert.deepEqual(before, { id: 1, status: 200, body: '{}' });
  assert.deepEqual(trapped, {
    id: 2,
    error: { kind: 'crashed', message: 'panicked at src/lib.rs:1:1: smoke panic' },
  });
  assert.deepEqual(after, {
    id: 3,
    error: { kind: 'crashed', message: 'panicked at src/lib.rs:1:1: smoke panic' },
  });
  assert.equal(calls, 2, 'a crashed core is never called again');
});

test('given the core traps without a panic message when called then it answers crashed with the trap', async () => {
  delete globalThis.fortunaPanic;
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({
      call: () => {
        throw new WebAssembly.RuntimeError('memory access out of bounds');
      },
    }),
  });

  const reply = await handle({ id: 4, symbol: 'fortuna_version', request: '{}' });

  assert.deepEqual(reply.error, { kind: 'crashed', message: 'memory access out of bounds' });
});

test('given a body with a large amount when the core answers then the body is passed on as the same string', async () => {
  const body = '{"data":{"amount":123456789012345.6789},"success":true}';
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({ call: () => [200, body] }),
  });

  const reply = await handle({ id: 5, symbol: 'fortuna_api_transactions_get', request: '{}' });

  assert.equal(reply.body, body);
});

test('given a request whose symbol or request is not a string when it arrives then only that request answers bad request', async () => {
  const calls = [];
  const handle = createHandler({
    lock: () => holdCoreLock(fakeLocks()),
    ...fakeCore({
      call: (symbol, request) => {
        calls.push(symbol);
        return [200, request];
      },
    }),
  });

  const noSymbol = await handle({ id: 1, request: '{}' });
  const objectRequest = await handle({ id: 2, symbol: 'fortuna_version', request: {} });
  const after = await handle({ id: 3, symbol: 'fortuna_version', request: '{}' });

  const badRequest = { kind: 'crashed', message: 'bad request' };
  assert.deepEqual(noSymbol, { id: 1, error: badRequest });
  assert.deepEqual(objectRequest, { id: 2, error: badRequest });
  assert.deepEqual(after, { id: 3, status: 200, body: '{}' }, 'a bad request does not stop the core');
  assert.deepEqual(calls, ['fortuna_version'], 'the core never sees a bad request');
});

test('given a message without data when it arrives then a bad request reply is posted', async () => {
  const handle = createHandler({ lock: () => holdCoreLock(fakeLocks()), ...fakeCore() });
  const posted = [];
  const onMessage = listen(handle, (reply) => posted.push(reply));

  await onMessage({ data: null });

  assert.deepEqual(posted, [{ id: undefined, error: { kind: 'crashed', message: 'bad request' } }]);
});

test('given the handler rejects when a message arrives then a crashed reply is still posted for its id', async () => {
  const posted = [];
  const onMessage = listen(
    async () => {
      throw new Error('handler failed');
    },
    (reply) => posted.push(reply),
  );

  await onMessage({ data: { id: 9, symbol: 'fortuna_version', request: '{}' } });

  assert.deepEqual(posted, [{ id: 9, error: { kind: 'crashed', message: 'handler failed' } }]);
});
