use std::env;
use std::fs;
use std::path::PathBuf;

fn main() {
    let crate_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").expect("manifest directory"));
    let contract = crate_dir.join("../../docs/openapi/fortuna.json");
    let operations = read_operations(&contract);
    let generated = generate_rust(&operations);
    fs::write(
        PathBuf::from(env::var("OUT_DIR").expect("output directory"))
            .join("generated_operations.rs"),
        generated,
    )
    .expect("write generated native operations");
    fs::write(
        PathBuf::from(env::var("OUT_DIR").expect("output directory")).join("web_dispatch.rs"),
        generate_dispatch(&operations),
    )
    .expect("write generated symbol dispatch");

    let config = cbindgen::Config::from_file(crate_dir.join("cbindgen.toml"))
        .expect("valid cbindgen configuration");
    let header = crate_dir.join("include/fortuna_core.h");

    let bindings = cbindgen::Builder::new()
        .with_crate(&crate_dir)
        .with_config(config)
        .generate()
        .expect("generate Fortuna C header");
    let mut generated_header = Vec::new();
    bindings.write(&mut generated_header);
    let contents = append_operation_declarations(
        String::from_utf8(generated_header).expect("UTF-8 generated header"),
        &operations,
    );
    // Only touch the header when its content changes. The header is also watched below, so an
    // unconditional write would leave it newer than this run and rerun the script on every build.
    if fs::read_to_string(&header).ok().as_deref() != Some(contents.as_str()) {
        fs::write(&header, contents).expect("write generated Fortuna C header");
    }

    // cbindgen parses the whole crate, so any source file can change the header.
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=src");
    println!("cargo:rerun-if-changed=cbindgen.toml");
    println!("cargo:rerun-if-changed={}", contract.display());
    // Regenerate when the checked-in header is edited by hand or deleted.
    println!("cargo:rerun-if-changed={}", header.display());

    single_connection_mode();
}

/// Sets `cfg(single_connection)`, the one place that condition is written:
/// `any(feature = "single-connection", all(target_family = "wasm", target_os = "unknown"))`.
/// The web core's OPFS VFS allows one connection per database and the browser has no threads,
/// so in this mode the store keeps one connection and lends it out, and jobs run inline. The
/// feature turns the mode on in a native build, whose tests then prove no path opens a second
/// connection.
fn single_connection_mode() {
    println!("cargo:rustc-check-cfg=cfg(single_connection)");
    let feature = env::var_os("CARGO_FEATURE_SINGLE_CONNECTION").is_some();
    let wasm = env::var("CARGO_CFG_TARGET_FAMILY")
        .is_ok_and(|families| families.split(',').any(|family| family == "wasm"));
    let unknown_os = env::var("CARGO_CFG_TARGET_OS").is_ok_and(|os| os == "unknown");
    if feature || (wasm && unknown_os) {
        println!("cargo:rustc-cfg=single_connection");
    }
}

#[derive(Debug)]
struct Operation {
    symbol: String,
    method: String,
    path: String,
    area: String,
    long_running: bool,
    response_schema: String,
    /// Why the native core exports this route but does not implement it. Such an export keeps
    /// the C ABI stable, answers `FORTUNA_STATUS_NOT_IMPLEMENTED` and is not reported as an
    /// available capability.
    not_implemented: Option<&'static str>,
}

fn read_operations(contract: &PathBuf) -> Vec<Operation> {
    let document: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(contract).expect("read checked-in OpenAPI contract"),
    )
    .expect("parse checked-in OpenAPI contract");
    let mut operations = Vec::new();
    let paths = document["paths"].as_object().expect("OpenAPI paths object");
    for (path, path_item) in paths {
        let methods = path_item.as_object().expect("OpenAPI path item");
        for method in ["get", "post", "put", "patch", "delete"] {
            let Some(operation) = methods.get(method) else {
                continue;
            };
            if exclusion_reason(method, path).is_some() {
                continue;
            }
            let area = operation["tags"]
                .as_array()
                .and_then(|tags| tags.first())
                .and_then(serde_json::Value::as_str)
                .unwrap_or("Other")
                .to_owned();
            let response_schema = operation["responses"]
                .as_object()
                .and_then(|responses| {
                    responses
                        .iter()
                        .filter(|(status, _)| status.starts_with('2'))
                        .find_map(|(_, response)| {
                            response["content"]
                                .as_object()
                                .and_then(|content| content.values().next())
                                .and_then(|media| media["schema"]["$ref"].as_str())
                        })
                })
                .and_then(|reference| reference.rsplit('/').next())
                .unwrap_or("")
                .to_owned();
            operations.push(Operation {
                symbol: symbol(method, path),
                method: method.to_ascii_uppercase(),
                path: path.to_owned(),
                area,
                long_running: matches!(
                    path.as_str(),
                    "/api/imports/excel"
                        | "/api/imports/pdf"
                        | "/api/exports"
                        | "/api/me/data-import"
                ),
                response_schema,
                not_implemented: not_implemented_reason(method, path),
            });
        }
    }
    operations.sort_by(|left, right| {
        left.path
            .cmp(&right.path)
            .then(left.method.cmp(&right.method))
    });
    operations
}

