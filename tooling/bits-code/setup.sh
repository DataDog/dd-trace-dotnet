#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

# The standard sandbox already supplies CMake, Clang, Make, Git, autoconf,
# libtool, and the native development headers required by the Linux build.
echo 'Installing the repository-pinned .NET SDK and test runtimes'
setup_tmp=$(mktemp -d)
trap 'rm -rf "$setup_tmp"' EXIT
curl --fail --show-error --location \
    https://github.com/dotnet/install-scripts/raw/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.sh \
    --output "$setup_tmp/dotnet-install.sh"
sdk_version=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')
bash "$setup_tmp/dotnet-install.sh" --version "$sdk_version" \
    --install-dir /usr/share/dotnet --no-path

# Install beside the baseline SDK so a fresh non-login shell uses the same host.
# .NET 7 and 8 runtimes are already present in the standard sandbox.
for channel in 3.0 3.1 5.0 6.0 9.0 10.0; do
    bash "$setup_tmp/dotnet-install.sh" --runtime aspnetcore --channel "$channel" \
        --install-dir /usr/share/dotnet --no-path --skip-non-versioned-files
done

if [[ $(uname -m) == x86_64 ]]; then
    echo 'Installing Azure Functions Core Tools for the serverless integration tests'
    functions_dir=/opt/azure-functions-core-tools/4.11.0
    if [[ ! -x "$functions_dir/func" ]]; then
        curl --fail --show-error --location \
            https://github.com/Azure/azure-functions-core-tools/releases/download/4.11.0/Azure.Functions.Cli.linux-x64.4.11.0.zip \
            --output "$setup_tmp/functions.zip"
        mkdir -p "$setup_tmp/functions" /opt/azure-functions-core-tools
        unzip -q "$setup_tmp/functions.zip" -d "$setup_tmp/functions"
        chmod +x "$setup_tmp/functions/func"
        mv -T "$setup_tmp/functions" "$functions_dir"
    fi
    ln -sfn "$functions_dir/func" /usr/local/bin/func
fi

echo 'Restoring Nuke, managed source, and development and test dependencies'
dotnet restore tracer/build/_build/_build.csproj
dotnet restore Datadog.Trace.Build.g.sln -p:Configuration=Release

echo 'Setup complete; use ./tracer/build.sh for build and test targets'
# Legacy runtime and service-dependent integration matrices use the documented
# Docker workflow; no databases or brokers are started during setup.
