# Native Linux compatibility builds

## Purpose

Linux builds use modern tools but must still run on older distributions.
Ubuntu targets glibc 2.17 and Alpine targets musl for the tracer, profiler
and `dd-dotnet`. A separate Ubuntu stage builds one Universal loader and API
wrapper per architecture for both libc families. This guide explains how to
refresh each sysroot, test the packages and [upgrade Clang and LLVM](#upgrading-clang-and-llvm)
without changing the supported libc versions.

## Build modes

Linux artifacts do not all use the same libc build path.

- **Ubuntu with the glibc 2.17 sysroot** builds the non-musl
  `Datadog.Tracer.Native.so` and `Datadog.Profiler.Native.so` artifacts. Native
  unit tests in those jobs use the same CMake build directory and toolchain.
  The same sysroot is used to link the non-musl `dd-dotnet` NativeAOT
  executables (see [NativeAOT `dd-dotnet`](#nativeaot-dd-dotnet)).
  The non-musl `tool_artifacts_tests_linux` jobs also use this image. They
  execute the already-built artifacts and do not link them again.
- **Alpine with the musl sysroot** builds the musl tracer and profiler
  artifacts. [`alpine.dockerfile`](../../tracer/build/_build/docker/alpine.dockerfile)
  is based on `alpine:3.24` with Alpine's `clang16` package and GNU `ld`. It
  extracts a musl sysroot harvested from `alpine:3.17` (x86_64, musl 1.2.3) or
  `alpine:3.18` (aarch64, musl 1.2.4) to `/sysroot/<arch>-musl`, and sets
  `UseHarvestedSysroot=true`. On Alpine, the Nuke build then passes
  [`Musl.cmake.x86_64`](../../build/cmake/Musl.cmake.x86_64) or
  [`Musl.cmake.aarch64`](../../build/cmake/Musl.cmake.aarch64) as
  `CMAKE_TOOLCHAIN_FILE`. Both include
  [`Musl.cmake.common`](../../build/cmake/Musl.cmake.common). C headers, musl, the C++ headers, `libstdc++.a` and
  `libgcc.a` come from the sysroot; `libstdc++` and `libgcc` are linked
  statically. The toolchain adds `-U_FORTIFY_SOURCE`: the packaged `clang16`
  enables fortify by default, and our code does not build with it. Native
  unit tests use the same build directory and toolchain. Executables link with
  `--allow-shlib-undefined`: the prebuilt `libdatadog_profiling.so` needs
  `libgcc_s.so.1`, which the sysroot does not contain. The Alpine 3.14
  allowlist and the `*-alpine-*` snapshots check the undefined symbols (see
  [Validation](#validation)).
- **Universal** builds the native loader and Linux API wrapper in the
  [Ubuntu Universal builder](#ubuntu-universal-builder). Both CI jobs use
  `Universal.cmake.<arch>` and a separate, verified
  [Universal sysroot](#universal-sysroot) at `/sysroot/<arch>-none-linux-musl`.
- **Alpine** also links the musl `dd-dotnet` NativeAOT executables with the
  musl sysroot (see [NativeAOT `dd-dotnet`](#nativeaot-dd-dotnet)).
  [`alpine_debug.dockerfile`](../../tracer/build/_build/docker/alpine_debug.dockerfile),
  used by `tools/dumps/start_alpine-arm64.*`, has the same base as
  `alpine.dockerfile`, without the sysroot.
- **Ubuntu in the generated test matrices** (unit, integration, debugger
  integration, and exploration tests) uses the same image, but those jobs run
  tests and do not produce the shipped native artifacts. Do not assume those
  runs exercise or validate the sysroot.
- **CentOS 7** remains the source of the harvested sysroot and a runtime smoke
  test target. It is not the normal compiler image for the tracer or profiler.

When reviewing a compatibility result, first identify which of these paths
produced the artifact.

All three modes download their own sysroot by default. Building with
`--build-arg SkipSysrootFetch=true` skips only the download and extraction.
Mount the matching local root read-only when running the image. The build
argument does not change toolchain selection.

## Build flow

The glibc build follows this path:

1. [`glibc217-sysroot.harvest.dockerfile`](../../tracer/build/_build/docker/glibc217-sysroot.harvest.dockerfile)
   installs CentOS 7 glibc development files and a Developer Toolset compiler.
2. The harvest stage exports an architecture-specific directory. It is
   archived and uploaded to the `build-dependencies` storage container.
3. [`ubuntu.dockerfile`](../../tracer/build/_build/docker/ubuntu.dockerfile)
   downloads the archive, verifies its SHA-512 digest, and extracts it below
   `/sysroot`.
4. The Ubuntu image sets `UseHarvestedSysroot=true`.
5. Outside Alpine, the Nuke build converts that setting into the appropriate
   `Glibc217.cmake.*` `CMAKE_TOOLCHAIN_FILE` argument.
6. CMake configures the shared native build directory with
   [`Glibc217.cmake.x86_64`](../../build/cmake/Glibc217.cmake.x86_64) or
   [`Glibc217.cmake.aarch64`](../../build/cmake/Glibc217.cmake.aarch64).
7. Clang resolves C headers and glibc libraries through `CMAKE_SYSROOT`, while
   C++ headers and runtime inputs come from the harvested Developer Toolset.
8. The completed libraries are checked for their maximum required `GLIBC_*`
   symbol version.

The architecture-specific settings are:

- x86_64: `/sysroot/x86_64-glibc217` and Developer Toolset 11;
- arm64: `/sysroot/aarch64-glibc217` and Developer Toolset 10, because
  Developer Toolset 11 was not released for CentOS 7 arm64.

NUKE uses `UseHarvestedSysroot=true` for all three Linux sysroots. For the
loader and wrapper, `AsUniversal=true` takes precedence over `IsAlpine=true`.
Otherwise `IsAlpine` selects `Musl` instead of `Glibc217`. With neither
`UseHarvestedSysroot` nor `AsUniversal`, NUKE passes no toolchain file.

All three use Clang. CMake derives `USE_GCC_SYSROOT` only from
`GLIBC217_TOOLCHAIN_LOADED` or `MUSL_TOOLCHAIN_LOADED`: those toolchains use
GCC's runtime layout, while Universal uses libc++ and compiler-rt. The three
`*_TOOLCHAIN_LOADED` markers are internal, not command-line switches.
`BUILD_UNIVERSAL_BINARIES` defaults to `ON` only when the Universal toolchain
loads. CMake rejects mismatches in either direction and multiple toolchains.

## What is in the sysroot

The harvest contains the compile-time and link-time target SDK, including:

- CentOS 7 glibc and kernel C headers under `/usr/include`;
- the dynamic loader and glibc shared objects;
- glibc linker scripts and non-shared archives;
- startup objects such as `crt1.o`, `crti.o`, and `crtn.o`;
- Developer Toolset compiler support objects such as `crtbeginS.o` and
  `crtendS.o`;
- Developer Toolset C++ headers;
- the selected Developer Toolset's `libstdc++` and `libgcc` inputs;
- a manifest of installed source package versions.

The toolchain sets `CMAKE_SYSROOT`, so both C compilation and linking use the
CentOS 7 root. It uses `-nostdinc++` plus explicit Developer Toolset paths for
C++ headers, and `-B`/`-L` for the selected compiler support objects and static
`libstdc++`/`libgcc`. Host programs such as CMake, Clang, lld, Make, and
Autoconf still run from Ubuntu.

The root CMake configuration fails if `<sys/single_threaded.h>` is visible.
That header and `__libc_single_threaded` were introduced after glibc 2.17; a
reference indicates that host C headers leaked into the target build.

The re2 and libunwind dependencies use CMake `ExternalProject` builds, which
do not inherit the parent toolchain automatically. When
`USE_GCC_SYSROOT` is enabled, their build commands explicitly receive the
selected compiler target, compiler-level sysroot, C/C++ flags, and executable
linker flags. This keeps re2 compilation and libunwind configure probes on the
harvested C and C++ headers as well as the glibc 2.17 libraries.

Libunwind links its shared libraries through libtool. Libtool does not forward
`-B` from `LDFLAGS`, so Clang looks up `crtbeginS.o` without the Developer
Toolset directory and passes the bare filename to lld. `CC` and `CXX` for that
build therefore include `-B` pointing at `SYSROOT_TOOLCHAIN_LIB`, which each
toolchain file sets.

Developer Toolset 10 and 11 include C++17 filesystem support directly in
`libstdc++.a`. Sysroot builds therefore do not link the legacy
`libstdc++fs.a`, which is not harvested and could otherwise resolve from the
Ubuntu host. Non-sysroot builds retain that library for compatibility with
older local toolchains.

Native artifact validation rejects any dynamic import or export of
`__libc_single_threaded`.

The profiler uses its install RPATH while it is built, restricted to
`$ORIGIN`, so CMake does not embed the temporary directory containing the
imported `libdatadog_profiling.so`.

## NativeAOT `dd-dotnet`

`dotnet publish` does not read the CMake toolchain files. Only the ordinary
glibc and Alpine builds use the NativeAOT sysroot settings and compatibility
checks. Universal does not enable either path. When
`UseHarvestedSysroot` is set outside Alpine and the RID is `linux-x64` or `linux-arm64`,
`BuildDdDotnet` passes two MSBuild properties instead (the musl build only
uses `SysRoot`, see below):

- `SysRoot`, which NativeAOT forwards to clang as `--sysroot`;
- `Glibc217ToolchainLibPath`, the Developer Toolset `lib` directory. The
  `dd-dotnet` project turns it into `-B`/`-L` linker arguments plus
  `-static-libgcc`. The sysroot has no GCC installation tree for clang to
  discover. `devtoolset*/lib/libgcc_s.so` is a linker script
  (`GROUP ( /lib64/libgcc_s.so.1 libgcc.a )`), and the harvest does not include
  `libgcc_s.so.1`, so `-lgcc_s` cannot be resolved from the sysroot.

The sysroot paths in `Build.cs` must match the defaults in
`Glibc217.cmake.*`. NativeAOT keeps its default linker and links its own
`libstdc++compat.a`, so the executable does not depend on `libstdc++`.

`PublishAotCompressed` compresses the published executable with UPX, which
removes its dynamic section. Running `nm` or `readelf` on the shipped file
proves nothing. `BuildDdDotnet` therefore writes a `upx -d` copy of the
published binary to `dd-dotnet-uncompressed/<rid>/dd-dotnet` under the artifacts
directory. Only the sysroot builds write it. `ValidateDdDotnetGlibcCompatibility`
and `ValidateDdDotnetMuslCompatibility` check that copy.

On Alpine with `UseHarvestedSysroot`, `BuildDdDotnet` sets `SysRoot` to
`/sysroot/<arch>-musl`, and the project adds only `-static-libgcc` (the
sysroot has no `libgcc_s.so.1`). Unlike the glibc sysroot, the musl sysroot
keeps Alpine's layout: with `--sysroot`, clang finds the musl start files in
`usr/lib` and the gcc folder `usr/lib/gcc/<arch>-alpine-linux-musl/12.2.1` by
itself, so no `-B`/`-L` is needed. The linker map of the x86_64 build lists only
sysroot files for the start files, `libc` and `libgcc`.
NativeAOT links with GNU `ld` (its default `LinkerFlavor` on Linux is `bfd`).
The executable links no shared library that needs `libgcc_s.so.1`, so it needs
no `--allow-shlib-undefined`.

## Refreshing the sysroot

Refresh both architectures together so their source and validation history
remain clear.

### 1. Produce the x86_64 harvest

From the repository root:

```bash
docker build \
  --platform linux/amd64 \
  --target harvest \
  --output type=local,dest=./glibc217-sysroot-out \
  --file tracer/build/_build/docker/glibc217-sysroot.harvest.dockerfile \
  tracer/build/_build/docker

tar -czf glibc217-sysroot-x86_64.tar.gz \
  -C ./glibc217-sysroot-out .
sha512sum glibc217-sysroot-x86_64.tar.gz
```

### 2. Produce the arm64 harvest

On an x86_64 host, install binfmt support first if it is not already present:

```bash
docker run --privileged --rm tonistiigi/binfmt --install arm64
```

Then build the arm64 harvest:

```bash
docker build \
  --platform linux/arm64 \
  --build-arg DEVTOOLSET_VERSION=10 \
  --target harvest \
  --output type=local,dest=./glibc217-sysroot-out-aarch64 \
  --file tracer/build/_build/docker/glibc217-sysroot.harvest.dockerfile \
  tracer/build/_build/docker

tar -czf glibc217-sysroot-aarch64.tar.gz \
  -C ./glibc217-sysroot-out-aarch64 .
sha512sum glibc217-sysroot-aarch64.tar.gz
```

### 3. Publish and pin the archives

Upload both archives to:

```text
https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/
```

The current archives are:

- `glibc217-sysroot-x86_64.tar.gz`
- `glibc217-sysroot-aarch64.tar.gz`

Upload a new archive under a new name (for example with the date,
`glibc217-sysroot-x86_64-<yyyymmdd>.tar.gz`), never over an existing one:
older commits pin the SHA-512 of the archive they download, and a build of
such a commit (a release branch, a bisect) fails the check if the bytes behind
its URL change. Update the file names and the architecture-specific
`SYSROOT_SHA512` values in `ubuntu.dockerfile`. A sysroot change is incomplete until the uploaded
archives, hashes, Docker image build, native validation, and old-distribution
runtime smoke test all agree.

### 4. Iterate without uploading

For local work on the glibc harvest, build the Ubuntu `base` stage with
`SkipSysrootFetch=true`, then mount the local output at the expected architecture path:

```bash
set -euo pipefail
sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"].strip())')

docker build \
  --platform linux/arm64 \
  --build-arg DOTNETSDK_VERSION="${sdk:?Missing sdk.version}" \
  --build-arg SkipSysrootFetch=true \
  --target base \
  --tag ubuntu217-local \
  --file tracer/build/_build/docker/ubuntu.dockerfile \
  tracer/build/_build

docker run --rm -it \
  --volume "$(pwd)/glibc217-sysroot-out-aarch64:/sysroot/aarch64-glibc217:ro" \
  --volume "$(pwd):/project" \
  --workdir /project \
  ubuntu217-local \
  bash
```

Use `/sysroot/x86_64-glibc217` for x86_64. The toolchain also accepts
`-DGLIBC217_SYSROOT=/path/to/sysroot` for direct CMake reproduction.

Inside the container, check the mounted sysroot. The native build and the
glibc validation are covered by the Nuke targets below:

```bash
SYSROOT=/sysroot/aarch64-glibc217

test -f "${SYSROOT}/usr/include/features.h"
test ! -e "${SYSROOT}/usr/include/sys/single_threaded.h"
```

Running the compiler with `-E -v`
must show the Clang resource directory, Developer Toolset C++ directories, and
`${SYSROOT}/usr/include`, but not Ubuntu `/usr/include`.

For the complete CI-equivalent path, build the managed loader and run the Nuke
native build, test, and validation targets in the same mounted container.

```bash
./tracer/build.sh \
  CompileManagedLoader \
  BuildNativeTracerHome \
  CompileTracerNativeTests \
  RunTracerNativeTests \
  BuildProfilerHome \
  CompileProfilerNativeTests \
  RunProfilerNativeTests \
  ValidateNativeTracerGlibcCompatibility \
  ValidateNativeProfilerGlibcCompatibility
```

Always use a clean CMake build directory after adding, removing, or changing a
toolchain file. CMake reads a toolchain only during the first configuration;
reusing an existing cache can silently retain the host linker settings. The
root `CMakeLists.txt` contains a guard for the common stale-cache case.

## musl sysroot

The musl artifacts will keep their musl floor with a frozen musl sysroot, the same
way the glibc artifacts use the glibc 2.17 sysroot. `alpine.dockerfile` fetches it and `Musl.cmake.<arch>` uses it.

The sysroot comes from the previous musl build bases. It is not always the
supported floor (`tracer/build/artifacts/requirements.json`):

| Architecture | Supported floor | Sysroot |
|---|---|---|
| x86_64 | Alpine 3.14 (musl 1.2.2) | Alpine 3.17 (musl 1.2.3) |
| aarch64 | Alpine 3.18 (musl 1.2.4) | Alpine 3.18 (musl 1.2.4) |

Both architectures are checked with the same undefined-symbol allowlist, the
Alpine 3.14 list in `Symbols.cs` (see [Validation](#validation)). On x86_64
the sysroot declares a few functions that musl 1.2.2 does not have (for example
`qsort_r` and `pthread_getname_np`): code or a configure probe that uses them
compiles and links, and only the allowlist check fails.

### Inputs

[`musl-sysroot.harvest.dockerfile`](../../tracer/build/_build/docker/musl-sysroot.harvest.dockerfile)
uses one base image per architecture, pinned by digest:

- x86_64: `alpine:3.17` (musl 1.2.3, gcc 12.2);
- aarch64: `alpine:3.18` (musl 1.2.4, gcc 12.2).

Other platforms are not supported. The harvest installs `musl-dev`,
`linux-headers`, `g++` and `libstdc++-dev`, and contains:

- `/usr/include`: musl, Linux and C++ (`/usr/include/c++/<gcc version>`) headers;
- `/lib/ld-musl-<arch>.so.1`, `/usr/lib/libc.so`, the musl start files and the
  other `musl-dev` archives;
- `libstdc++.a` and `libsupc++.a` in `/usr/lib`;
- `crtbegin*.o`, `crtend*.o`, `libgcc.a` and `libgcc_eh.a` in
  `/usr/lib/gcc/<arch>-alpine-linux-musl/<gcc version>/`, the path Alpine uses;
- `sysroot-packages.txt` (`apk info -v`) and `sysroot-info.txt` (base image,
  musl version, gcc triple and version).

Toolchain files that consume this sysroot should use a fixed gcc path, `usr/lib/gcc/<arch>-alpine-linux-musl/12.2.1`.
`sysroot-info.txt` records the triple and version to check it after a refresh.
`libgcc_s.so` is not harvested: the musl libraries link with `-static-libgcc`.

### Harvest

x86_64, from the repository root:

```bash
docker build \
  --platform linux/amd64 \
  --target harvest \
  --output type=local,dest=./musl-sysroot-out \
  --file tracer/build/_build/docker/musl-sysroot.harvest.dockerfile \
  tracer/build/_build/docker

chmod 0755 ./musl-sysroot-out
tar --owner=0 --group=0 --numeric-owner -czf musl-sysroot-x86_64.tar.gz -C ./musl-sysroot-out .
sha512sum musl-sysroot-x86_64.tar.gz
```

aarch64, on an arm64 host:

```bash
docker build \
  --platform linux/arm64 \
  --target harvest \
  --output type=local,dest=./musl-sysroot-out-aarch64 \
  --file tracer/build/_build/docker/musl-sysroot.harvest.dockerfile \
  tracer/build/_build/docker

chmod 0755 ./musl-sysroot-out-aarch64
tar --owner=0 --group=0 --numeric-owner -czf musl-sysroot-aarch64.tar.gz -C ./musl-sysroot-out-aarch64 .
sha512sum musl-sysroot-aarch64.tar.gz
```

Check `sysroot-packages.txt` for the expected `musl-<version>` line.

`docker build --output type=local` writes the files with the current user as
owner and a 0700 top folder: the `chmod` and the `tar` options store a
root-owned, readable archive without the harvesting user's IDs. The
current archives were created without them, so `alpine.dockerfile` extracts
with `--no-same-owner` and runs `chmod 0755` on the sysroot folder.

### Iterate without uploading

For example, on x86_64, mount the musl harvest from the previous step:

```bash
set -euo pipefail
sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"].strip())')
docker build \
  --build-arg DOTNETSDK_VERSION="${sdk:?Missing sdk.version}" \
  --build-arg SkipSysrootFetch=true \
  --target builder \
  --tag alpine-musl-local \
  --file tracer/build/_build/docker/alpine.dockerfile \
  tracer/build/_build

docker run --rm -it \
  --volume "$(pwd)/musl-sysroot-out:/sysroot/x86_64-musl:ro" \
  --volume "$(pwd):/project" \
  --workdir /project \
  alpine-musl-local bash
```

On arm64, mount `musl-sysroot-out-aarch64` at `/sysroot/aarch64-musl` instead.

### Publish and pin

Upload `musl-sysroot-x86_64.tar.gz` and `musl-sysroot-aarch64.tar.gz` to:

```text
https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/
```

Record each archive's SHA-512 and pin it in the build image that extracts the
sysroot. As for the glibc sysroot, a refresh uploads under a new name (for
example `musl-sysroot-x86_64-<yyyymmdd>.tar.gz`) and never overwrites an
existing archive: older commits pin the hash of the archive at their URL.

## Ubuntu Universal builder

The `universal-builder` stage of
[`ubuntu.dockerfile`](../../tracer/build/_build/docker/ubuntu.dockerfile)
shares Ubuntu 22.04, Clang 16.0.6 and the .NET SDK with `builder` and
`tester`, but does not fetch the glibc sysroot. It sets `UseHarvestedSysroot=true`
and `AsUniversal=true` to select `Universal.cmake.<arch>`. `IsAlpine=true`
is required for the musl target and output paths, not the build host.
The retained pre-switch image sets `AsUniversal` and `IsAlpine` without
`UseHarvestedSysroot` and still selects the Universal toolchain.

Run in Bash at the repository root on native x86_64 and aarch64 hosts.
By default the stage verifies the architecture-specific `16.0.6-r1`
archive against the pinned SHA-512 before extraction. Save each build's
results outside the checkout because the next `Clean` removes them.

```bash
set -euo pipefail
arch=$(uname -m)
case "$arch" in
  x86_64) cpu=x64; platform=linux/amd64 ;;
  aarch64) cpu=arm64; platform=linux/arm64 ;;
  *) echo "Unsupported architecture: $arch" >&2; exit 1 ;;
esac
sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"].strip())')
build=(docker buildx build --platform "$platform" --load --target universal-builder
       --build-arg DOTNETSDK_VERSION="${sdk:?Missing sdk.version}"
       --file tracer/build/_build/docker/ubuntu.dockerfile)
run=(docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -v "$PWD:/project" -w /project)
check=(dotnet /build/bin/Debug/_build.dll Clean BuildNativeLoader BuildNativeWrapper
       ExtractDebugInfoLinux ValidateNativeLoaderSnapshotTestsLinux ValidatePublishedUniversal)
rid=linux-musl-$cpu
results=$(mktemp -d)
echo "Universal results: $results"
capture() {
  local dest="$results/$1" image
  image=$(docker image inspect --format '{{.Id}}' "$2")
  shift 2
  mkdir "$dest"
  printf '%s\n' "$image" > "$dest/builder.id"
  "${run[@]}" --pull=never "$@" "$image" "${check[@]}" 2>&1 | tee "$dest/build.log"
  cp -a "artifacts/monitoring-home/$rid" "$dest/home"
  cp -a "artifacts/native-symbols/$rid" "$dest/symbols"
}
"${build[@]}" -t universal-ubuntu tracer/build/_build
capture fetched universal-ubuntu
```

For a local root, keep the same shell and set `extracted` to the absolute
path of the [verified extraction](#harvest-and-verify) for this CPU.
`capture` saves both binaries and their debug files before the next `Clean`.

```bash
mount=(-v "${extracted:?Set the extracted root}:/sysroot/$arch-none-linux-musl:ro")
"${build[@]}" --build-arg SkipSysrootFetch=true -t universal-mounted tracer/build/_build
capture mounted universal-mounted "${mount[@]}"
grep -Fx 'BUILD_UNIVERSAL_BINARIES:BOOL=ON' artifacts/native-obj/CMakeCache.txt
grep -E "^CMAKE_TOOLCHAIN_FILE:[^=]+=/project/build/cmake/Universal[.]cmake[.]$arch$" artifacts/native-obj/CMakeCache.txt
```

### Compare Universal outputs

Run on each CPU with the same checkout. For the Ubuntu cutover, set `control`
to the local image ID of the retained pre-switch builder with the matching
SDK. If archived, restore it with `docker image load --input "$archive"`.
For later upgrades, use the retained builder from the previous verified
release. Do not rebuild a control from a moving external image tag.
Use the same NUKE binaries for all three builds. The pre-switch image's
embedded NUKE passes the old CMake option, so mount the current build
from the fetched image read-only in the control.

Use GNU binutils and Python 3 on the native host. Compare symbol names and
types (including undefined imports), not addresses. Explain size differences;
the compiler and runtime archives can change the bytes without changing the ABI.

```bash
mkdir "$results/nuke"
"${run[@]}" --pull=never "$(<"$results/fetched/builder.id")" \
  tar -C /build/bin/Debug -cf - . | tar -C "$results/nuke" -xf -
capture control "${control:?Set the retained builder image ID}" -v "$results/nuke:/build/bin/Debug:ro"
LC_ALL=C python3 - "$results" <<'PY'
from pathlib import Path
from subprocess import check_output
import struct, sys, zlib

for name in ("Datadog.Trace.ClrProfiler.Native", "Datadog.Linux.ApiWrapper.x64"):
    for mode in ("control", "fetched", "mounted"):
        build = Path(sys.argv[1]) / mode
        so = build / "home" / (name + ".so")
        debug = build / "symbols" / (name + ".debug")
        symbols = check_output(["nm", "-DP", "--with-symbol-versions", so], text=True)
        interface = sorted(line.split()[:2] for line in symbols.splitlines())
        dynamic = check_output(["readelf", "-dW", so], text=True)
        if any(tag in dynamic for tag in ("(NEEDED)", "(RPATH)", "(RUNPATH)")):
            sys.exit(f"{so}: unexpected dependency or search path")
        link = check_output(["objcopy", "--dump-section", ".gnu_debuglink=/dev/stdout", so, "/dev/null"])
        filename = debug.name.encode() + b"\0"
        expected = filename.ljust((len(filename) + 3) & ~3, b"\0") + struct.pack("<I", zlib.crc32(debug.read_bytes()))
        if link != expected:
            sys.exit(f"{so}: wrong debug filename or CRC")
        if mode == "control":
            control, size = interface, so.stat().st_size
        if not interface or interface != control:
            sys.exit(f"{so}: imports or exports differ from control")
        print(so, so.stat().st_size, "bytes, delta", so.stat().st_size - size)
PY
```

### Check Universal headers and runtimes

Clang can prefer Ubuntu's adjacent libc++ headers even with `--sysroot`.
This probe uses the actual [toolchain](../../build/cmake/Universal.cmake.common).
It checks the selected `__config_site`, traces the shared link and runs a
C++ exception and a thread-local destructor under the target musl loader.
For the local path, replace `universal-ubuntu` with `"${mount[@]}" universal-mounted`.

```bash
"${run[@]}" -i universal-ubuntu bash -seuo pipefail <<'BASH'
arch=$(uname -m)
root=/sysroot/$arch-none-linux-musl
cd "$(mktemp -d)"
cat > CMakeLists.txt <<'CMAKE'
cmake_minimum_required(VERSION 3.13)
project(probe C CXX)
add_library(probe SHARED probe.cpp)
target_compile_options(probe PRIVATE -H)
target_link_options(probe PRIVATE -Wl,-t -Wl,-z,defs)
add_executable(check main.c)
target_link_libraries(check PRIVATE probe)
CMAKE
cat > probe.cpp <<'CPP'
#include <pthread.h>
#include <stdexcept>
static int destroyed;
struct Guard { ~Guard() { ++destroyed; } };
static void* worker(void*) {
    thread_local Guard guard;
    (void)guard;
    try { throw std::runtime_error("probe"); }
    catch (const std::runtime_error&) { return nullptr; }
}
extern "C" int probe() {
    pthread_t thread;
    return pthread_create(&thread, nullptr, worker, nullptr) ||
           pthread_join(thread, nullptr) || destroyed != 1;
}
CPP
echo 'int probe(void); int main(void) { return probe(); }' > main.c
cmake -S . -B out -DCMAKE_TOOLCHAIN_FILE="/project/build/cmake/Universal.cmake.$arch"
cmake --build out 2>&1 | tee build.log
grep -F "$root/usr/include/c++/v1/__config_site" build.log
if grep -E '^\.+ /usr/.*c\+\+/' build.log; then exit 1; fi
grep -F "$root/usr/lib/libc++.a(cxa_thread_atexit.cpp.o)" build.log
"$root/lib/ld-musl-$arch.so.1" --library-path "$PWD/out:$root/lib" out/check
BASH
```

Expect exit code zero. The link trace must show target startup objects,
static C++ runtime members and target `libc.so`, not Ubuntu libraries.

### Check Universal failures

Keep the same shell. First check that NUKE accepts all three flags together
and skips both ordinary NativeAOT checks. The remaining cases must fail for
the stated reason. Use a private copy for partial mounts; never edit the
verified root.

```bash
"${run[@]}" -e AsUniversal=true -e IsAlpine=true -e UseHarvestedSysroot=true \
  universal-mounted dotnet /build/bin/Debug/_build.dll Info \
  ValidateDdDotnetGlibcCompatibility ValidateDdDotnetMuslCompatibility
expect_failure() {
  local diagnostic=$1
  shift
  if "$@" >"$results/error.log" 2>&1; then echo "Unexpected success: $diagnostic"; exit 1; fi
  grep -F "$diagnostic" "$results/error.log" || { cat "$results/error.log"; exit 1; }
}
expect_failure 'AsUniversal requires IsAlpine=true' \
  "${run[@]}" -e AsUniversal=true -e IsAlpine=false universal-mounted dotnet /build/bin/Debug/_build.dll Info
root="/sysroot/$arch-none-linux-musl"
configure=(universal-mounted cmake -S /project -B /tmp/build)
expect_failure 'BUILD_UNIVERSAL_BINARIES=ON requires the Universal toolchain' \
  "${run[@]}" "${configure[@]}" -DBUILD_UNIVERSAL_BINARIES=ON
configure+=(-DCMAKE_TOOLCHAIN_FILE="/project/build/cmake/Universal.cmake.$arch")
expect_failure 'The Universal toolchain requires BUILD_UNIVERSAL_BINARIES=ON' \
  "${run[@]}" "${mount[@]}" "${configure[@]}" -DBUILD_UNIVERSAL_BINARIES=OFF
configure+=(-DBUILD_UNIVERSAL_BINARIES=ON)
expect_failure 'Missing Universal input:' "${run[@]}" "${configure[@]}"
partial=$(mktemp -d "$results/partial.XXXXXXXX")
cp -a "$extracted/." "$partial/"
for input in usr/lib/libdl.a usr/lib/libpthread.a usr/include/dlfcn.h usr/include/pthread.h; do
  mv "$partial/$input" "$partial/omitted"
  expect_failure "$root/$input" "${run[@]}" -v "$partial:$root:ro" "${configure[@]}"
  mv "$partial/omitted" "$partial/$input"
done
```

Exercise the Dockerfile's actual fetch command offline. Substitute a bad
download and make any call to `tar` visible, even if extraction would fail.

```bash
fetch=$(sed -n '/^FROM common AS universal-builder$/,$p' tracer/build/_build/docker/ubuntu.dockerfile |
        sed -n '/^ARG SkipSysrootFetch=false$/,/^$/p' |
        sed '1d; s/^RUN //; s|/sysroot/|./sysroot/|g')
test -n "$fetch"
for test_arch in unsupported "$arch"; do
  diagnostic="Unsupported architecture: $test_arch"
  if [[ $test_arch == "$arch" ]]; then diagnostic='universal.tar.gz: FAILED'; fi
  expect_failure "$diagnostic" "${run[@]}" --network none -w /tmp \
    -e CPU="$test_arch" -e SkipSysrootFetch=false -e LC_ALL=C universal-mounted sh -c '
      uname() { echo "$CPU"; }
      curl() { echo corrupt > universal.tar.gz; }
      tar() { echo "Unexpected extraction"; exit 1; }
    '"$fetch"
  if grep -F 'Unexpected extraction' "$results/error.log"; then exit 1; fi
done
```

## Universal sysroot

The [harvest recipe](../../tracer/build/_build/docker/universal-sysroot.harvest.dockerfile)
packages musl and builds the LLVM runtimes for the loader and API wrapper.
The previous `datadog/libddwaf:toolchain` image supplied both the compiler
and target files. The Ubuntu stage instead verifies an architecture-specific
archive from this recipe. It does not use Alpine's ordinary GCC-based sysroot.

The `*-none-linux-musl` toolchains use `-nodefaultlibs` and `-Wl,-Bstatic`
to link libc++, libc++abi, LLVM libunwind and compiler-rt builtins from the
sysroot. `-Wl,-Bdynamic -lc` switches back to dynamic linking for libc.
The loader also links [compatibility shims](../../shared/src/glibc-compat/glibc-compat.c)
for differences such as `strerror_r` and the versioned `stat` entry points.
At publication, `patchelf` removes `libc.musl-<arch>.so.1` from `DT_NEEDED`
and removes the build-time sysroot search path from both libraries. A glibc
process must not load musl alongside its own libc. The imports still have to
resolve in the host process. A clean dependency list cannot prove that the
host exports the right functions or that they behave as expected.

Run the harvest and validation from the root of a clean checkout in one Bash
session per native Linux host, using the same commit and revision on both.

### Universal sysroot archive names

Use `universal-<llvm-version>-r<N>-<arch>.tar.gz`, for example
`universal-16.0.6-r1-x86_64.tar.gz`. The architecture is `x86_64` or `aarch64`.
The LLVM version is the release used to build libc++, libc++abi and libunwind.
See the `source` URL in `sysroot-manifest.txt`.

Start at `r1` for each LLVM release, independent of Alpine's APK revisions.
Increment the sysroot revision when inputs or build flags change. Both
`16.0.6-r1` archives already exist. Choose an unused revision for the pair
(`r2` below is an example). Never overwrite a published archive.

### Harvest and verify

```bash
set -euo pipefail
sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"].strip())')
: "${sdk:?Missing sdk.version}"
arch=$(uname -m)
case "$arch" in
  x86_64) platform=linux/amd64 ;;
  aarch64) platform=linux/arm64 ;;
  *) echo "Unsupported architecture: $arch" >&2; exit 1 ;;
esac

llvm=16.0.6
revision=r2
name="universal-$llvm-$revision-$arch.tar.gz"
out=$(mktemp -d)
checksum="$out/$name.sha512"
echo "Keep this checksum file: $checksum"
git rev-parse HEAD > "$out/commit"
printf '%s\n' "$sdk" > "$out/sdk-version"
docker buildx build --platform "$platform" --target harvest \
  --output "type=local,dest=$out/harvest" \
  --file tracer/build/_build/docker/universal-sysroot.harvest.dockerfile \
  tracer/build/_build/docker

chmod 0755 "$out/harvest"
tar --owner=0 --group=0 --numeric-owner -czf "$out/$name" -C "$out/harvest" .
extracted=$(mktemp -d "$out/extracted.XXXXXXXX")
(
  cd "$out"
  sha512sum "$name" | tee "$checksum"
  tar -xzf "$name" -C "$extracted"
  cd "$extracted"
  sha256sum --check --quiet SHA256SUMS
  cmp sysroot-manifest.txt ../harvest/sysroot-manifest.txt
  grep -Fx "platform=$platform" sysroot-manifest.txt
  grep -F "llvmorg-$llvm/" sysroot-manifest.txt
  diff -r --no-dereference ../harvest .
  find . -type l -print0 | while IFS= read -r -d '' link; do
    target=$(readlink "$link")
    resolved=$(realpath -e "$link")
    [[ $target != /* && $resolved == "$PWD/"* ]] || { echo "Invalid link: $link" >&2; exit 1; }
  done
)
```

The archive root must contain `lib`, `usr`, `sysroot-manifest.txt` and
`SHA256SUMS` directly. Review the target, package versions, flags and relative
links in the manifest. The recipe rejects paths that climb above the root or
traverse a directory symlink. The extraction check verifies that links still
resolve inside the root under a different directory name.

### Validate both architectures

Follow [Ubuntu Universal builder](#ubuntu-universal-builder) with the pinned
root and the local harvest. [Compare Universal outputs](#compare-universal-outputs)
against the retained control. Run the header and runtime probe on both paths.
Keep the builder images for replay with `docker image load`: a local image
ID is not a registry digest.

```bash
docker image save --output "$results/builders.tar" \
  "$(<"$results/control/builder.id")" "$(<"$results/fetched/builder.id")" \
  "$(<"$results/mounted/builder.id")"
```

Require the loader and wrapper symbol snapshots and `ValidatePublishedUniversal`
to pass on both hosts. Inspect `control`, `fetched` and `mounted` using the
[final-file checks](#check-the-universal-packages) below. Explain any change
in imports, exports, dependencies or size before publishing.

### Publish once

Only after **both architectures pass**, use an authorized Azure CLI session on
each host. Keep the original `.sha512` file for each archive. In a fresh shell,
set `checksum` to the absolute path printed during the harvest.

```bash
(
  set -euo pipefail
  name=$(basename "${checksum:?Set checksum to the original .sha512 path}" .sha512)
  cd "$(dirname "$checksum")"
  sha512sum --check "$checksum"
  az storage blob upload --auth-mode login --account-name apmdotnetbuildstorage \
    --container-name build-dependencies --name "$name" --file "$name" \
    --overwrite false --if-none-match '*'
)
```

### Verify a published archive

Retry this step independently, without repeating the upload. In a fresh Bash
session, set `checksum` to the absolute path of the **pre-upload** `.sha512`
file. Each attempt downloads into a new directory.

```bash
(
  set -euo pipefail
  name=$(basename "${checksum:?Set checksum to the original .sha512 path}" .sha512)
  url="https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/$name"
  download=$(mktemp -d)
  cd "$download"
  curl -fsSL "$url" --output "$name"
  sha512sum --check "$checksum"
  echo "$url"
)
```

For each architecture, record the verified URL, SHA-512, manifest, git commit,
SDK version, builder image ID and validation results. In `ubuntu.dockerfile`,
update the `universal-16.0.6-r1-${ARCH}.tar.gz` URL and **both** architecture
cases for `SYSROOT_SHA512` in `universal-builder` using the pre-upload hashes.
In the original session on each host, rebuild with the new pins and no mount:

```bash
"${build[@]}" -t universal-published tracer/build/_build
capture published universal-published
diff -r "$results/mounted/home" "$results/published/home"
diff -r "$results/mounted/symbols" "$results/published/symbols"
```

For the same inputs and build paths expect no differences. Investigate any
change before accepting the new pins.

## Upgrading Clang and LLVM

The current compiler and Universal runtimes are **16.0.6**. A patch release
does not automatically require rebuilding the whole runtime. For a new major
version, prefer matching libc++ headers and archives, libc++abi, LLVM
libunwind and compiler-rt builtins. Old headers can trigger new diagnostics;
old builtins can lack helpers emitted by a new compiler. Conversely, new
runtimes can introduce libc imports, allocation behavior or thread-local
storage (TLS) relocations that the supported hosts cannot handle. Keep musl,
Linux headers, the glibc floor and the GCC startup and runtime roots fixed
unless a separate compatibility change is justified.

1. Audit `llvm.sh 16 all`, the compiler and clang-tidy links and version checks
   in `ubuntu.dockerfile`. Check `clang --version`, `clang++ --version`,
   `clang -print-resource-dir` and `ld.lld-16 --version` in the loaded image.
   The installer selects a major version, not an exact patch. Align Clang's
   resource headers, LLD and LLVM tools. Both `Universal.cmake.<arch>` files
   include `Universal.cmake.common`. Check its `llvm-ar-16`, `llvm-nm-16`
   and `llvm-ranlib-16` paths and its `-fuse-ld=lld-16` flag. Check the same
   linker flag in both `Glibc217.cmake.*` files. Review the
   `-stdlib=libc++`, `-rtlib=compiler-rt`, `-unwindlib=libunwind` and
   `-resource-dir` flags. Check native `strip`, `objcopy`, `readelf`, `nm`
   and `patchelf` separately.
2. In the harvest recipe, verify the new LLVM source URL and SHA-512, the
   `clang16` and `compiler-rt` packages, both builtins hashes and the
   `usr/lib/clang/16/lib/linux` paths. Check the `libclang_rt.builtins.a`
   link. The sysroot's `usr/lib/resource_dir` points to GCC startup objects,
   **not** Clang's resource headers. Trace `crtbeginS.o` and `crtendS.o`.
3. Review the recipe's `LLVM_ENABLE_RUNTIMES`, `LIBCXX*` and `LIBUNWIND*`
   options and generated `__config_site`. Check that
   `_LIBCPP_HAS_NO_C11_ALIGNED_ALLOC` still prevents an unsupported
   `aligned_alloc` import. Exercise aligned allocation, exceptions and stack
   unwinding. Keep libc++abi on the LLVM unwinder, not the profiler's
   separate libunwind build. Link the static archives into the shared libraries with
   position-independent code. Test thread-local destructors: local-exec TLS
   relocations such as `R_X86_64_TPOFF32` and `R_AARCH64_TLSLE_*` cannot be
   used there. Check the loader's `-flto` link with matching bitcode tools.
4. On **each** native CPU, start three clean builds from the same product
   sources: current tools/current root (control), new tools/current root
   (diagnosis only), then new tools/new matching root (release candidate).
   Keep the first root pinned while testing new tools; mount the new harvest
   for the third build. Save separate results. Replay actual compile commands
   with `-E -v` and link commands with `-Wl,-t`. Compare include order, startup
   objects, archive paths, snapshots, imports, exports, dynamic dependencies,
   search paths, sizes, debug links and all old/current runtime results.
5. If shared tools change, audit `ubuntu_debug.dockerfile`, `alpine.dockerfile`,
   `alpine_debug.dockerfile`, `Musl.cmake.common` and the profiler static
   analysis job. Alpine uses GNU `ld`, not Ubuntu's LLD. Rebuild the normal
   builders and testers; rerun tracer and profiler native tests and both
   libc compatibility checks, including the separate NativeAOT `dd-dotnet`
   checks, on both CPUs.

Publish matching roots under unused immutable names only after validation.
Keep the previous pair. Update or revert the tool pins, flags, paths and both
archive names and hashes together. Never release the diagnostic combination.

## Validation

Compatibility is established in layers. No single check proves all of them.

### Native build and unit tests

The Ubuntu jobs compile the tracer and profiler native tests with the same
toolchain used by the corresponding library. These tests prove that the
libraries build and work on the Ubuntu build image.

They do not prove that the libraries load on glibc 2.17.

### glibc symbol-version check

`ValidateNativeTracerGlibcCompatibility` and
`ValidateNativeProfilerGlibcCompatibility` call `nm --with-symbol-versions -D`
through
[`NativeValidationHelper`](../../tracer/build/_build/NativeValidation/NativeValidationHelper.cs).
The current implementation rejects imported `GLIBC_*` versions above the
configured compatibility ceiling. The ceiling for the Datadog-built tracer and
profiler libraries is 2.17; requiring an older version is valid. It also rejects
`GLIBC_PRIVATE` requirements and reports the offending symbols.

This catches a common regression: compiling or linking code that introduces a
reference such as `function@GLIBC_2.18`.

The check does not currently:

- validate every `DT_NEEDED` library against a CentOS 7 installation;
- apply a version policy to `GLIBCXX_*`, `CXXABI_*`, or `GCC_*`;
- snapshot undefined symbols for the glibc artifacts;
- detect API or structure-layout assumptions introduced solely by newer C
  headers;
- execute the library with the glibc 2.17 runtime.

Undefined-symbol snapshots are currently applied on the Alpine path, not as
part of the glibc ceiling check.

### Profiler runtime search path

`ValidateNativeProfilerGlibcCompatibility` also inspects the profiler's dynamic
section with `readelf`. It requires exactly one RPATH/RUNPATH entry whose value
is `$ORIGIN`. This ensures `libdatadog_profiling.so` is loaded from beside the
profiler without preserving a temporary CMake build directory.

### `dd-dotnet` executable

`ValidateDdDotnetGlibcCompatibility` runs after `BuildDdDotnet` in the
non-musl `build_dd_dotnet_linux*` jobs. On the uncompressed copy it:

- applies the same glibc 2.17 ceiling and `GLIBC_PRIVATE` and
  `__libc_single_threaded` checks used for the native libraries;
- allows only `libc.so.6`, `libdl.so.2`, `libm.so.6`, `libpthread.so.0`,
  `librt.so.1` and the architecture's dynamic loader as `DT_NEEDED` entries;
- requires the program interpreter `/lib64/ld-linux-x86-64.so.2` (x64) or
  `/lib/ld-linux-aarch64.so.1` (arm64).

`ValidateDdDotnetMuslCompatibility` runs in the Alpine legs of the same jobs.
On the uncompressed copy it:

- checks the undefined symbols against the musl part of the Alpine 3.14
  allowlist only (no libgcc symbol, no `ddog_`/`blaze_` exemption: dd-dotnet
  only depends on libc), without a snapshot (the NativeAOT runtime's symbols
  change with the .NET SDK);
- allows only `libc.musl-<arch>.so.1` as `DT_NEEDED` entry;
- requires the program interpreter `/lib/ld-musl-<arch>.so.1`.

### Check the Universal packages

Before approval, require successful `build_linux_universal`,
`build_arm64_universal`, `package_linux` and `package_arm64` stages, including
both package jobs per CPU, for the same PR commit. Record the build and job
links, source and merge commits, artifact names and checksums. A skipped job
or a local build is not evidence that the packages passed.

Set `cpu` to `x64` or `arm64`. Set `home` and `symbols` to the extracted
`linux-universal-home-linux-$cpu` and `linux-universal-symbols-linux-$cpu`
directories (or the saved `home` and `symbols` for a local build). For CI,
unpack the default and musl-only tarballs from `linux-packages-linux-$cpu`
and `linux-packages-linux-musl-$cpu` into separate empty directories named
by `combined` and `musl`. Do not compare only the two hard links in one tar.

```bash
set -euo pipefail
loader=Datadog.Trace.ClrProfiler.Native.so
wrapper=Datadog.Linux.ApiWrapper.x64.so  # also on arm64
for file in "$loader" "$wrapper"; do
  so="$home/$file"
  debug="${file%.so}.debug"
  test -s "$symbols/$debug"
  readelf -h -d -V -lW "$so"
  nm -D --with-symbol-versions "$so"
  readelf -p .gnu_debuglink "$so" | grep -F "$debug"
  crc=$(LC_ALL=C readelf -wN -wk "$so" | awk '/CRC value:/ {print $NF}')
  python3 -c 'import sys, zlib
sys.exit(int(sys.argv[1], 16) != zlib.crc32(open(sys.argv[2], "rb").read()))' "$crc" "$symbols/$debug"
  stat -c '%n %s bytes' "$so" "$symbols/$debug"
done
test -s "$home/loader.conf"
```

Expect little-endian ELF64 shared objects for the right CPU. Reject versioned
imports, `__libc_single_threaded`, `NEEDED`, `FILTER`, `AUXILIARY`, `RPATH`
and `RUNPATH`. The debug link's name and CRC must match the `.debug` file.
`ExtractDebugInfoLinux` saves the debug data before
stripping and adds the link afterwards. For CI, compare the final files:

```bash
for file in "$loader" "$wrapper" loader.conf; do
  cmp "$home/$file" "$combined/linux-$cpu/$file"
  cmp "$combined/linux-$cpu/$file" "$combined/linux-musl-$cpu/$file"
  cmp "$combined/linux-$cpu/$file" "$musl/linux-musl-$cpu/$file"
done
for package in "$combined" "$musl"; do
  cmp "$home/$loader" "$package/$loader"
  cmp "$home/$wrapper" "$package/continuousprofiler/$wrapper"
done

python3 - "$home" "$combined" "$musl" "$cpu" <<'PY'
from pathlib import Path
import re, sys

home, combined, musl = map(Path, sys.argv[1:4])
cpu = sys.argv[4]
source = (home / "loader.conf").read_bytes()
expected = re.sub(rb";(linux-.*?);\./Datadog\.", rb";\1;./\1/Datadog.", source)
rows = [line.split(";") for line in source.decode().splitlines()]
glibc_rid, musl_rid = f"linux-{cpu}", f"linux-musl-{cpu}"
for package, rids in ((combined, [glibc_rid, musl_rid]), (musl, [musl_rid])):
    if (package / "loader.conf").read_bytes() != expected:
        sys.exit(f"Incorrect root loader.conf in {package}")
    for rid in rids:
        for component in ("Tracer", "Profiler"):
            lib = f"Datadog.{component}.Native.so"
            entries = [r for r in rows if len(r) >= 3 and r[0] == component.upper() and r[2] == rid]
            if len(entries) != 1 or entries[0][3:] != [f"./{lib}"] or not (package / rid / lib).is_file():
                sys.exit(f"Missing or incorrect {component} entry or file: {package}/{rid}/{lib}")
PY
```

All comparisons must be silent. `PrepareMonitoringHomeLinuxForPackaging`
rewrites every Linux path in the root `loader.conf`, even for platforms not
shipped in that package. Check the complete rewrite in both packages, then
verify the relative entries and files for each platform actually shipped.

### Old-distribution runtime smoke tests

[`SmokeTestScenarios.cs`](../../tracer/build/_build/SmokeTests/SmokeTestScenarios.cs)
contains CentOS 7 installer scenarios. They install the packaged artifacts and
run applications inside CentOS 7 images. This is the strongest existing
end-to-end evidence that the combined package loads on the target runtime.

These scenarios are not a substitute for the ELF checks, and they may not run
on every pull request. A sysroot, toolchain, or native dependency change should
explicitly run at least one relevant CentOS 7 scenario. See
[Run smoke tests locally](CI/RunSmokeTestsLocally.md).

For Universal, run these installer scenarios on the native CPU. Set `packages`
to the directory containing just that job's installers, not the unpacked home.
Run each scenario separately and retain `artifacts/build_data` before the next
one replaces its logs and snapshots.

```bash
./tracer/build.sh RunArtifactSmokeTests CheckSmokeTestsForErrors \
  -SmokeTestCategory "$category" -SmokeTestScenario "$scenario" --Artifacts "$packages"
```

- `LinuxX64Installer`: `centos_7-6_0`, `ubuntu_10_0-noble`,
  `alpine_6_0-alpine3_14`, `alpine_11_0-alpine3_24`.
- `LinuxArm64Installer`: `ubuntu_6_0-bullseye-slim`, `ubuntu_10_0-noble`,
  `alpine_6_0-alpine3_18`, `alpine_11_0-alpine3_24`. These Alpine scenarios
  use the combined arm64 tar.
- `LinuxMuslInstaller`: `alpine_musl_6_0-alpine3_14` and
  `alpine_musl_11_0-alpine3_24` use the separate x64 musl tar.

Record the image digest, `uname -m`, `/etc/os-release`, `dotnet --info` and
`getconf GNU_LIBC_VERSION` (glibc) or `ldd --version` (musl) inside each
fixture. Require the application attachment check, trace snapshots and
profile receipt. Neither an exit code nor the image tag proves compatibility.

The older arm64 glibc scenario uses Debian Bullseye despite the `ubuntu_`
prefix. Require loader activation and the wrapper tests below on Bullseye
and Noble. Only the arm64 glibc 2.17 runtime fixture is deferred
([PROF-17357](https://datadoghq.atlassian.net/browse/PROF-17357)). Keep the
static glibc checks; neither distribution proves arm64 floor coverage.

To test a separate native fixture, first verify its CPU, libc and compatible
ASP.NET Core runtime. Publish `tracer/test/test-applications/regression/AspNetCoreSmokeTest` for
that runtime, for example with `dotnet publish -c Release -f net6.0` inside
the project directory. Install the same candidate package in `/opt/datadog`.
From the published application directory in the fixture, run:

```bash
export CORECLR_ENABLE_PROFILING=1 CORECLR_PROFILER='{846F5F1C-F9AE-4B07-969E-05C26BC060D8}'
export DD_DOTNET_TRACER_HOME=/opt/datadog DD_TRACE_DEBUG=1
export CORECLR_PROFILER_PATH=/opt/datadog/Datadog.Trace.ClrProfiler.Native.so
export DD_PROFILING_ENABLED=1 DD_INTERNAL_PROFILING_ENABLED_ARM64=1
export DD_TRACE_AGENT_URL=http://test-agent:8126  # use the fixture's agent address
LD_PRELOAD=/opt/datadog/continuousprofiler/Datadog.Linux.ApiWrapper.x64.so \
  dotnet AspNetCoreSmokeTest.dll
```

Check the loader and tracer logs, `Request sent successfully` and the
resulting trace and profile at the agent.

On **each** runtime, also exercise the packaged wrapper directly. Build the
test executable with `Clean CompileNativeWrapper CompileNativeWrapperNativeTests`
in the matching ordinary Ubuntu or Alpine builder. Copy
`artifacts/profiler-build/bin/Datadog.Linux.ApiWrapper.Tests/Datadog.Linux.ApiWrapper.Tests`
into the fixture. Preload the **installed** wrapper, not the one compiled
alongside the tests:

```bash
LD_PRELOAD=/opt/datadog/continuousprofiler/Datadog.Linux.ApiWrapper.x64.so \
  ./Datadog.Linux.ApiWrapper.Tests \
  --gtest_filter='*CheckIfFirstResolvedByDynamicLoader*:*CallLargeFileFunctions'
```

Require both tests to run and pass. They verify symbol ownership and exercise
`open64` and `__xstat64` on `/proc/self/exe`. On Alpine 3.24, musl no longer
exports those names; the wrapper must fall back to the base functions.

### Manual ELF inspection

When a compatibility issue is suspected, inspect the final packaged library,
not only an intermediate static archive:

```bash
nm --with-symbol-versions -D Datadog.Tracer.Native.so
readelf --version-info Datadog.Tracer.Native.so
readelf --dynamic Datadog.Tracer.Native.so
readelf --program-headers Datadog.Tracer.Native.so
```

Repeat for `Datadog.Profiler.Native.so`. Check for:

- a `GLIBC_*` requirement newer than 2.17;
- unexpected `GLIBC_PRIVATE`, `GLIBCXX_*`, `CXXABI_*`, or `GCC_*` needs;
- unexpected dynamic dependencies;
- RPATH or RUNPATH entries that refer to build-machine paths;
- executable-stack or other unexpected ELF program-header flags.

Use `-Wl,-verbose`, `-Wl,--trace`, or the equivalent lld options when the
problem is which archive or shared object the linker selected.

## Test images and old .NET runtimes

The `tester` images of `ubuntu.dockerfile` and `alpine.dockerfile` run
netcoreapp3.x and net5.0 tests on recent distributions. These runtimes need
libraries and names that the distributions dropped:

- **OpenSSL 1.1.** netcoreapp3.x and net5.0 only load OpenSSL 1.1.
  - Ubuntu 22.04 ships OpenSSL 3 only: `ubuntu.dockerfile` installs
    `libssl1.1_1.1.1f-1ubuntu2.24` from the Ubuntu security (amd64) or ports
    (arm64) pool, pinned by SHA-256.
  - Alpine 3.24 ships OpenSSL 3 only: `alpine.dockerfile` installs
    `libcrypto1.1`, `libssl1.1` and `openssl1.1-compat` (`1.1.1u-r1`) from the
    Alpine 3.18 community repository for the image architecture, pinned by
    SHA-256. Alpine's `ca-certificates-bundle` links `/etc/ssl1.1/cert.pem` and
    `/etc/ssl1.1/certs` to the system CA store; the image checks they exist.
- **`openssl.cnf`.** Ubuntu's `/etc/ssl/openssl.cnf` is OpenSSL 3 style. Its
  `providers = provider_sect` line makes OpenSSL 1.1 fail with `unknown module
  name`, so `ubuntu.dockerfile` removes it and fails the build if the line
  changes. On Alpine, OpenSSL 1.1 reads its own `/etc/ssl1.1/openssl.cnf`:
  `alpine.dockerfile` fails the build if that file mentions `providers`.
- **`libldap-2.4.so.2`.** System.DirectoryServices.Protocols 6.x and 7.x
  load `libldap-2.4.so.2` by name. Both distributions ship OpenLDAP 2.5 or 2.6
  under another name, with a compatible client API: both images add a
  `libldap-2.4.so.2` link.
- **`libdl.so`.** Grpc.Core 2.29 and 2.30 load the unversioned `libdl.so`.
  glibc 2.34 merged libdl into libc, and Ubuntu 22.04 only ships `libdl.a`:
  `ubuntu.dockerfile` links `libdl.so` to `libdl.so.2`. `alpine.dockerfile`
  does not add it.
- **RID graph.** The hosts of netcoreapp3.1, net5.0 and net6.0 don't know
  Alpine 3.24 and fall back to the glibc `linux-<arch>` RID, so they skip the
  `linux-musl` native assets. The Alpine `tester` image sets
  `DOTNET_RUNTIME_ID=linux-musl-<arch>` (one stage per `TARGETARCH`).

## Known risks and follow-ups

The items below should be reviewed before treating the sysroot as a hermetic
cross-toolchain.

### Target header age

The build uses CentOS 7 glibc and kernel headers. This removes host-header ABI
drift, but it also means APIs, constants, and kernel definitions added after
that baseline are intentionally unavailable at compile time.

When newer native code is introduced:

1. keep the glibc symbol check mandatory;
2. run a CentOS 7 package smoke test for native/toolchain changes;
3. add focused runtime tests for APIs affected by conditional header features;
4. use explicit syscall or compatibility implementations only when their
   runtime semantics on the supported kernel baseline are understood.

### Harvest reproducibility

A pinned SHA-512 verifies a retained archive, not a rebuild. The glibc harvest
records RPM versions but depends on the CentOS image and vault. The musl and
Universal recipes use live Alpine indexes. Even pinned APKs can disappear,
and an installed-package manifest does not freeze transitive dependencies.

For example, the Alpine 3.18 indexes no longer listed `musl-dev-1.2.4-r2`
for either CPU. We approved and tested `musl` and `musl-dev` `1.2.4-r3` on
both CPUs for Universal. These APK revisions are unrelated to archive `r1`.

If an input disappears, stop. Recover the trusted input or review any
substitution, then revalidate both CPUs before publishing a new immutable
revision. A future option is to retain checksum-verified APK snapshots per
architecture, including transitive dependencies, and install them offline
with signature checks enabled.

### Tests do not run on the libc floor

The sysroot and the symbol checks guarantee which libc symbols the binaries
need. The native, unit, and integration tests run on the libc of the build or
test image, not on the floor:

- glibc: glibc 2.35 (Ubuntu 22.04), floor 2.17;
- musl: musl 1.2.6 (Alpine 3.24), floor 1.2.2 (Alpine 3.14) on x86_64 and
  1.2.4 (Alpine 3.18) on aarch64 (see [musl sysroot](#musl-sysroot)).

A behavior that differs only on the floor libc is not caught by these tests.
Only the smoke tests on old distributions (CentOS 7, old Alpine images) and the
load checks run the binaries on the floor.

### Linkers and `libgcc_s.so.1`

The prebuilt `libdatadog_profiling.so` needs `libgcc_s.so.1`, which neither
sysroot contains. The glibc path links with `lld-16`, which skips checking a
shared library whose dependencies it cannot load, so no flag is needed there.
The musl path links with GNU `ld` (Alpine 3.22 and later do not package
`lld16`), which needs `--allow-shlib-undefined` on executables for the same
result.

When the Alpine build moves to a newer clang/LLVM, switch the musl toolchain
from GNU `ld` to the matching `lld`, as the glibc path does, and check whether
`--allow-shlib-undefined` is still needed.

### Mixed package provenance

Ubuntu and Alpine supply their own tracer and profiler. Both package jobs
restore the same Universal home for their CPU into `linux-<cpu>` or
`linux-musl-<cpu>`. `ZipMonitoringHomeLinux` hard-links the loader, wrapper
and platform `loader.conf` into both directories in the combined tarball.
The musl-only tarball comes from the other job. The symbols archive repeats
each CPU's Universal debug files under both platform directories.

`dd-dotnet` is built in its own jobs. It uses the same sysroots but a
separate NativeAOT link path, so changes to the CMake toolchain files do not
apply to it, and the reverse is also true.

## Troubleshooting

### Universal fails to link or load

Check the archive digest and target triple, then rebuild from a clean CMake
directory. The include trace must use the sysroot's `usr/include/c++/v1`,
not Ubuntu's libc++ headers. Inspect the final packaged files after
`patchelf` and stripping. If a symbol is missing only at run time, check the
actual host libc, loader shims and preloaded wrapper before changing flags.
Do not suppress an import or refresh a snapshot to hide the failure.

To roll back the Ubuntu cutover, revert the complete cutover change, including
the old Dockerfile, in one change. For a squash commit, run
`git revert "$cutover_sha"` on a rollback branch. Check that both Universal
jobs again select `baseImage: universal` and `target: builder`, and that
`tracer/build/_build/docker/universal.dockerfile` is restored. Rebuild and
repeat package, symbols and runtime checks on both CPUs. For a subsequent
LLVM upgrade, roll back the matching tool and archive pins instead.

### A library requires a newer `GLIBC_*` version

1. Run `nm --with-symbol-versions -D` on the final shared library.
2. Find the object or archive that introduced the symbol with linker tracing.
3. Confirm that the CMake configure command used the expected
   `Glibc217.cmake.*` file.
4. Delete the native CMake build directory and configure again.
5. Check external-project compile and link commands for host search paths.

Do not add a symbol to an allowlist merely because it is present on the Ubuntu
builder. The target runtime must provide it.

### CMake reports that the toolchain was not sourced

The native build directory was configured before the toolchain argument was
added. Delete the directory and rebuild. Changing `CMAKE_TOOLCHAIN_FILE` in an
existing cache is not supported.

### CMake reports that `sys/single_threaded.h` is visible

Confirm that:

- the glibc 2.17 toolchain was selected;
- the archive contains `${GLIBC217_SYSROOT}/usr/include/features.h`;
- `CMAKE_SYSROOT` is the harvested root;
- compiler `-E -v` output does not contain Ubuntu `/usr/include`;
- the native CMake build directory was recreated after the toolchain change.

### The linker selects a host C++ archive

Use linker tracing and inspect `clang++ -print-search-dirs`. Verify that the
Developer Toolset `-B` and `-L` paths precede host GCC paths and that every
explicitly linked archive is present in the harvest.

### Native tests pass but CentOS 7 fails

Treat this as a missing validation layer, not evidence that the runtime is
wrong. Compare the final package's version needs and dynamic dependencies with
the CentOS 7 filesystem, then reduce the failure to a focused `dlopen` or API
test in the old-distribution image.

### Ubuntu-only LDAP or sanitizer failures

The OpenLDAP compatibility symlink and sanitizer runtime settings in
`ubuntu.dockerfile` support tests running on the build image. They are separate
from the glibc 2.17 contract. Diagnose them as build-image runtime issues unless
the final ELF inspection shows that they changed a shipped dependency.

### CMake reports that `fortify-headers.h` is visible

The musl build compiles against the host's Alpine 3.24 headers instead of the
musl sysroot. `build-base` installs `fortify-headers` on the host, and Alpine's
clang adds `<sysroot>/usr/include/fortify` to its include path; the harvested
sysroot has no fortify headers. Confirm that the musl toolchain was selected,
that `CMAKE_SYSROOT` is `/sysroot/<arch>-musl`, and that the native CMake build
directory was recreated.

## Review checklist

For changes to the Ubuntu image, sysroot, toolchains, native dependencies, or
Linux package assembly:

- [ ] Confirm which artifacts and architectures are affected.
- [ ] Build the Ubuntu image for x86_64 and arm64 as applicable.
- [ ] Start from a clean native CMake build directory.
- [ ] Confirm C and kernel headers resolve from the harvested sysroot, not the
      Ubuntu host.
- [ ] Confirm `<sys/single_threaded.h>` is not visible.
- [ ] For musl changes (`alpine.dockerfile`, `Musl.cmake.*`), build the Alpine
      image and confirm `<fortify-headers.h>` is not visible.
- [ ] Run tracer/profiler native unit tests.
- [ ] Run `ValidateNativeTracerGlibcCompatibility`.
- [ ] Run `ValidateNativeProfilerGlibcCompatibility`.
- [ ] Run `BuildDdDotnet ValidateDdDotnetGlibcCompatibility` for x64 and arm64.
- [ ] For musl changes, run `BuildDdDotnet ValidateDdDotnetMuslCompatibility` in
      the Alpine image.
- [ ] If native dependencies changed, inspect final `DT_NEEDED` and version
      requirements.
- [ ] Confirm C++ archives and external projects did not fall back to host
      headers or libraries.
- [ ] Run at least one CentOS 7 package smoke scenario.
- [ ] Re-run the Universal loader/wrapper validation if package composition or
      shared native build logic changed.
- [ ] For Universal changes, verify local and fetched roots on both CPUs.
      Compare both packages with the Universal home and check debug links.
      Record loader activation and wrapper file operations on old and current
      glibc and musl on each CPU.
- [ ] For a compiler upgrade, compare all three clean builds per CPU and keep
      the previous tools and immutable archives available for rollback.
- [ ] Re-run Alpine validation if common native code or dependencies changed.
- [ ] Record new archive hashes and source package versions for a sysroot
      refresh.