fn exclusion_reason(_method: &str, path: &str) -> Option<&'static str> {
    if path.starts_with("/api/auth") {
        return Some("connected identity requires Heimdall");
    }
    if path.starts_with("/api/connections") || path == "/api/data-sources" {
        return Some("Pluggy operations require a remote service");
    }
    if path == "/api/me/consents" || path.starts_with("/api/me/consents/") {
        return Some("external-processing consent applies only to hosted integrations");
    }
    if path == "/api/server"
        || path.starts_with("/api/billing")
        || path.starts_with("/api/subscription")
    {
        return Some("hosted billing");
    }
    if path.starts_with("/api/users") {
        return Some("offline installations have no instance administrator");
    }
    if path == "/api/sync" || path.starts_with("/api/sync/") {
        return Some("local copies sync with the server");
    }
    match path {
        "/api/exchange-rates/sync" => Some("rate synchronization requires a remote source"),
        "/api/local-accounts/password-reset" => Some("local recovery uses recovery codes"),
        "/healthcheck" | "/healthcheck/detailed" => {
            Some("host health is represented by fortuna_health")
        }
        _ => None,
    }
}

/// Operations the native core exports for ABI stability but does not implement, and why. Each
/// answers `FORTUNA_STATUS_NOT_IMPLEMENTED` (501) instead of reporting success for work it did not
/// do, and `fortuna_capabilities` lists it under `notImplemented` rather than `operations`. None
/// today: the core implements every route it exports (#200).
fn not_implemented_reason(_method: &str, _path: &str) -> Option<&'static str> {
    None
}

fn symbol(method: &str, path: &str) -> String {
    let mut parts = vec!["fortuna".to_owned()];
    for part in path.trim_matches('/').split('/') {
        if let Some(parameter) = part
            .strip_prefix('{')
            .and_then(|value| value.strip_suffix('}'))
        {
            parts.push("by".to_owned());
            parts.push(to_snake_case(parameter));
        } else {
            parts.push(to_snake_case(part));
        }
    }
    parts.push(method.to_owned());
    parts.join("_")
}

fn to_snake_case(value: &str) -> String {
    let mut result = String::new();
    for (index, character) in value.chars().enumerate() {
        if character == '-' {
            result.push('_');
        } else if character.is_ascii_uppercase() {
            if index > 0 {
                result.push('_');
            }
            result.push(character.to_ascii_lowercase());
        } else {
            result.push(character);
        }
    }
    result
}

fn generate_rust(operations: &[Operation]) -> String {
    let spec = |operation: &Operation| {
        format!(
            "OperationSpec {{ symbol: {:?}, method: {:?}, path: {:?}, area: {:?}, long_running: {}, response_schema: {:?} }}",
            operation.symbol,
            operation.method,
            operation.path,
            operation.area,
            operation.long_running,
            operation.response_schema
        )
    };
    let mut output = String::from("// Generated from docs/openapi/fortuna.json. Do not edit.\n\n");
    output.push_str("pub(crate) static NATIVE_OPERATIONS: &[OperationSpec] = &[\n");
    for operation in operations
        .iter()
        .filter(|operation| operation.not_implemented.is_none())
    {
        output.push_str(&format!("    {},\n", spec(operation)));
    }
    output.push_str("];\n\n");
    output.push_str(
        "pub(crate) static NOT_IMPLEMENTED_OPERATIONS: &[NotImplementedOperation] = &[\n",
    );
    for operation in operations {
        if let Some(reason) = operation.not_implemented {
            output.push_str(&format!(
                "    NotImplementedOperation {{ operation: {}, reason: {:?} }},\n",
                spec(operation),
                reason
            ));
        }
    }
    output.push_str("];\n\n");
    for operation in operations {
        let body = match operation.not_implemented {
            None => format!(
                "operation_call({}, request_json, response_json)",
                spec(operation)
            ),
            Some(reason) => format!(
                "not_implemented_call(NotImplementedOperation {{ operation: {}, reason: {:?} }}, response_json)",
                spec(operation),
                reason
            ),
        };
        // A route that is not implemented never reads its request.
        let (note, request) = if operation.not_implemented.is_some() {
            (
                " Not implemented offline: always answers `FORTUNA_STATUS_NOT_IMPLEMENTED`.",
                "_request_json",
            )
        } else {
            ("", "request_json")
        };
        output.push_str(&format!(
            "#[doc = \"Mirror `{} {}` over the native C ABI.{}\"]\n#[unsafe(no_mangle)]\npub extern \"C\" fn {}({}: *const c_char, response_json: *mut *mut c_char) -> c_int {{\n    {}\n}}\n\n",
            operation.method, operation.path, note, operation.symbol, request, body
        ));
    }
    for (name, implemented) in [
        ("NATIVE_OPERATION_FUNCTIONS", true),
        ("NOT_IMPLEMENTED_OPERATION_FUNCTIONS", false),
    ] {
        output.push_str(&format!(
            "#[cfg(test)]\npub(crate) static {name}: &[NativeOperationFunction] = &[\n"
        ));
        for operation in operations
            .iter()
            .filter(|operation| operation.not_implemented.is_none() == implemented)
        {
            output.push_str(&format!("    {},\n", operation.symbol));
        }
        output.push_str("];\n");
    }
    output
}

