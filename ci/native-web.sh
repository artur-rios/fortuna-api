#!/usr/bin/env bash
# The web core: native/fortuna-core built for browsers (wasm32-unknown-unknown, through wasm-bindgen), with the worker
# that runs it. docs/superpowers/specs/2026-12-18-web-core-decision.md has why it is built this way.
#
#   ci/native-web.sh build <out-dir>   writes worker.js, fortuna_core.js and fortuna_core_bg.wasm into <out-dir>
#   ci/native-web.sh smoke <dir>       runs the browser smoke test (web/smoke) on the build in <dir>
#   ci/native-web.sh check             the `native-web` check: worker tests, smoke build and smoke test, size
#
# `build` compiles the crate with the size-optimized `web` profile (Cargo.toml) and single-connection mode, generates
# the JS bindings (`wasm-bindgen --target web`), shrinks the module with `wasm-opt -Oz`, and fails when gzip -9 of the
# module is over the size budget (NFR-29). A relative <out-dir> or <dir> is taken from the repository's root.
#
# `smoke` needs Node and Playwright's browsers: it runs in Playwright's image (yggdrasil.yml's `native-web`), whose
# Playwright version web/smoke/package-lock.json pins. It installs that package into a temporary copy of web/smoke
# (`npm ci`), which serves <dir> and runs web/smoke/run.mjs's four scenarios in Chromium, Firefox and WebKit.
#
# `check` runs the worker's protocol tests (`node --test`), builds the core with the `smoke-panic` feature (a symbol
# that panics, for the smoke test's crash scenario) into a temporary directory and smokes it, then builds it as it is
# shipped, without that feature, and checks the size budget on that build.
#
# It runs the same in the Rust image of the native checks and in an image without Rust (Playwright's): what is missing
# is installed, each tool at a pinned version.
#   Rust          rustup from its pinned, checksummed installer, with the toolchain of the native-build check
#                 (rust:1.101.0), into CARGO_HOME and RUSTUP_HOME; then the wasm32-unknown-unknown target.
#   clang         Debian's/Ubuntu's clang, lld and llvm packages (apt, as root): sqlite-wasm-rs compiles SQLite's C
#                 with it (CC_wasm32_unknown_unknown=clang).
#   wasm-bindgen  wasm-bindgen-cli, the version Cargo.toml pins the wasm-bindgen crate to (they must match), through
#                 `cargo install --locked`; the yggdrasil package cache (ci/lib/rust.sh) keeps its build.
#   wasm-opt      binaryen's release tarball, checked against its SHA-256 (with YGG_DOWNLOAD_CACHE, kept there).
set -euo pipefail

# The repository's root, wherever this is run from.
cd "$(dirname "${BASH_SOURCE[0]}")/.."
root=$PWD

# shellcheck source=ci/lib/rust.sh
. ci/lib/rust.sh

# rustup-init, pinned: the release's x86_64 Linux installer, checked against the SHA-256 it publishes
# (https://static.rust-lang.org/rustup/archive/<version>/x86_64-unknown-linux-gnu/rustup-init.sha256). The toolchain is
# the native-build check's image (rust:1.101.0-bookworm).
RUSTUP_VERSION=1.29.4
RUSTUP_INIT_SHA256=dd881cd289f588cae10e098b675fe77e2dc66cba7246a2ef2381f33a0f363c13
RUST_TOOLCHAIN=1.101.0

# wasm-bindgen-cli: the exact version of the wasm-bindgen crate in Cargo.toml ("=0.2.131").
WASM_BINDGEN_VERSION=0.2.131

# binaryen, pinned: the release's x86_64 Linux tarball, checked against the SHA-256 the release publishes beside it
# (binaryen-version_134.a-x86_64-linux.tar.gz.sha256). Version 134 is the wasm-opt the web-core spike measured.
BINARYEN_VERSION=version_134.a
BINARYEN_SHA256=1d36402f83ccef82f7d53ed5cc4a1f55b73b4e9e141e469397cdcdc33d46f6dd

# The WebAssembly features wasm-opt may use: exactly the ones rustc enables for wasm32-unknown-unknown (`rustc --print
# cfg --target wasm32-unknown-unknown`), which every supported browser runs. Never --all-features: it lets wasm-opt
# emit newer encodings (a compact import section), and Chromium refused the module ("Invalid import kind 127").
WASM_FEATURES=(
  --enable-bulk-memory
  --enable-bulk-memory-opt
  --enable-call-indirect-overlong
  --enable-multivalue
  --enable-mutable-globals
  --enable-nontrapping-float-to-int
  --enable-reference-types
  --enable-sign-ext
)

