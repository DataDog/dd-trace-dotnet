# Use the normal installer runtime pin, but only its .NET files, not Debian's libc.
ARG RUNTIME_IMAGE
FROM $RUNTIME_IMAGE AS runtime
FROM centos:7@sha256:73f11afcbb50d8bc70eab9f0850b3fa30e61a419bc48cf426e63527d14a8373b

# The ARM64 .NET host needs GLIBCXX_3.4.21, newer than CentOS 7's GCC 4.8.
# Extract just libstdc++ from a glibc 2.17 build. Do not replace the system libc.
RUN curl -fsSL --retry 3 https://conda.anaconda.org/conda-forge/linux-aarch64/libstdcxx-ng-12.2.0-hc13a102_19.tar.bz2 -o /tmp/cxx.tar.bz2 \
    && echo 'db906f0ad19acc6aefcd5409a7a72fea76302f72013dce7593467ae07dbf54f3  /tmp/cxx.tar.bz2' | sha256sum -c - \
    && mkdir /opt/dotnet-deps \
    && python -c 'import tarfile; tarfile.open("/tmp/cxx.tar.bz2").extract("lib/libstdc++.so.6.0.30", "/opt/dotnet-deps")' \
    && ln -s libstdc++.so.6.0.30 /opt/dotnet-deps/lib/libstdc++.so.6 \
    && rm /tmp/cxx.tar.bz2

COPY --from=runtime /usr/share/dotnet /usr/share/dotnet
ENV PATH=/usr/share/dotnet:$PATH \
    LD_LIBRARY_PATH=/opt/dotnet-deps/lib \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    CHECK_ARM64_GLIBC217=1
