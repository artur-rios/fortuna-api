// The web core's dedicated module worker. It owns the core (fortuna_core.js and fortuna_core_bg.wasm, served beside
// it) and its OPFS database, and answers the app's requests one at a time:
//
//   request  {id: number, symbol: string, request: string}
//   reply    {id, status: number, body: string}             the core's answer; the body is never parsed here
//         or {id, error: {kind, message}}                   kind: openElsewhere | storageUnavailable | crashed
//
// A message that is not such a request (no data, or a symbol or request that is not a string) is answered
// `{id, error: {kind: "crashed", message: "bad request"}}`; the core is not called and goes on answering, so that reply
// needs no restart (unlike any other `crashed`).
//
// One tab at a time: the OPFS pool takes exclusive handles, so the worker holds the Web Lock `fortuna-core` for its
// whole life, and a worker that cannot get it answers every request `openElsewhere`. If the browser refuses OPFS (or has
// no Web Locks) every request answers `storageUnavailable`. If the core's module fails to load (a network failure,
// most often), or a trap in the core (a panic aborts on this target) leaves it in an unknown state, that request and
// every later one answer `crashed`; the app terminates this worker, which releases the lock and the handles, and
// starts another.

/** The Web Lock that keeps the core to one worker of the origin at a time. */
export const CORE_LOCK = 'fortuna-core';

const OPEN_ELSEWHERE = 'Fortuna is open in another tab.';

/** The answer to a message that is not `{id, symbol: string, request: string}`. */
const BAD_REQUEST = Object.freeze({ kind: 'crashed', message: 'bad request' });

/**
 * Asks `locks` (a LockManager: `navigator.locks`) for the core's lock without waiting, and holds it until the worker
 * ends. Resolves true when it was granted, false when another worker holds it.
 */
export function holdCoreLock(locks) {
  return new Promise((resolve, reject) => {
    locks
      .request(CORE_LOCK, { ifAvailable: true }, (lock) => {
        resolve(lock !== null);
        // Held until the promise settles, which it never does: the lock goes when the worker is terminated.
        return lock === null ? undefined : new Promise(() => {});
      })
      .catch(reject);
  });
}

/**
 * Creates the worker's request handler. `lock()` resolves whether the core's lock was granted; `init()` loads the
 * core's module, `installOpfs()` installs its storage, and `call(symbol, request)` returns `[status, body]`. The
 * handler takes a request and resolves its reply; it never rejects, so every request gets one. A browser without Web
 * Locks (`lock()` throws) cannot keep the database to one tab, and is answered like one without OPFS. A module that
 * fails to load (`init()` throws) is answered `crashed`, so that the app retries with a new worker.
 */
export function createHandler({ lock, init, installOpfs, call }) {
  const ready = (async () => {
    try {
      if (!(await lock())) {
        return { kind: 'openElsewhere', message: OPEN_ELSEWHERE };
      }
    } catch (error) {
      return { kind: 'storageUnavailable', message: messageOf(error) };
    }
    try {
      await init();
    } catch (error) {
      // Not the browser's storage: a network failure, most often. `crashed` has the app start a new worker, which
      // loads the module again, on the next call.
      return { kind: 'crashed', message: messageOf(error) };
    }
    try {
      await installOpfs();
    } catch (error) {
      return { kind: 'storageUnavailable', message: messageOf(error) };
    }
    return null;
  })();
  let crashed = null;

  return async function handle({ id, symbol, request }) {
    const problem = (await ready) ?? crashed;
    if (problem !== null) {
      return { id, error: problem };
    }
    // A request that breaks the protocol never reaches the core, and leaves it running.
    if (typeof symbol !== 'string' || typeof request !== 'string') {
      return { id, error: BAD_REQUEST };
    }
    try {
      const [status, body] = call(symbol, request);
      return { id, status, body };
    } catch (error) {
      // A RuntimeError is a trap; anything else thrown out of the core leaves it just as unknown.
      crashed = { kind: 'crashed', message: globalThis.fortunaPanic ?? messageOf(error) };
      return { id, error: crashed };
    }
  };
}

/**
 * The worker's `message` listener: hands `event.data` to `handle` and posts its reply. A message without data is
 * answered bad request, and a handler that rejects still answers `crashed` for that id, so no request waits forever.
 */
export function listen(handle, post) {
  return async (event) => {
    const message = event.data ?? {};
    let reply;
    try {
      reply = await handle(message);
    } catch (error) {
      reply = { id: message.id, error: { kind: 'crashed', message: messageOf(error) } };
    }
    post(reply);
  };
}

function messageOf(error) {
  return error instanceof Error ? error.message : String(error);
}

// Started only in a worker; the tests import the functions above without a browser.
if (typeof WorkerGlobalScope !== 'undefined' && globalThis instanceof WorkerGlobalScope) {
  let core;
  const handle = createHandler({
    lock: () => holdCoreLock(navigator.locks),
    init: async () => {
      core = await import('./fortuna_core.js');
      await core.default();
    },
    installOpfs: () => core.installOpfs(),
    call: (symbol, request) => core.call(symbol, request),
  });
  globalThis.onmessage = listen(handle, (reply) => globalThis.postMessage(reply));
}
