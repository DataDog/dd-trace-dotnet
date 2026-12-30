FROM alpine:3.24@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf AS base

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
    # Disable the invariant mode (set in base image)
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    # Enable correct mode for dotnet watch (only mode supported in a container)
    DOTNET_USE_POLLING_FILE_WATCHER=true \
    # Skip extraction of XML docs - generally not useful within an image/container - helps performance
    NUGET_XMLDOC_MODE=skip \
    # Disable LTTng tracing with QUIC
    QUIC_LTTng=0

RUN apk update \
        && apk upgrade \
        && apk add --no-cache \
        ca-certificates \
        \
        # .NET Core dependencies
        krb5-libs \
        libgcc \
        libintl \
        libssl3 \
        libstdc++ \
        zlib-dev \
        \
        # SDK dependencies
        curl \
        icu-libs \
        \
        # LLVM 16, the compiler of the native libraries. Never the unversioned clang/lld/llvm packages.
        clang16 \
        clang16-extra-tools \
        clang16-rtlib \
        llvm16 \
        # GNU ld (the native libraries' linker) and nm (native validation)
        binutils \
        \
        # our dependencies
        cmake \
        git \
        bash \
        make \
        alpine-sdk \
        util-linux-dev \
        autoconf \
        libtool \
        automake \
        xz-dev \
        gdb \
        musl-dbg \
        cppcheck \
        build-base \
        libldap \
        # kernel headers and python3, needed by the native build
        linux-headers \
        python3 \
    && ln -s /usr/lib/llvm16/bin/clang /usr/bin/clang \
    && ln -s /usr/lib/llvm16/bin/clang++ /usr/bin/clang++ \
    && ln -s /usr/lib/llvm16/bin/clang-tidy /usr/bin/clang-tidy \
    && ln -s /usr/lib/llvm16/bin/run-clang-tidy /usr/bin/run-clang-tidy \
    && ln -s /usr/lib/llvm16/bin/clang-format /usr/bin/clang-format \
        # Download and install nfpm
    && apkArch="$(apk --print-arch)" \
    && wget https://github.com/goreleaser/nfpm/releases/download/v2.39.0/nfpm_2.39.0_${apkArch}.apk \
    && apk add --allow-untrusted nfpm_2.39.0_${apkArch}.apk \
    && rm nfpm_2.39.0_${apkArch}.apk \
    # System.DirectoryServices.Protocols 6.x/7.x only look for libldap-2.4.so.2 (OpenLDAP 2.4),
    # but Alpine >= 3.17 ships OpenLDAP 2.6 as libldap.so.2 (API compatible)
    && ln -s libldap.so.2 /usr/lib/libldap-2.4.so.2

# Fetch and verify the musl sysroot (architecture-specific), harvested from the Alpine
# release that sets the musl floor. See musl-sysroot.harvest.dockerfile.
#
# For local work on the sysroot, skip the fetch (SkipMuslSysrootFetch=true) and bind-mount
# the extracted sysroot at /sysroot/<arch>-musl instead, e.g.:
#   docker build --build-arg DOTNETSDK_VERSION=<version> --build-arg SkipMuslSysrootFetch=true \
#       --target builder -t alpine-musl-local -f tracer/build/_build/docker/alpine.dockerfile \
#       tracer/build/_build
#   docker run --rm -it -v $(pwd)/musl-sysroot-out:/sysroot/x86_64-musl:ro \
#       -v $(pwd):/project -w /project alpine-musl-local bash
ARG SkipMuslSysrootFetch=false

# The archives keep the harvest's file owner and a 0700 top folder: extract them as root-owned,
# readable by any user (for example docker run -u).
RUN set -eux; \
    ARCH="$(uname -m)"; \
    mkdir -p /sysroot/${ARCH}-musl; \
    if [ "$SkipMuslSysrootFetch" = "true" ]; then \
        echo "Skipping musl sysroot fetch - mount your local sysroot at /sysroot/${ARCH}-musl when running this image."; \
    else \
        case "$ARCH" in \
            x86_64) SYSROOT_SHA512='2a8105f30a2eb2273476b88605b527c377ae10bbd0146e08e19f32dcfe3f29a7b3b389be8fbf0d2272cab9e4f54d9b77433490fa7910751314949f02e2e1b763' ;; \
            aarch64) SYSROOT_SHA512='a9590b597b85eafb9e829c2a4012b0a9e3b6c5f6019eeeed6b5accbc672da531debab1cea49e3b42a2eee982f2969be9bd66f06a77a2eb3b848fde93b48c47ba' ;; \
            *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;; \
        esac; \
        curl -fsSL --retry 5 --retry-delay 2 --retry-connrefused https://apmdotnetbuildstorage.blob.core.windows.net/build-dependencies/musl-sysroot-${ARCH}.tar.gz --output musl-sysroot.tar.gz; \
        echo "${SYSROOT_SHA512}  musl-sysroot.tar.gz" | sha512sum -c; \
        tar -xzf musl-sysroot.tar.gz --no-same-owner -C /sysroot/${ARCH}-musl; \
        chmod 0755 /sysroot/${ARCH}-musl; \
        rm musl-sysroot.tar.gz; \
    fi

