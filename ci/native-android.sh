#!/usr/bin/env bash
# The `native-android` check: builds the native core for Android, for the two ABIs the Flutter app packages
# (arm64-v8a for devices, x86_64 for the emulator). yggdrasil.yml runs it in the same pinned Rust image as
# `native-build`, from the repository's root, and only when something the native core is built from changes. The
# libraries are left in native/fortuna-core/target/android/jniLibs/<abi>/libfortuna_core.so, the layout Gradle expects
# of a `jniLibs` source set, and the check archives them for the app's build to pick up.
#
# No public image carries a Rust new enough for the core and an Android NDK, so the NDK is downloaded here, pinned to
# one release and checked against its checksum. With YGG_DOWNLOAD_CACHE set the zip is kept there between runs.
set -euo pipefail

# The repository's root, wherever this is run from.
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# shellcheck source=ci/lib/rust.sh
. ci/lib/rust.sh

# NDK r27c (27.2.12479018), the long-term support release the app's Gradle build uses. Google publishes a SHA-1 for it
# (https://dl.google.com/android/repository/repository2-3.xml, the `android-ndk-r27c-linux.zip` archive); the SHA-256
# is of the same file, computed once the SHA-1 matched. Both are checked.
NDK_VERSION=r27c
NDK_SHA1=090e8083a715fdb1a3e402d0763c388abb03fb4e
NDK_SHA256=59c2f6dc96743b5daf5d1626684640b20a6bd2b1d85b13156b90333741bad5cc
CARGO_NDK_VERSION=4.1.2
ANDROID_PLATFORM=24

manifest_dir=native/fortuna-core
out=target/android/jniLibs

# The yggdrasil package cache, when there is one: Cargo's downloads and sccache's compiled crates.
rust_cache

# The NDK is unpacked (about 1.8 GB) in the workspace, in the git-ignored target directory, not in /tmp, whose size on
# an agent is unknown. It is removed when the script ends.
command -v unzip >/dev/null || {
  echo "ci/native-android.sh: unzip is required to unpack the NDK" >&2
  exit 1
}
work=$PWD/$manifest_dir/target/ndk-work
rm -rf "$work"
mkdir -p "$work"
trap 'rm -rf "$work"; rust_cache_stop' EXIT

# Keep the build within the agent's CPUs and memory.
export CARGO_BUILD_JOBS=${CARGO_BUILD_JOBS:-4}

# 16 KB page alignment: Android 15+ devices with 16 KB pages refuse libraries aligned to 4 KB. NDK r28 links that way by
# default, r27 does not. The repository sets no rustflags of its own, so these are the only ones for the two targets.
export CARGO_TARGET_AARCH64_LINUX_ANDROID_RUSTFLAGS="-C link-arg=-Wl,-z,max-page-size=16384"
export CARGO_TARGET_X86_64_LINUX_ANDROID_RUSTFLAGS="-C link-arg=-Wl,-z,max-page-size=16384"

# Android NDK, pinned and verified
ndk_zip=$(fetch_pinned "https://dl.google.com/android/repository/android-ndk-$NDK_VERSION-linux.zip" \
  "$NDK_SHA256" "android-ndk-$NDK_VERSION-linux.zip")
if ! echo "$NDK_SHA1  $ndk_zip" | sha1sum --check --strict --status; then
  echo "ci/native-android.sh: the NDK does not match Google's published SHA-1" >&2
  exit 1
fi
unzip -q "$ndk_zip" -d "$work"
ANDROID_NDK_HOME=$work/android-ndk-$NDK_VERSION
export ANDROID_NDK_HOME
llvm_bin=$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/bin

rustup target add aarch64-linux-android x86_64-linux-android
cargo install cargo-ndk --version "$CARGO_NDK_VERSION" --locked

# Build native library for Android
cd "$manifest_dir"
rm -rf "$out"
cargo ndk -t arm64-v8a -t x86_64 --platform "$ANDROID_PLATFORM" -o "$out" build --release --locked

# Both libraries exist, export the core's entry point and have every LOAD segment aligned to 16 KB
for abi in arm64-v8a x86_64; do
  library=$out/$abi/libfortuna_core.so
  ls -l "$library"
  exports=$("$llvm_bin/llvm-nm" -D --defined-only "$library")
  if ! grep -q ' fortuna_capabilities$' <<<"$exports"; then
    echo "ci/native-android.sh: $library does not export fortuna_capabilities" >&2
    exit 1
  fi
  segments=$("$llvm_bin/llvm-readelf" -lW "$library")
  echo "$segments"
  loads=$(grep -c '^ *LOAD ' <<<"$segments" || true)
  aligned=$(grep '^ *LOAD ' <<<"$segments" | grep -c '0x4000$' || true)
  if [ "$loads" -eq 0 ] || [ "$loads" -ne "$aligned" ]; then
    echo "ci/native-android.sh: $library has LOAD segments not aligned to 0x4000 (16 KB)" >&2
    exit 1
  fi
done
