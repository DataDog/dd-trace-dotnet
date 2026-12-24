# syntax=docker/dockerfile:1
# Run on the target CPU. Export the flat harvest stage with -o type=local,dest=<empty directory>.
# Archive: universal-<llvm-version>-r<N>-<arch>.tar.gz (e.g. universal-16.0.6-r1-x86_64.tar.gz).
# Use x86_64 or aarch64. Start at r1 for each LLVM release and increment the sysroot revision
# when inputs or flags change. Record each new SHA-512; never overwrite a published archive.
# Reference: DataDog/libddwaf@961551e780e2fa0879991aa76378a36d6b66d56d docker/libddwaf/sysroot.
FROM --platform=$BUILDPLATFORM alpine:3.18.3@sha256:7144f7bab3d4c2648d7e59409f15ec52a18006a128c733fcff20d3a4a54ba44a AS build
ARG BUILDPLATFORM
ARG TARGETPLATFORM

# Stage the musl and Linux headers before installing any build tools. Alpine replaced
# the original 1.2.4-r2 packages with r3 (both ld-musl and libc.a changed).
RUN <<'SH'
set -eu
arch=$(apk --print-arch)
case "$BUILDPLATFORM:$TARGETPLATFORM:$arch" in
    linux/amd64:linux/amd64:x86_64|linux/arm64:linux/arm64:aarch64) ;;
    *) echo "Unsupported native build: $BUILDPLATFORM -> $TARGETPLATFORM ($arch)" >&2; exit 1 ;;
esac
apk add --no-cache musl=1.2.4-r3 musl-dev=1.2.4-r3 linux-headers=6.3-r0
mkdir -p /rootfs/lib /rootfs/usr/lib
cp -a /usr/include /rootfs/usr/
cp -a /lib/ld-musl-$arch.so.1 /lib/libc.musl-$arch.so.1 /rootfs/lib/
cd /usr/lib
cp -a crt1.o Scrt1.o rcrt1.o crti.o crtn.o libc.so libc.a libcrypt.a libdl.a libm.a \
    libpthread.a libresolv.a librt.a libssp_nonshared.a libutil.a libxnet.a /rootfs/usr/lib/
SH

RUN apk add --no-cache gcc=12.2.1_git20220924-r10 binutils=2.40-r8 \
    clang16=16.0.6-r1 compiler-rt=16.0.6-r1 cmake=3.26.5-r0 samurai=1.2-r3 \
    python3=3.11.12-r1 curl=8.12.1-r0 tar=1.34-r3 xz=5.4.3-r1

# Universal.cmake uses resource_dir for GCC startup objects, not Clang's resource
# headers. Verify the target compiler-rt archive against the original link input.
RUN <<'SH'
set -eu
arch=$(apk --print-arch)
case "$arch" in
    x86_64)
        loader=42c6bdb3768c0a87d3412ca96a060f35efa77f1c17e51822273546f5910d9d46
        libc=85f5eb2316bc6f86be7bd66008488c7d2eca290942b01ad2e86f02f8b5e8c90f
        builtins=4099a22c877e274813ebb6d4f4b0d38ea6a387952bd5e04645c9061059b08e9d ;;
    aarch64)
        loader=e34cf94332d4e29a2b32fb0ea442bd8af50eee0a959c577afa3c70cdb364ac64
        libc=b8c62d5e48f548a499c4eabff2b22eaeefc452d4964d606dbec9fd5008d32959
        builtins=2ee5933be166b1186bbdcf34dcc23efe37bc5c7967bba9dae7c65e9dce3ca635 ;;
esac
cd /rootfs/usr/lib
gccdir=gcc/$arch-alpine-linux-musl/12.2.1
mkdir -p "$gccdir" clang/16/lib/linux
cp /usr/lib/"$gccdir"/crtbegin*.o /usr/lib/"$gccdir"/crtend*.o "$gccdir/"
ln -s "$gccdir" resource_dir
rt=clang/16/lib/linux/libclang_rt.builtins-$arch.a
cp "/usr/lib/$rt" "$rt"
ln -s "$rt" libclang_rt.builtins.a
sha256sum -c - <<EOF
$loader  ../../lib/ld-musl-$arch.so.1
$libc  libc.a
$builtins  libclang_rt.builtins.a
EOF
test -s resource_dir/crtbeginS.o
test -s resource_dir/crtendS.o
SH

