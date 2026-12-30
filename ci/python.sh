# shellcheck shell=bash
# Sourced by ci/test.sh (not run on its own): makes sure `python3` is on the PATH.
#
# The repository's checks run Python helpers (scripts/*.py: the vulnerability scan, the coverage gate, the OpenAPI
# document check). The GitHub runner had python3 already; the pinned .NET SDK image has none, and a check may run as
# a user that cannot install packages, so the interpreter is fetched instead: a relocatable CPython build from
# astral-sh/python-build-standalone, pinned by release and by checksum, unpacked into a directory of its own. Every
# script it runs uses the standard library only. A python3 that is already there (a machine of your own) is used.
#
# Renovate follows the release below (the comment above it), but not the checksums: when it moves the release, copy the
# sha256 of that release's two assets (its release page lists them) and CPYTHON_VERSION into this file by hand.
# renovate: datasource=github-releases depName=astral-sh/python-build-standalone versioning=loose
CPYTHON_RELEASE=20261215
CPYTHON_VERSION=3.15.3

ensure_python3() {
  if command -v python3 >/dev/null 2>&1; then
    return 0
  fi

  local arch asset sha256 directory archive
  arch=$(uname -m)
  case $arch in
    x86_64)
      asset="cpython-${CPYTHON_VERSION}+${CPYTHON_RELEASE}-x86_64-unknown-linux-gnu-install_only.tar.gz"
      sha256=77d546b24ce1aa47a12680ce41ed6daab65f55777fe56de6592a1bab71dbe49f ;;
    aarch64)
      asset="cpython-${CPYTHON_VERSION}+${CPYTHON_RELEASE}-aarch64-unknown-linux-gnu-install_only.tar.gz"
      sha256=0d8b85bd41118a9fcb280fd246473671ed0ff97549cdc01908709ccb2f00ba6b ;;
    *)
      echo "ci/python.sh: no python3 on the PATH, and no pinned build for $arch" >&2
      return 1 ;;
  esac

  # The download directory goes once the archive is unpacked into a directory of its own: the interpreter stays for
  # the rest of the check (and goes with the check's container).
  directory=$(mktemp -d)
  archive="$directory/python.tar.gz"
  echo "ci/python.sh: no python3 on the PATH; fetching CPython $CPYTHON_VERSION ($CPYTHON_RELEASE)"
  curl --fail --silent --show-error --location --retry 3 -o "$archive" \
    "https://github.com/astral-sh/python-build-standalone/releases/download/${CPYTHON_RELEASE}/${asset//+/%2B}" \
    || { rm -rf "$directory"; return 1; }
  if ! echo "$sha256  $archive" | sha256sum --check --strict --status; then
    echo "ci/python.sh: the CPython archive does not match its pinned checksum" >&2
    rm -rf "$directory"
    return 1
  fi
  local python_home
  python_home=$(mktemp -d)
  tar -xzf "$archive" -C "$python_home"
  rm -rf "$directory"
  export PATH="$python_home/python/bin:$PATH"
  python3 --version
}
