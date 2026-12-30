# syntax=docker/dockerfile:1.6
#
# Harvests a musl sysroot from the Alpine images of the previous musl build bases
# (x86_64: alpine 3.17, musl 1.2.3; aarch64: alpine 3.18, musl 1.2.4). Never pushed to a registry.
# The supported musl floor is Alpine 3.14 (musl 1.2.2) on x86_64, lower than this sysroot, and
# Alpine 3.18 on aarch64: the undefined-symbol allowlist checks it (see
# docs/development/NativeLinuxGlibcCompatibility.md). A refresh uploads under a new file name.
#
# Usage, x86_64:
#   docker build --platform linux/amd64 --target harvest -o type=local,dest=./musl-sysroot-out \
#       -f tracer/build/_build/docker/musl-sysroot.harvest.dockerfile \
#       tracer/build/_build/docker
#   chmod 0755 ./musl-sysroot-out
#   tar --owner=0 --group=0 --numeric-owner -czf musl-sysroot-x86_64.tar.gz -C ./musl-sysroot-out .
#   sha512sum musl-sysroot-x86_64.tar.gz
#   # upload tarball + hash to apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/ (new name, never overwrite)
#
# Usage, aarch64 (build on an arm64 host):
#   docker build --platform linux/arm64 --target harvest -o type=local,dest=./musl-sysroot-out-aarch64 \
#       -f tracer/build/_build/docker/musl-sysroot.harvest.dockerfile \
#       tracer/build/_build/docker
#   chmod 0755 ./musl-sysroot-out-aarch64
#   tar --owner=0 --group=0 --numeric-owner -czf musl-sysroot-aarch64.tar.gz -C ./musl-sysroot-out-aarch64 .
#   sha512sum musl-sysroot-aarch64.tar.gz
#   # upload tarball + hash to apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/
#
# Any other platform fails: there is no musl-sysroot-base-<arch> stage for it.

ARG X86_64_BASE_IMAGE=alpine:3.17@sha256:8fc3dacfb6d69da8d44e42390de777e48577085db99aa4e4af35f483eb08b989
ARG AARCH64_BASE_IMAGE=alpine:3.18@sha256:de0eb0b3f2a47ba1eb89389859a9bd88b28e82f5826b6969ad604979713c2d4f

FROM ${X86_64_BASE_IMAGE} AS musl-sysroot-base-amd64
ARG X86_64_BASE_IMAGE
ENV SYSROOT_BASE_IMAGE=${X86_64_BASE_IMAGE}

FROM ${AARCH64_BASE_IMAGE} AS musl-sysroot-base-arm64
ARG AARCH64_BASE_IMAGE
ENV SYSROOT_BASE_IMAGE=${AARCH64_BASE_IMAGE}

FROM musl-sysroot-base-${TARGETARCH} AS base

RUN set -eux; \
    case "$(uname -m)" in \
        x86_64|aarch64) ;; \
        *) echo "Unsupported architecture: $(uname -m). The musl sysroot supports x86_64 and aarch64 only." >&2; exit 1 ;; \
    esac; \
    apk add --no-cache musl-dev linux-headers g++ libstdc++-dev

# Stage the compile/link SDK. The gcc folder keeps Alpine's path:
# /usr/lib/gcc/<arch>-alpine-linux-musl/<gcc version>/.
RUN set -eux; \
    ARCH="$(uname -m)"; \
    GCC_TRIPLE="$(gcc -dumpmachine)"; \
    GCC_VERSION="$(gcc -dumpversion)"; \
    GCC_LIB="usr/lib/gcc/${GCC_TRIPLE}/${GCC_VERSION}"; \
    test -d "/usr/include/c++/${GCC_VERSION}"; \
    mkdir -p /harvest/usr "/harvest/${GCC_LIB}"; \
    # C, Linux and C++ headers (musl-dev, linux-headers, libstdc++-dev)
    cp -a /usr/include /harvest/usr/; \
    # musl loader, libc.so, start files and the stub archives (libm.a, libpthread.a, ...)
    for f in $(apk info -qL musl musl-dev | grep -E '^(lib|usr/lib)/'); do \
        mkdir -p "/harvest/$(dirname "$f")"; \
        cp -a "/$f" "/harvest/$f"; \
    done; \
    cp -a /usr/lib/libstdc++.a /usr/lib/libsupc++.a /harvest/usr/lib/; \
    cp -a /${GCC_LIB}/crtbegin*.o /${GCC_LIB}/crtend*.o /${GCC_LIB}/libgcc.a /${GCC_LIB}/libgcc_eh.a "/harvest/${GCC_LIB}/"; \
    test -f "/harvest/lib/ld-musl-${ARCH}.so.1"; \
    apk info -v | sort > /harvest/sysroot-packages.txt; \
    { \
        echo "base_image=${SYSROOT_BASE_IMAGE}"; \
        echo "musl_version=$(apk info -e -v musl | sed 's/^musl-//')"; \
        echo "gcc_triple=${GCC_TRIPLE}"; \
        echo "gcc_version=${GCC_VERSION}"; \
    } > /harvest/sysroot-info.txt

FROM scratch AS harvest
# Export a flat layout so `docker build -o type=local,dest=<dir>` writes the sysroot root directly.
COPY --from=base /harvest/ /
