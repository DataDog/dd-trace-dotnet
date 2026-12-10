#!/bin/sh
set -eu

if [ "${USE_NATIVE_SDK_VERSION:-false}" = true ]; then
    sdk_version=${LINUX_NATIVE_DOTNET_SDK_VERSION:?Missing native SDK metadata}
else
    sdk_version=${LINUX_DOTNET_SDK_VERSION:?Missing managed SDK metadata}
fi

# Build fresh candidate sources outside the checkout, independently of the
# image's /build and the checkout's SDK selection or producer bin/obj.
nuke_directory=$(mktemp -d)
tar -C /project/tracer/build/_build --exclude='./bin' --exclude='./obj' -cf /tmp/nuke-source.tar .
tar -C "$nuke_directory" -xf /tmp/nuke-source.tar
rm /tmp/nuke-source.tar
printf '{"sdk":{"version":"%s","rollForward":"disable"}}\n' "$sdk_version" > "$nuke_directory/global.json"
cd "$nuke_directory"
dotnet build _build.csproj --configuration Debug --nologo

cd /project
exec dotnet "$nuke_directory/bin/Debug/_build.dll" "$@"
