#!/usr/bin/env bash
# Builds the TensorFlow Lite C library (libtensorflowlite_c.so) for Linux x64, which the LarisVMS
# Vision Service loads to run models on a Google Coral Edge TPU (AiAccelerator.EdgeTpu, EdgeTpuRuntime).
# Run once (and again only to change the TensorFlow version): the result goes to
# third_party/tflite/linux-x64/ and is committed there, so every later build-node.ps1 run stages it
# into the node package's onnxruntime-backends/tflite/ with no extra step. See that folder's README.
# Build in an ubuntu:22.04 container (the README there has the command): a library built on a newer
# distro needs that distro's newer glibc and won't load on the nodes.
#
# Pinned to TensorFlow v2.19.1: the libedgetpu build LarisVMS documents and the Docker image installs
# (feranick/libedgetpu 16.0TF2.19.1) is built against that same TensorFlow, and the Edge TPU delegate
# has to match the TFLite it plugs into. Change both together.
#
# Needs: git, cmake (3.16+), a C++17 compiler, ~3 GB of disk and some patience (10-30 minutes).
# Usage: tools/build-tflite-c.sh [work-dir]
set -euo pipefail

TF_TAG=v2.19.1
TF_COMMIT=f4247ebb6f9e7421f38c3f01a9a5d5cd54bd24fd # the commit the v2.19.1 tag points at; update with TF_TAG

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="${1:-$repo_root/.build/tflite}"
out="$repo_root/third_party/tflite/linux-x64"
mkdir -p "$work" "$out"

if [ ! -d "$work/tensorflow/.git" ]; then
    git clone --depth 1 --branch "$TF_TAG" https://github.com/tensorflow/tensorflow.git "$work/tensorflow"
fi
actual="$(git -C "$work/tensorflow" rev-parse HEAD)"
echo "TensorFlow $TF_TAG at $actual"
if [ "$actual" != "$TF_COMMIT" ]; then
    echo "WARNING: $TF_TAG resolved to $actual, not the pinned $TF_COMMIT. Check the tag before trusting this build," >&2
    echo "then update TF_COMMIT in this script." >&2
    [ "${TFLITE_ALLOW_UNPINNED:-}" = 1 ] || exit 1
fi

# CMAKE_POLICY_VERSION_MINIMUM: CMake 4 refuses projects declaring compatibility with CMake < 3.5,
# which several of TensorFlow's fetched dependencies (neon2sse, farmhash, ...) still do. Harmless on
# CMake 3.x, which ignores it.
cmake -S "$work/tensorflow/tensorflow/lite/c" -B "$work/build" \
    -DCMAKE_POLICY_VERSION_MINIMUM=3.5 \
    -DCMAKE_BUILD_TYPE=Release \
    -DTFLITE_ENABLE_XNNPACK=ON \
    -DTFLITE_ENABLE_GPU=OFF
cmake --build "$work/build" -j"$(nproc)"

cp "$work/build/libtensorflowlite_c.so" "$out/"
strip --strip-unneeded "$out/libtensorflowlite_c.so" || true
sha256sum "$out/libtensorflowlite_c.so"
echo "Done: $out/libtensorflowlite_c.so"