WORKDIR /llvm
RUN <<'SH'
set -euo pipefail
url=https://github.com/llvm/llvm-project/releases/download/llvmorg-16.0.6/llvm-project-16.0.6.src.tar.xz
sha512=89a67ebfbbc764cc456e8825ecfa90707741f8835b1b2adffae0b227ab1fe5ca9cce75b0efaffc9ca8431cae528dc54fd838867a56a2b645344d9e82d19ab1b7
curl -fL --retry 3 "$url" -o llvm.tar.xz
echo "$sha512  llvm.tar.xz" | sha512sum -c -
tar -xJf llvm.tar.xz --strip-components=1
target=$(clang -dumpmachine)
{
    echo "platform=$TARGETPLATFORM"
    echo "target=$target"
    echo "base=alpine:3.18.3@sha256:7144f7bab3d4c2648d7e59409f15ec52a18006a128c733fcff20d3a4a54ba44a"
    echo "source=$url"
    echo "sha512=$sha512"
    cat /etc/apk/repositories
    apk info -v | sort
} > /rootfs/sysroot-manifest.txt
SH

# Keep the static ABI and unwinder in libc++. Explicit PIC also covers libc++abi's
# thread-local destructors when the archives are linked into a shared object.
RUN <<'SH'
set -eu
flags="-fno-omit-frame-pointer -D_LIBCPP_HAS_NO_C11_ALIGNED_ALLOC=1"
set -- -DCMAKE_BUILD_TYPE=RelWithDebInfo -DCMAKE_INSTALL_PREFIX=/usr \
    -DCMAKE_C_COMPILER=clang -DCMAKE_CXX_COMPILER=clang++ \
    -DCMAKE_C_FLAGS="$flags" -DCMAKE_CXX_FLAGS="$flags" \
    -DCMAKE_POSITION_INDEPENDENT_CODE=ON \
    -DLLVM_ENABLE_RUNTIMES="libcxx;libcxxabi;libunwind" \
    -DLLVM_EXTERNAL_LIT=/llvm/llvm/utils/lit/lit.py \
    -DLIBUNWIND_ENABLE_SHARED=OFF -DLIBUNWIND_ENABLE_STATIC=ON -DLIBUNWIND_USE_COMPILER_RT=ON \
    -DLIBCXXABI_ENABLE_SHARED=ON -DLIBCXXABI_ENABLE_STATIC=ON -DLIBCXXABI_USE_COMPILER_RT=ON \
    -DLIBCXXABI_USE_LLVM_UNWINDER=ON -DLIBCXXABI_ENABLE_STATIC_UNWINDER=ON \
    -DLIBCXX_ENABLE_SHARED=OFF -DLIBCXX_ENABLE_STATIC=ON -DLIBCXX_USE_COMPILER_RT=ON \
    -DLIBCXX_HAS_MUSL_LIBC=ON -DLIBCXX_ENABLE_STATIC_ABI_LIBRARY=ON
printf '%s\n' "$@" >> /rootfs/sysroot-manifest.txt
cmake -G Ninja -S runtimes -B build "$@"
DESTDIR=/install ninja -C build -j4 install-unwind install-cxxabi install-cxx
cp -a /install/usr/include/. /rootfs/usr/include/
cp /install/usr/lib/libc++.a /install/usr/lib/libc++abi.a /install/usr/lib/libunwind.a /rootfs/usr/lib/
cd /rootfs/usr/include
for header in stdlib.h linux/version.h c++/v1/__config_site c++/v1/cxxabi.h libunwind.h unwind.h; do
    test -s "$header"
done
SH

# Record link targets separately so the checksum list contains only regular files.
WORKDIR /rootfs
RUN python3 - <<'PY'
from hashlib import sha256
from pathlib import Path

root = Path.cwd()
paths = sorted(Path(".").rglob("*"))
links = {}
for path in paths:
    if not path.is_symlink():
        continue
    target = path.readlink()
    if target.is_absolute():
        raise ValueError(f"Absolute link: {path} -> {target}")

    # Check each step, not just the destination: ../rootfs could re-enter this
    # root by name. Require real directories so a link cannot change what .. means.
    current = root / path.parent
    for part in target.parts:
        if current.is_symlink() or (part == ".." and current == root):
            raise ValueError(f"Non-relocatable link: {path} -> {target}")
        current = current.parent if part == ".." else current / part
    links[path] = target

with open("sysroot-manifest.txt", "a") as manifest:
    for path, target in links.items():
        path.stat()  # Follow the checked links and fail on missing targets or cycles.
        print(f"{path} -> {target}", file=manifest)
with open("SHA256SUMS", "w") as sums:
    for path in paths:
        if not path.is_symlink() and path.is_file():
            print(f"{sha256(path.read_bytes()).hexdigest()}  {path}", file=sums)
PY

FROM scratch AS harvest
COPY --from=build /rootfs/ /
