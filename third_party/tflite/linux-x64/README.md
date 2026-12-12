# TensorFlow Lite C library (Linux x64)

`libtensorflowlite_c.so` belongs in this folder. The LarisVMS Vision Service loads it to run detection on a
Google Coral Edge TPU. `build-node.ps1` stages it into the Linux node package's
`onnxruntime-backends/tflite/` and refuses to build a Linux package without it (pass `-SkipTflite` to
build anyway).

It's built once from TensorFlow source and committed. Rebuild only when changing the TensorFlow version.

| | |
|---|---|
| TensorFlow | v2.19.1, commit `f4247ebb6f9e7421f38c3f01a9a5d5cd54bd24fd` |
| Matching libedgetpu | feranick/libedgetpu `16.0TF2.19.1` (the Docker node image installs it) |
| Built by | `tools/build-tflite-c.sh` |
| Built on | Ubuntu 22.04 container (`ubuntu:22.04`, glibc 2.35, GCC 11), 2026-11-28 |
| Needs at runtime | glibc 2.34 or newer and libstdc++ from GCC 12 or newer (GLIBCXX_3.4.30): Ubuntu 22.04+, Debian 12+ (and the Debian 13 Docker image) |
| SHA-256 | `440e3517e459667fce22babed7718d5eda122efd0a921ac3de6c7aec5c7f1f24` |

## Building it

On a Linux x64 machine, preferably the oldest distro LarisVMS supports: a library built against a newer
glibc won't load on an older one.

Build it in an Ubuntu 22.04 container: a newer host distro produces a library that needs a newer glibc
(a first build on a current distro needed glibc 2.43 and wouldn't load on Debian 13). Work inside the
container's own filesystem; only the result is written to the mounted folder, since some home folders
(NFS, encrypted, rootless ID mapping) drop git's temporary files mid-clone:

```sh
mkdir -p ~/tflite/tools && cp tools/build-tflite-c.sh ~/tflite/tools/
docker run --rm -v ~/tflite:/work -w /work ubuntu:22.04 bash -c '
  apt-get update && apt-get install -y git cmake build-essential python3 &&
  bash /work/tools/build-tflite-c.sh /build/tflite'
```

It takes 10 to 30 minutes and writes `~/tflite/third_party/tflite/linux-x64/libtensorflowlite_c.so`.
Copy that file here, update the rows above, and commit both.

To check it:

```sh
ldd libtensorflowlite_c.so                          # only libc, libm, libstdc++, libgcc and the loader
objdump -T libtensorflowlite_c.so | grep TfLiteInterpreterCreate
```

Changing the TensorFlow version means changing `TF_TAG` and `TF_COMMIT` in the script, and the
libedgetpu `.deb` and its SHA-256 in `docker/Dockerfile`, together. The Edge TPU delegate must match the
TFLite it plugs into.
