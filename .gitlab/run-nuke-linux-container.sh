#!/bin/sh
set -eu

# Build fresh candidate sources outside the checkout, independently of the
# image's /build and producer bin/obj.
nuke_directory=$(mktemp -d)
tar -C /project/tracer/build/_build --exclude='./bin' --exclude='./obj' -cf /tmp/nuke-source.tar .
tar -C "$nuke_directory" -xf /tmp/nuke-source.tar
rm /tmp/nuke-source.tar
cp /project/global.json "$nuke_directory/global.json"
cd "$nuke_directory"
dotnet build _build.csproj --configuration Debug --nologo

cd /project
exec dotnet "$nuke_directory/bin/Debug/_build.dll" "$@"
