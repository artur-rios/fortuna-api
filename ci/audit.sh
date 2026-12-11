#!/usr/bin/env bash
# The `audit` check: audit.yml's `audit` job. It checks the native core's dependencies against the RustSec
# advisory database with `cargo audit`, as rustsec/audit-check did there. It runs on every pull request, with no
# path filter, and a new advisory fails it without any change in the repository, which is the point.
# yggdrasil.yml runs it in the pinned Rust image from the repository's root.
#
# The action also posted its findings as a GitHub check run (the GITHUB_TOKEN); Jenkins reports the check itself,
# so nothing here needs a token. `cargo audit` exits 1 when it finds a vulnerability (or an advisory it denies),
# and so does this script.
set -euo pipefail

# The repository's root, wherever this is run from.
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# shellcheck source=ci/lib/rust.sh
. ci/lib/rust.sh

# cargo-audit's prebuilt x86_64 musl binary from its release (rustsec/rustsec, tag cargo-audit/v<version>), checked
# against the SHA-256 the release publishes for the archive, instead of compiling it from source every run. Renovate
# moves the version (the comment above it) but not the checksum: when it does, copy the new archive's sha256 from the
# release page into CARGO_AUDIT_SHA256 by hand. Until then the check fails on the mismatch.
# renovate: datasource=crate depName=cargo-audit
CARGO_AUDIT_VERSION=0.23.0
CARGO_AUDIT_SHA256=4f01c74ed84b2dffd0b1d37012a62cdf2a92c96e25bdf8eec7fcc0d4d3eb7811 # cargo-audit-x86_64-unknown-linux-musl-v0.23.0.tgz

# cargo-audit goes in a directory of its own, not the user's cargo home: the check runs as whoever the CI engine
# runs it as, with no promise about a writable home.
tools=$(mktemp -d)
trap 'rm -rf "$tools"' EXIT
if [ "$(uname -m)" = x86_64 ]; then
  asset="cargo-audit-x86_64-unknown-linux-musl-v$CARGO_AUDIT_VERSION"
  # Kept in YGG_DOWNLOAD_CACHE when yggdrasil gives one, and checked against the checksum every time.
  archive=$(fetch_pinned \
    "https://github.com/rustsec/rustsec/releases/download/cargo-audit/v$CARGO_AUDIT_VERSION/$asset.tgz" \
    "$CARGO_AUDIT_SHA256" "$asset.tgz")
  mkdir -p "$tools/bin"
  tar -xzf "$archive" -C "$tools/bin" --strip-components=1 "$asset/cargo-audit"
else
  # No pinned binary for this machine: build it, as the check did before.
  cargo install cargo-audit --locked --version "$CARGO_AUDIT_VERSION" --root "$tools"
fi

cd native/fortuna-core
"$tools/bin/cargo-audit" audit