# The size budget: gzip -9 of fortuna_core_bg.wasm after wasm-opt -Oz, at most 2.5 MiB (NFR-29).
SIZE_BUDGET=2621440

crate=native/fortuna-core

usage() {
  echo "usage: ci/native-web.sh build <out-dir> | smoke <dir> | check" >&2
  exit 2
}

# A path from the command line: a relative one is taken from the repository's root.
from_root() {
  case "$1" in
    /*) echo "$1" ;;
    *) echo "$root/$1" ;;
  esac
}

# Temporary directories, removed when this ends (with the sccache server rust_cache may start).
cleanup=()
trap 'rm -rf "${cleanup[@]}"; rust_cache_stop' EXIT

# ---- Tools ----

# Rust and the wasm target. A Rust image has rustup; an image without Rust gets the pinned one.
install_rust() {
  export CARGO_HOME=${CARGO_HOME:-$HOME/.cargo}
  export PATH="$CARGO_HOME/bin:$PATH"
  if ! command -v rustup >/dev/null; then
    echo "ci/native-web.sh: installing Rust $RUST_TOOLCHAIN (rustup $RUSTUP_VERSION)"
    local work
    work=$(mktemp -d)
    cleanup+=("$work")
    curl --fail --silent --show-error --location --retry 3 -o "$work/rustup-init" \
      "https://static.rust-lang.org/rustup/archive/$RUSTUP_VERSION/x86_64-unknown-linux-gnu/rustup-init"
    if ! echo "$RUSTUP_INIT_SHA256  $work/rustup-init" | sha256sum --check --strict --status; then
      echo "ci/native-web.sh: rustup-init does not match its pinned checksum" >&2
      exit 1
    fi
    chmod +x "$work/rustup-init"
    "$work/rustup-init" -y --no-modify-path --profile minimal --default-toolchain "$RUST_TOOLCHAIN"
  fi
  rustup target add wasm32-unknown-unknown
  export CARGO_BUILD_JOBS=${CARGO_BUILD_JOBS:-${YGG_CPUS:-4}}
  rustc --version
}

# clang, lld and llvm (llvm-ar) from the distribution, when clang is missing.
install_clang() {
  if command -v clang >/dev/null && command -v llvm-ar >/dev/null; then
    return
  fi
  if [ "$(id -u)" != 0 ]; then
    echo "ci/native-web.sh: clang and llvm-ar are missing; install the packages clang, lld and llvm (as root)" >&2
    exit 1
  fi
  echo "ci/native-web.sh: installing clang, lld and llvm"
  apt-get update -qq
  DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends clang lld llvm >/dev/null
}

install_wasm_bindgen() {
  if [ "$(wasm-bindgen --version 2>/dev/null)" != "wasm-bindgen $WASM_BINDGEN_VERSION" ]; then
    cargo install wasm-bindgen-cli --version "$WASM_BINDGEN_VERSION" --locked
  fi
  wasm-bindgen --version
}

# Sets WASM_OPT to the pinned wasm-opt, unpacked into a temporary directory.
install_wasm_opt() {
  local archive work
  archive=$(fetch_pinned \
    "https://github.com/WebAssembly/binaryen/releases/download/$BINARYEN_VERSION/binaryen-$BINARYEN_VERSION-x86_64-linux.tar.gz" \
    "$BINARYEN_SHA256" "binaryen-$BINARYEN_VERSION-x86_64-linux.tar.gz")
  # Without the download cache, fetch_pinned left the tarball in a temporary directory of its own.
  [ -n "${YGG_DOWNLOAD_CACHE:-}" ] || cleanup+=("$(dirname "$archive")")
  work=$(mktemp -d)
  cleanup+=("$work")
  tar -xzf "$archive" -C "$work" --strip-components=2 "binaryen-$BINARYEN_VERSION/bin/wasm-opt"
  WASM_OPT=$work/wasm-opt
  "$WASM_OPT" --version
}

# ---- Build ----

# build <out-dir>: the three files the web app serves under core/, as shipped, then the size budget checked.
build() {
  build_core "$1" single-connection
  check_no_smoke_panic "$(from_root "$1")"
  check_size "$(from_root "$1")"
}

# check_no_smoke_panic <dir>: fails when <dir>/fortuna_core_bg.wasm holds the smoke test's panic message, i.e. it was
# built with the smoke-panic feature, which no shipped build may have.
check_no_smoke_panic() {
  if grep -aq 'smoke panic' "$1/fortuna_core_bg.wasm"; then
    echo "ci/native-web.sh: $1/fortuna_core_bg.wasm was built with the smoke-panic feature; it must not ship" >&2
    exit 1
  fi
}

# The tools, installed once (check builds twice).
tools_ready=false
install_tools() {
  if $tools_ready; then
    return
  fi
  install_clang
  install_rust
  # The yggdrasil package cache, when there is one: Cargo's downloads and sccache's compiled crates.
  rust_cache
  # rust_cache may set its own EXIT trap; this one also stops what it started.
  trap 'rm -rf "${cleanup[@]}"; rust_cache_stop' EXIT
  install_wasm_bindgen
  install_wasm_opt
  tools_ready=true
}

# build_core <out-dir> <features>: the three files, without the size check.
build_core() {
  local out features=$2 target_dir wasm bindings
  out=$(from_root "$1")

  install_tools

  # Build the core for the web. Single-connection mode is on for this target anyway (build.rs); the feature says so.
  CC_wasm32_unknown_unknown=clang AR_wasm32_unknown_unknown=llvm-ar \
    cargo build --manifest-path "$crate/Cargo.toml" --profile web --target wasm32-unknown-unknown --locked \
    --features "$features"
  target_dir=${CARGO_TARGET_DIR:-$crate/target}
  wasm=$target_dir/wasm32-unknown-unknown/web/fortuna_core.wasm

  # Generate the JS bindings, then shrink the module
  bindings=$(mktemp -d)
  cleanup+=("$bindings")
  wasm-bindgen --target web --no-typescript --out-dir "$bindings" --out-name fortuna_core "$wasm"
  mkdir -p "$out"
  "$WASM_OPT" -Oz "${WASM_FEATURES[@]}" -o "$out/fortuna_core_bg.wasm" "$bindings/fortuna_core_bg.wasm"
  cp "$bindings/fortuna_core.js" "$out/fortuna_core.js"
  cp "$crate/web/worker.js" "$out/worker.js"
  ls -l "$out/worker.js" "$out/fortuna_core.js" "$out/fortuna_core_bg.wasm"
}

# check_size <dir>: fails when gzip -9 of <dir>/fortuna_core_bg.wasm is over the budget; prints the size line.
check_size() {
  local out=$1 raw compressed size
  raw=$(wc -c <"$out/fortuna_core_bg.wasm")
  compressed=$(gzip -9 -c "$out/fortuna_core_bg.wasm" | wc -c)
  size="fortuna_core_bg.wasm: $raw bytes, gzip -9 $compressed bytes (budget $SIZE_BUDGET)"
  echo "$size"
  if [ "$compressed" -gt "$SIZE_BUDGET" ]; then
    echo "ci/native-web.sh: the web core is over its size budget: $size" >&2
    exit 1
  fi
}

# ---- Smoke test ----

# smoke <dir>: the browser smoke test (web/smoke/run.mjs) on the build in <dir>, in Chromium, Firefox and WebKit.
smoke() {
  local dir work
  dir=$(from_root "$1")
  if ! command -v node >/dev/null || [ -z "${PLAYWRIGHT_BROWSERS_PATH:-}" ]; then
    echo "ci/native-web.sh: smoke runs in Playwright's image (node and PLAYWRIGHT_BROWSERS_PATH); see yggdrasil.yml's native-web" >&2
    exit 1
  fi
  work=$(mktemp -d)
  cleanup+=("$work")
  cp "$crate/web/smoke/index.html" "$crate/web/smoke/run.mjs" "$crate/web/smoke/package.json" \
    "$crate/web/smoke/package-lock.json" "$work/"
  (cd "$work" && npm ci --no-audit --no-fund --loglevel=error)
  node "$work/run.mjs" "$dir"
}

# ---- The native-web check ----

check() {
  local smoke_build shipped
  echo "ci/native-web.sh: the worker's protocol tests"
  node --test "$crate/web/"

  echo "ci/native-web.sh: smoke build (single-connection, smoke-panic)"
  smoke_build=$(mktemp -d)
  cleanup+=("$smoke_build")
  build_core "$smoke_build" single-connection,smoke-panic
  smoke "$smoke_build"

  echo "ci/native-web.sh: the build as shipped (single-connection)"
  shipped=$(mktemp -d)
  cleanup+=("$shipped")
  build "$shipped"
}

[ $# -ge 1 ] || usage
mode=$1
shift
case "$mode" in
  build)
    [ $# -eq 1 ] || usage
    build "$1"
    ;;
  smoke)
    [ $# -eq 1 ] || usage
    smoke "$1"
    ;;
  check)
    [ $# -eq 0 ] || usage
    check
    ;;
  *) usage ;;
esac