/// The C exports written by hand in src/lib.rs. Every other request export is generated per
/// route above. `fortuna_string_free` is not a request and is never dispatched.
const HAND_WRITTEN_EXPORTS: [&str; 24] = [
    "fortuna_capabilities",
    "fortuna_initialize",
    "fortuna_shutdown",
    "fortuna_version",
    "fortuna_health",
    "fortuna_api_local_accounts_authenticate",
    "fortuna_api_accounts_get_by_id",
    "fortuna_replica_state",
    "fortuna_replica_start",
    "fortuna_replica_open",
    "fortuna_replica_outbox",
    "fortuna_replica_changes",
    "fortuna_replica_records",
    "fortuna_replica_settle",
    "fortuna_replica_refuse",
    "fortuna_replica_conflicts",
    "fortuna_replica_discard",
    "fortuna_replica_conflict_refused",
    "fortuna_replica_attachments_missing",
    "fortuna_replica_attachment_content",
    "fortuna_replica_end",
    "fortuna_replica_forget",
    "fortuna_replica_conflict_settle",
    "fortuna_replica_vacancy",
];

/// `export_by_symbol`, which finds a request export by its C ABI symbol: the hand-written ones
/// and one per route, implemented or not, plus `fortuna_smoke_panic` in a `smoke-panic` build.
/// `dispatch_symbol` (src/lib.rs) calls through it, so the web core reaches every route by the
/// same name as the C ABI.
fn generate_dispatch(operations: &[Operation]) -> String {
    let mut output = String::from(
        "// Generated by build.rs from the C exports. Do not edit.\n\n/// The request export named `symbol`, if there is one.\nfn export_by_symbol(symbol: &str) -> Option<RequestExport> {\n    match symbol {\n",
    );
    let symbols = HAND_WRITTEN_EXPORTS
        .iter()
        .copied()
        .chain(operations.iter().map(|operation| operation.symbol.as_str()));
    for symbol in symbols {
        output.push_str(&format!("        {symbol:?} => Some({symbol}),\n"));
    }
    // The browser smoke test's panic (src/lib.rs), only with the `smoke-panic` feature.
    output.push_str(
        "        #[cfg(feature = \"smoke-panic\")]\n        \"fortuna_smoke_panic\" => Some(fortuna_smoke_panic),\n",
    );
    output.push_str("        _ => None,\n    }\n}\n");
    output
}

fn append_operation_declarations(contents: String, operations: &[Operation]) -> String {
    let marker = "#endif  /* FORTUNA_CORE_H */";
    // Glob patterns are spelled `/api/auth/...` rather than with `**`: a slash followed by an
    // asterisk inside a C block comment opens a nested comment, which compilers warn about.
    let mut declarations = String::from(
        "\n#ifdef __cplusplus\nextern \"C\" {\n#endif  // __cplusplus\n\n/**\n * Offline route exports generated from docs/openapi/fortuna.json.\n * Request metadata uses {token, route, query, body}; body is the unchanged HTTP JSON body.\n * Deliberately unavailable: /api/auth/... (Heimdall), /api/connections/... and\n * GET /api/data-sources (Pluggy), POST /api/exchange-rates/sync (remote rate source),\n * DELETE /api/users/{id} (no offline administrator), /api/me/consents/... (hosted\n * external processing only), POST /api/local-accounts/password-reset (use recovery\n * codes), /api/sync/... (local copies sync with the server), and the HTTP-host health\n * routes.\n *\n",
    );
    let not_implemented: Vec<&Operation> = operations
        .iter()
        .filter(|operation| operation.not_implemented.is_some())
        .collect();
    if not_implemented.is_empty() {
        declarations.push_str(
            " * Every export is implemented offline: fortuna_capabilities lists no route under\n * notImplemented.\n",
        );
    } else {
        declarations.push_str(
            " * Exported but not implemented offline: each of these always answers\n * FORTUNA_STATUS_NOT_IMPLEMENTED (501) with a failure envelope stating the reason, and\n * fortuna_capabilities lists it under notImplemented instead of operations:\n",
        );
        for operation in not_implemented {
            declarations.push_str(&format!(" *   {} {}\n", operation.method, operation.path));
        }
    }
    declarations.push_str(
        " *\n * Call fortuna_capabilities to discover the machine-readable availability contract.\n */\n",
    );
    for operation in operations {
        declarations.push_str(&format!(
            "int {}(const char *request_json, char **response_json); /* {} {} */\n",
            operation.symbol, operation.method, operation.path
        ));
    }
    declarations.push_str("\n#ifdef __cplusplus\n}  // extern \"C\"\n#endif  // __cplusplus\n\n");
    contents.replacen(marker, &(declarations + marker), 1)
}
