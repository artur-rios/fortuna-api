//! The web core's entry points (wasm32-unknown-unknown, through wasm-bindgen). The core is the
//! same as on every other platform; only the transport differs. A dedicated module worker
//! (web/worker.js) loads the module, installs the OPFS VFS once, then hands each request over as
//! its C ABI symbol and request JSON and gets the status and response JSON back, both unchanged.
//! The browser needs no threads and no cross-origin isolation for this.

use std::sync::Once;

use sqlite_wasm_vfs::sahpool::{OpfsSAHPoolCfg, OpfsSAHPoolCfgBuilder, install};
use wasm_bindgen::prelude::*;
use zeroize::Zeroizing;

use crate::dispatch_symbol;

/// Where every browser keeps its local data: the OPFS pool's directory (relative to the origin's
/// OPFS root) and the VFS name it registers. They are the values `sqlite-wasm-vfs` 0.3.1 defaults
/// to, written out so that a dependency bump cannot move them. They must never change without a
/// data migration: a pool opened anywhere else finds no database, so every user's data would
/// appear to be gone. The smoke test (web/smoke/run.mjs, persist) checks the directory.
const OPFS_POOL_DIRECTORY: &str = ".opfs-sahpool";
const OPFS_VFS_NAME: &str = "opfs-sahpool";
/// The pool's minimum slot count (the database and its journals), as 0.3.1's default. It never
/// shrinks a larger pool, so it moves no data.
const OPFS_POOL_INITIAL_CAPACITY: usize = 6;

/// The global the panic hook writes the panic message to. On this target a panic aborts, which
/// traps the instance: the worker answers that request, and every later one, `crashed`, with this
/// message.
const PANIC_GLOBAL: &str = "fortunaPanic";

/// Installs SQLite's OPFS SyncAccessHandle pool VFS (sahpool) as the default VFS, so the database
/// named at `fortuna_initialize` (`fortuna.db`) lives in the origin's private file system. Call it
/// once per worker, before `fortuna_initialize`. It fails where the browser refuses OPFS (private
/// browsing, storage turned off) or another worker holds the pool. It also installs the panic hook.
#[wasm_bindgen(js_name = installOpfs)]
pub async fn install_opfs() -> Result<(), JsError> {
    install_panic_hook();
    install::<sqlite_wasm_rs::WasmOsCallback>(&opfs_pool_config(), true)
        .await
        .map(|_| ())
        .map_err(|error| JsError::new(&error.to_string()))
}

/// The OPFS pool's configuration, every value explicit. Clearing on install stays off: it would
/// delete the user's database each time a worker starts.
fn opfs_pool_config() -> OpfsSAHPoolCfg {
    OpfsSAHPoolCfgBuilder::new()
        .vfs_name(OPFS_VFS_NAME)
        .directory(OPFS_POOL_DIRECTORY)
        .clear_on_init(false)
        .initial_capacity(OPFS_POOL_INITIAL_CAPACITY)
        .build()
}

/// Calls the export named `symbol` with `request_json` and returns `[status, responseJson]`. An
/// unknown symbol answers 404 (`UNKNOWN_SYMBOL`), as `dispatch_symbol` does. The request is taken
/// as an owned string and wiped once the export has read it: it can carry a password
/// (authenticate, NFR-33), and wasm-bindgen would otherwise free its copy in linear memory as it is.
#[wasm_bindgen]
pub fn call(symbol: &str, request_json: String) -> js_sys::Array {
    let request_json = Zeroizing::new(request_json);
    let (status, body) = dispatch_symbol(symbol, &request_json);
    let result = js_sys::Array::new();
    result.push(&JsValue::from(status));
    result.push(&JsValue::from(body));
    result
}

/// Stores each panic's message in `globalThis.fortunaPanic` before the abort traps the instance,
/// so the worker can report why the core stopped.
fn install_panic_hook() {
    static HOOK: Once = Once::new();
    HOOK.call_once(|| {
        std::panic::set_hook(Box::new(|info| {
            let _ = js_sys::Reflect::set(
                &js_sys::global(),
                &JsValue::from_str(PANIC_GLOBAL),
                &JsValue::from(info.to_string()),
            );
        }));
    });
}