# Declared here, not at the top: changing the SDK version only invalidates the layers below.
ARG DOTNETSDK_VERSION
ENV DOTNET_SDK_VERSION=$DOTNETSDK_VERSION

# Install the .NET SDK. Validate the pinned download so an HTML outage response
# cannot be executed, and fall back to Microsoft's official short URL.
RUN { curl -fsSL https://github.com/dotnet/install-scripts/raw/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.sh --output dotnet-install.sh && bash -n dotnet-install.sh; } \
    || { rm -f dotnet-install.sh; curl -fsSL https://dot.net/v1/dotnet-install.sh --output dotnet-install.sh && bash -n dotnet-install.sh; } \
    && chmod +x ./dotnet-install.sh \
    && ./dotnet-install.sh --version $DOTNETSDK_VERSION --install-dir /usr/share/dotnet \
    && rm dotnet-install.sh \
    && ln -s /usr/share/dotnet/dotnet /usr/bin/dotnet \
    && dotnet help

# The .NET SDK ships its own NuGet signing trust bundles (sdk/*/trustedroots/*.pem) that still contain the
# distrusted eMudhra / AAA Certificate Services roots (IR-62343): strip those certificates from them.
# There is no openssl CLI in this image: match the subject in the DER, like smoke.dockerfile.
RUN for f in /usr/share/dotnet/sdk/*/trustedroots/*.pem; do \
        d=$(mktemp -d) \
        && awk -v d="$d" '/-----BEGIN CERTIFICATE-----/ { n++; out = sprintf("%s/%05d.pem", d, n); incert = 1 } incert { print > out } /-----END CERTIFICATE-----/ { incert = 0; close(out) }' "$f" \
        && : > "$f" \
        && for c in "$d"/*.pem; do \
            sed '/-----/d' "$c" | tr -d '\r' | base64 -d | grep -aqE 'emSign (ECC Root CA|Root TLS CA|Root CS CA) - G3|AAA Certificate Services' || cat "$c" >> "$f"; \
        done \
        && rm -rf "$d" || exit 1; \
    done

ENV IsAlpine=true \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_ROLL_FORWARD_TO_PRERELEASE=1 \
    CXX=clang++ \
    CC=clang \
    UseHarvestedSysroot=true

FROM base AS builder

# Copy the build project in and build it
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project

# .NET Core 3.1, .NET 5 and .NET 6 don't know Alpine 3.24 in their RID graph: they fall back to the
# glibc linux-<arch> RID and don't select the linux-musl native assets (e_sqlite3, SqlClient,
# System.DirectoryServices.Protocols...). Force the portable musl RID for every process of the image.
# ENV cannot branch on the architecture: one stage per BuildKit TARGETARCH.
FROM base AS tester-amd64
ENV DOTNET_RUNTIME_ID=linux-musl-x64

FROM base AS tester-arm64
ENV DOTNET_RUNTIME_ID=linux-musl-arm64

FROM tester-${TARGETARCH} AS test-environment

# OpenSSL 1.1 for .NET Core 3.1 and older, and .NET 5. Alpine >= 3.19 dropped it, so install
# the packages of Alpine 3.18 (the last release that ships it, in community), pinned by SHA-256.
# OpenSSL 1.1 reads its own OpenSSL 1.1 style /etc/ssl1.1/openssl.cnf, not the OpenSSL 3 one:
# the grep makes the build fail if that ever changes. Alpine's ca-certificates-bundle links
# /etc/ssl1.1/cert.pem and /etc/ssl1.1/certs to the system CA store: the tests check it.
RUN set -eux; \
    ARCH="$(apk --print-arch)"; \
    case "$ARCH" in \
        x86_64) LIBCRYPTO_SHA256=8aee8bcb9d9fc8312286891b0e080f7dfaff72bb175b8e0a56689b550abc78f1; \
                LIBSSL_SHA256=1ebf25c4f4a237af93520d4712b4bb8e4c5a3e915de34104157bbbebe0781a3b; \
                OPENSSL_SHA256=02d20442bb6d93712049ad1db5a19a18e511879ef9ec0870bb7f1d90d99995af ;; \
        aarch64) LIBCRYPTO_SHA256=188f43852df6409d07ae7d546b16670670ed2f2cb6db86d78bd60cb39330e7b7; \
                 LIBSSL_SHA256=77c99257fd2b0c34c0e2dbf93fbba236dd218edcfdbaf5f34c4a9a0de52b88d7; \
                 OPENSSL_SHA256=4a72a123a3fc27dc78d43712d8519d6a2230c32ec636a9763742aef7cc5296b0 ;; \
        *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;; \
    esac; \
    REPO="https://dl-cdn.alpinelinux.org/alpine/v3.18/community/${ARCH}"; \
    curl -fsSL "${REPO}/libcrypto1.1-1.1.1u-r1.apk" --output libcrypto1.1.apk; \
    curl -fsSL "${REPO}/libssl1.1-1.1.1u-r1.apk" --output libssl1.1.apk; \
    curl -fsSL "${REPO}/openssl1.1-compat-1.1.1u-r1.apk" --output openssl1.1-compat.apk; \
    printf '%s  %s\n' "${LIBCRYPTO_SHA256}" libcrypto1.1.apk "${LIBSSL_SHA256}" libssl1.1.apk "${OPENSSL_SHA256}" openssl1.1-compat.apk | sha256sum -c; \
    apk add --no-cache --allow-untrusted libcrypto1.1.apk libssl1.1.apk openssl1.1-compat.apk; \
    rm libcrypto1.1.apk libssl1.1.apk openssl1.1-compat.apk; \
    if grep -q 'providers' /etc/ssl1.1/openssl.cnf; then echo "/etc/ssl1.1/openssl.cnf is OpenSSL 3 style" >&2; exit 1; fi; \
    test -s /etc/ssl1.1/cert.pem; \
    test -d /etc/ssl1.1/certs

# Install .NET Core runtimes using install script (don't install 2.1 on ARM64, because it's not available)
RUN set -eu; \
    { curl --fail --silent --show-error --location --retry 5 --connect-timeout 15 --max-time 120 \
        https://github.com/dotnet/install-scripts/raw/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.sh \
        --output dotnet-install.sh && bash -n dotnet-install.sh; } \
    || { rm -f dotnet-install.sh; curl --fail --silent --show-error --location --retry 5 --connect-timeout 15 --max-time 120 \
        https://dot.net/v1/dotnet-install.sh --output dotnet-install.sh && bash -n dotnet-install.sh; }; \
    chmod +x ./dotnet-install.sh; \
    install_dotnet_with_retries() { \
        attempt=1; \
        while ! timeout 300 ./dotnet-install.sh "$@"; do \
            if [ "$attempt" -ge 3 ]; then \
                echo "dotnet-install failed after $attempt attempts" >&2; \
                return 1; \
            fi; \
            attempt=$((attempt + 1)); \
            echo "dotnet-install attempt timed out or failed; retrying (attempt $attempt of 3)" >&2; \
            sleep $((attempt * 5)); \
        done; \
    }; \
    if [ "$(uname -m)" != "aarch64" ]; then \
        install_dotnet_with_retries --runtime aspnetcore --channel 2.1 --install-dir /usr/share/dotnet --no-path; \
    fi; \
    install_dotnet_with_retries --runtime aspnetcore --channel 3.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 3.1 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 5.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 6.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 7.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 8.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 9.0 --install-dir /usr/share/dotnet --no-path; \
    install_dotnet_with_retries --runtime aspnetcore --channel 10.0 --install-dir /usr/share/dotnet --no-path; \
    rm dotnet-install.sh


FROM test-environment AS tester

# Copy the build project in and build it
COPY *.csproj *.props *.targets /build/
RUN dotnet restore /build
COPY . /build
RUN dotnet build /build --no-restore
WORKDIR /project

# Keep this after Azure's targets so they do not need private-registry access.
FROM tester AS gitlab-tester

# Keep the pinned multi-architecture CA image aligned with ubuntu.dockerfile.
COPY --from=registry.ddbuild.io/images/datadog-ca-certs:standard@sha256:451a0209af8cff55760f798e99fa5a5a220b3ea94aef9d0da9208f533be90cea /certs/ /usr/local/share/ca-certificates/
RUN chmod -R o-w /usr/local/share/ca-certificates \
    && update-ca-certificates
