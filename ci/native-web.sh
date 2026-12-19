#!/usr/bin/env bash
# The web core: native/fortuna-core built for browsers (wasm32-unknown-unknown, through wasm-bindgen), with the worker
# that runs it. docs/superpowers/specs/2026-12-18-web-core-decision.md has why it is built this way.
#
#   ci/native-web.sh build <out-dir>   writes worker.js, fortuna_core.js and fortuna_core_bg.wasm into <out-dir>
#
# `build` compiles the crate with the size-optimized `web` profile (Cargo.toml) and single-connection mode, generates
# the JS bindings (`wasm-bindgen --target web`), shrinks the module with `wasm-opt -Oz`, and fails when gzip -9 of the
# module is over the size budget (NFR-29). A relative <out-dir> is taken from the repository's root.
#
# It runs the same in the Rust image of the native checks and in an image without Rust (Playwright's): what is missing
# is installed, each tool at a pinned version.
#   Rust          rustup from its pinned, checksummed installer, with the toolchain of the native-build check
#                 (rust:1.99.1), into CARGO_HOME and RUSTUP_HOME; then the wasm32-unknown-unknown target.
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
# the native-build check's image (rust:1.99.1-bookworm).
RUSTUP_VERSION=1.29.4
RUSTUP_INIT_SHA256=dd881cd289f588cae10e098b675fe77e2dc66cba7246a2ef2381f33a0f363c13
RUST_TOOLCHAIN=1.99.1

# wasm-bindgen-cli: the exact version of the wasm-bindgen crate in Cargo.toml ("=0.2.130").
WASM_BINDGEN_VERSION=0.2.130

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
  echo "usage: ci/native-web.sh build <out-dir>" >&2
  exit 2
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

# build <out-dir>: the three files the web app serves under core/.
build() {
  local out=$1 target_dir wasm bindings raw size compressed
  case "$out" in
    /*) ;;
    *) out=$root/$out ;;
  esac

  install_clang
  install_rust
  # The yggdrasil package cache, when there is one: Cargo's downloads and sccache's compiled crates.
  rust_cache
  # rust_cache may set its own EXIT trap; this one also stops what it started.
  trap 'rm -rf "${cleanup[@]}"; rust_cache_stop' EXIT
  install_wasm_bindgen
  install_wasm_opt

  # Build the core for the web. Single-connection mode is on for this target anyway (build.rs); the feature says so.
  CC_wasm32_unknown_unknown=clang AR_wasm32_unknown_unknown=llvm-ar \
    cargo build --manifest-path "$crate/Cargo.toml" --profile web --target wasm32-unknown-unknown --locked \
    --features single-connection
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

  # Check the size budget
  raw=$(wc -c <"$out/fortuna_core_bg.wasm")
  compressed=$(gzip -9 -c "$out/fortuna_core_bg.wasm" | wc -c)
  size="fortuna_core_bg.wasm: $raw bytes, gzip -9 $compressed bytes (budget $SIZE_BUDGET)"
  echo "$size"
  if [ "$compressed" -gt "$SIZE_BUDGET" ]; then
    echo "ci/native-web.sh: the web core is over its size budget: $size" >&2
    exit 1
  fi
}

[ $# -ge 1 ] || usage
mode=$1
shift
case "$mode" in
  build)
    [ $# -eq 1 ] || usage
    build "$1"
    ;;
  *) usage ;;
esac
