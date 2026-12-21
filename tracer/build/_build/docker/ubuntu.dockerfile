FROM ubuntu:22.04 AS common

ENV \
    # Unset ASPNETCORE_URLS from aspnet base image
    ASPNETCORE_URLS= \
    # Do not generate certificate
    DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
    # Do not show first run text
    DOTNET_NOLOGO=1 \
    # We build the images ahead of time, so the first-time experience, which should speed up subsequent execution, is run at VM build time
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=0 \
    # Disable telemetry to reduce overhead
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    # Disable the SDK from picking up a global install
    DOTNET_MULTILEVEL_LOOKUP=0 \
    # Set CLI language to English for consistent logs
    DOTNET_CLI_UI_LANGUAGE="en" \
    # Enable correct mode for dotnet watch (only mode supported in a container)
    DOTNET_USE_POLLING_FILE_WATCHER=true \
    # Skip extraction of XML docs - generally not useful within an image/container - helps performance
    NUGET_XMLDOC_MODE=skip \
    # Disable LTTng tracing with QUIC
    QUIC_LTTng=0

# Install ca-certificates first (fresh ubuntu:22.04 has no CA bundle), then register
# GoReleaser's HTTPS apt repo for nfpm before installing everything else.
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends ca-certificates \
    && echo 'deb [trusted=yes] https://repo.goreleaser.com/apt/ /' | tee /etc/apt/sources.list.d/goreleaser.list \
    && apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        git \
        procps \
        wget \
        curl \
        unzip \
        cmake \
        make \
        gcc \
        build-essential \
        rpm \
        uuid-dev \
        autoconf \
        automake \
        libtool \
        liblzma-dev \
        gdb \
        libicu-dev \
        zlib1g-dev \
        cppcheck \
        # required to install clang
        lsb-release \
        software-properties-common \
        gnupg \
        nfpm \
    && rm -rf /var/lib/apt/lists/*

# libssl1.1 for .NET Core 3.1 and older. Jammy ships OpenSSL 3 and dropped the package
# from its repos, so install the .deb from the Ubuntu security/ports pool.
RUN set -eux; \
    ARCH="$(dpkg --print-architecture)"; \
    case "$ARCH" in \
        amd64) LIBSSL_URL=http://security.ubuntu.com/ubuntu/pool/main/o/openssl/libssl1.1_1.1.1f-1ubuntu2.24_amd64.deb; \
               LIBSSL_SHA256=7cf39d70a639017d1dd7c8d36daa2258063608688e449fddf40ffdd46f992a78 ;; \
        arm64) LIBSSL_URL=http://ports.ubuntu.com/pool/main/o/openssl/libssl1.1_1.1.1f-1ubuntu2.24_arm64.deb; \
               LIBSSL_SHA256=dded4572af8b0a9e0310909f211a519cc6409fda31ea81132a77e268b0ec0f2f ;; \
        *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;; \
    esac; \
    curl -sSL "$LIBSSL_URL" --output libssl1.1.deb; \
    echo "${LIBSSL_SHA256}  libssl1.1.deb" | sha256sum --check; \
    dpkg -i libssl1.1.deb; \
    rm libssl1.1.deb

# Jammy's /etc/ssl/openssl.cnf is OpenSSL 3 style: [openssl_init] has "providers = provider_sect".
# OpenSSL 1.1 (used by .NET Core 3.1 and older, and .NET 5) doesn't know the "providers" module and
# fails with "error:0E076071 ... unknown module name", intermittently depending on which thread
# initializes OpenSSL first. OpenSSL 3 auto-loads the default provider without that line, so removing it
# keeps the shared config valid for both versions. grep makes the build fail if the line ever changes.
RUN grep -q '^providers = provider_sect$' /etc/ssl/openssl.cnf \
    && sed -i '/^providers = provider_sect$/d' /etc/ssl/openssl.cnf

# System.DirectoryServices.Protocols (LDAP client) dlopens libldap-2.4.so.2 by name; jammy
# ships OpenLDAP 2.5 (libldap-2.5.so.0) via curl's transitive dep instead. The client ABI for
# bind/search (what .NET's interop actually calls) stayed compatible across the SONAME bump,
# so a symlink is the standard workaround - see dotnet/runtime#69456.
RUN MULTIARCH="$(dpkg-architecture -qDEB_HOST_MULTIARCH)" \
    && ln -s "/usr/lib/$MULTIARCH/libldap-2.5.so.0" "/usr/lib/$MULTIARCH/libldap-2.4.so.2"

# Grpc.Core 2.29/2.30 DllImports "libdl.so" (unversioned name). glibc 2.34+ merged libdl into libc and
# jammy's libc6-dev only ships libdl.a, so the symlink is missing and Grpc.Core fails with
# DllNotFoundException. GrpcLegacy then hangs instead of failing. Debian buster's libc6-dev shipped it.
RUN MULTIARCH="$(dpkg-architecture -qDEB_HOST_MULTIARCH)" \
    && ln -s "/usr/lib/$MULTIARCH/libdl.so.2" "/usr/lib/$MULTIARCH/libdl.so"

# Install Clang
RUN wget https://apt.llvm.org/llvm.sh \
    && chmod u+x llvm.sh \
    && ./llvm.sh 16 all \
    && rm llvm.sh \
    && ln -s `which clang-16` /usr/bin/clang \
    && ln -s `which clang++-16` /usr/bin/clang++ \
    && ln -s `which clang-tidy-16` /usr/bin/clang-tidy \
    && ln -s `which run-clang-tidy-16` /usr/bin/run-clang-tidy

ARG DOTNETSDK_VERSION

# Install the .NET SDK
RUN curl -sSL https://github.com/dotnet/install-scripts/raw/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.sh --output dotnet-install.sh \
    && chmod +x ./dotnet-install.sh \
    && ./dotnet-install.sh --version $DOTNETSDK_VERSION --install-dir /usr/share/dotnet \
    && rm ./dotnet-install.sh \
    && ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet \
# Trigger first run experience by running arbitrary cmd
    && dotnet help

# The .NET SDK ships its own NuGet signing trust bundles (sdk/*/trustedroots/*.pem) that still contain the
# distrusted eMudhra / AAA Certificate Services roots (IR-62343): strip those certificates from them.
RUN for f in /usr/share/dotnet/sdk/*/trustedroots/*.pem; do \
        d=$(mktemp -d) \
        && awk -v d="$d" '/-----BEGIN CERTIFICATE-----/ { n++; out = sprintf("%s/%05d.pem", d, n); incert = 1 } incert { print > out } /-----END CERTIFICATE-----/ { incert = 0; close(out) }' "$f" \
        && : > "$f" \
        && for c in "$d"/*.pem; do \
            openssl x509 -noout -subject -in "$c" | grep -qE 'CN ?= ?(emSign ECC Root CA - G3|emSign Root CS CA - G3|AAA Certificate Services)' || cat "$c" >> "$f"; \
        done \
        && rm -rf "$d" || exit 1; \
    done

ENV \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_ROLL_FORWARD_TO_PRERELEASE=1 \
    CXX=clang++ \
    CC=clang

FROM common AS base

# Fetch and verify the frozen glibc-2.17 sysroot (architecture-specific).
# See glibc217-sysroot.harvest.dockerfile (single file, both arches).
#
# For local work, set SkipSysrootFetch=true and mount the glibc 2.17 harvest at runtime:
#   sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"].strip())')
#   docker build --platform linux/arm64 --build-arg DOTNETSDK_VERSION="${sdk:?Missing sdk.version}" \
#       --build-arg SkipSysrootFetch=true \
#       --target base -t ubuntu217-local -f tracer/build/_build/docker/ubuntu.dockerfile \
#       tracer/build/_build
#   docker run --rm -it -v $(pwd)/glibc217-sysroot-out-aarch64:/sysroot/aarch64-glibc217:ro \
#       -v $(pwd):/project -w /project ubuntu217-local bash
# (targeting `base`, not `builder` - no need to build the Nuke project itself for this)
ARG SkipSysrootFetch=false

RUN set -eux; \
    ARCH="$(uname -m)"; \
    mkdir -p /sysroot/${ARCH}-glibc217; \
    if [ "$SkipSysrootFetch" = "true" ]; then \
        echo "SkipSysrootFetch=true: mount the glibc 2.17 sysroot at /sysroot/${ARCH}-glibc217 when running this image."; \
    else \
        case "$ARCH" in \
            x86_64) SYSROOT_SHA512='1a2f92f172d325e17294fcda8a5b76b3ae84e5412702b5dd2492d99413d031a0f6d86416f34863bac2225dc2bccdb9a22cfd8a0bda9dd8cb44f5d0c06e72940d' ;; \
            aarch64) SYSROOT_SHA512='02b25ea73014c3a3fc2435f43e18d3eb9897e0f20fab1bffb21022a429fa7caba7459da5745695c50606aacb1915b0c64dee2eda0a01a9aaf2bacff7e91f8e22' ;; \
            *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;; \
        esac; \
        curl -sSL https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/glibc217-sysroot-${ARCH}.tar.gz --output glibc217-sysroot.tar.gz; \
        echo "${SYSROOT_SHA512}  glibc217-sysroot.tar.gz" | sha512sum --check; \
        tar -xzf glibc217-sysroot.tar.gz -C /sysroot/${ARCH}-glibc217; \
        rm glibc217-sysroot.tar.gz; \
    fi

ENV UseHarvestedSysroot=true

FROM base AS builder

# Copy the build project in and build it
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project

FROM common AS universal-builder

ENV IsAlpine=true \
    AsUniversal=true \
    UseHarvestedSysroot=false \
    USE_NATIVE_SDK_VERSION=true

RUN set -eu; \
    apt-get update; \
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends patchelf; \
    rm -rf /var/lib/apt/lists/*; \
    for tool in clang clang++ ld.lld-16 llvm-ar-16 llvm-nm-16 llvm-ranlib-16; do \
        version=$("$tool" --version); \
        echo "$version" | grep -E ' 16\.0\.6( |$)'; \
    done; \
    for tool in "$(uname -m)-linux-gnu-strip" strip objcopy readelf nm patchelf; do \
        "$tool" --version; \
    done

# Universal uses its own musl and static LLVM runtimes, not the Alpine builder's GCC sysroot.
# The r1 archives have a 0700 top directory. Allow non-root builds to read the extracted files.
ARG SkipSysrootFetch=false
RUN set -eu; \
    ARCH="$(uname -m)"; \
    case "$ARCH" in \
        x86_64) SYSROOT_SHA512='13cdd8ef935f79fa8d742021969d349efbd0754ac681d2f0805c64e8fd5d10be67c27cc2c1d57ee4da637507e6d280d077d3552990920814805b83aed66fcc7f' ;; \
        aarch64) SYSROOT_SHA512='e89da031565c9eeed1b0d9cce12feffd06a0e602871a34864b54c40072da9269d69bcc4b3cdaac4d06da7c13ac8a1bbf1365ff93b6c6f7fd8f52ecc3ebc09eed' ;; \
        *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;; \
    esac; \
    SYSROOT="/sysroot/${ARCH}-none-linux-musl"; \
    mkdir -p "$SYSROOT"; \
    if [ "$SkipSysrootFetch" = "true" ]; then \
        echo "SkipSysrootFetch=true: mount the Universal sysroot read-only at $SYSROOT when running this image."; \
    else \
        curl -fsSL --retry 5 --retry-delay 2 --retry-connrefused "https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/universal-16.0.6-r1-${ARCH}.tar.gz" --output universal.tar.gz; \
        echo "$SYSROOT_SHA512  universal.tar.gz" | sha512sum --check; \
        tar -xzf universal.tar.gz --no-same-owner -C "$SYSROOT"; \
        chmod 0755 "$SYSROOT"; \
        rm universal.tar.gz; \
    fi

# Copy the build project in and build it
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project

FROM base AS tester

# Install ASP.NET Core runtimes using install script
# There is no arm64 runtime available for .NET Core 2.1, so just install the .NET Core runtime in that case
RUN if [ "$(uname -m)" = "x86_64" ]; \
    then export NETCORERUNTIME2_1=aspnetcore; \
    else export NETCORERUNTIME2_1=dotnet; \
    fi \
    && curl -sSL https://github.com/dotnet/install-scripts/raw/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.sh --output dotnet-install.sh \
    && chmod +x ./dotnet-install.sh \
    && ./dotnet-install.sh --runtime $NETCORERUNTIME2_1 --channel 2.1 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 3.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 3.1 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 5.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 6.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 7.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 8.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 9.0 --install-dir /usr/share/dotnet --no-path \
    && ./dotnet-install.sh --runtime aspnetcore --channel 10.0 --install-dir /usr/share/dotnet --no-path \
    && rm dotnet-install.sh

ARG AZURE_FUNCTIONS_CORE_TOOLS_VERSION=4.11.0

RUN if [ "$(uname -m)" = "x86_64" ]; \
    then curl -fsSL "https://github.com/Azure/azure-functions-core-tools/releases/download/${AZURE_FUNCTIONS_CORE_TOOLS_VERSION}/Azure.Functions.Cli.linux-x64.${AZURE_FUNCTIONS_CORE_TOOLS_VERSION}.zip" --output azure-functions-core-tools.zip \
        && mkdir -p /opt/azure-functions-core-tools \
        && unzip -q azure-functions-core-tools.zip -d /opt/azure-functions-core-tools \
        && chmod +x /opt/azure-functions-core-tools/func \
        && ln -s /opt/azure-functions-core-tools/func /usr/local/bin/func \
        && rm azure-functions-core-tools.zip; \
    fi

# Copy the build project in and build it
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project
