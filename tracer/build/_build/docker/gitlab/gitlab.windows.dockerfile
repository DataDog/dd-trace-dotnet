# To update and deploy this image, see UPDATING_IMAGE.md
#
# To build this file locally, starting from the root directory:
# cd tracer/build/_build/docker/gitlab
# docker build -f gitlab.windows.dockerfile --tag datadog/dd-trace-dotnet-docker-build:dotnet11 .
# docker push datadog/dd-trace-dotnet-docker-build:dotnet11

# The ASP.NET image is the .NET Framework runtime image with IIS enabled. The
# GitLab build image also runs the full-IIS integration-test slice, matching
# the IIS role available on Azure's Windows test workers.
ARG BASE_IMAGE=mcr.microsoft.com/dotnet/framework/aspnet:4.8.1-windowsservercore-ltsc2022
FROM ${BASE_IMAGE}
SHELL ["powershell", "-Command", "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue';"]

USER ContainerAdministrator

# VS Build tool link found from https://learn.microsoft.com/en-gb/visualstudio/releases/2026/release-history#release-dates-and-build-numbers
# You can grab the SHA for the downloaded file using (Get-FileHash -Algorithm SHA256 $out).Hash
ENV VSBUILDTOOLS_VERSION="18.12.12405.243" \
    VSBUILDTOOLS_SHA256="5E7C32E82C89B3D69A2C818F3B06679909729B05E94609E3367BBB554D627F55" \
    VSBUILDTOOLS_DOWNLOAD_URL="https://download.visualstudio.microsoft.com/download/pr/4aa37a90-1dc9-4507-9e7b-49134341b6c4/5e7c32e82c89b3d69a2c818f3b06679909729b05e94609e3367bbb554d627f55/vs_BuildTools.exe" \
    VSBUILDTOOLS_INSTALL_ROOT="c:\devtools\vstudio"

# Install VS
COPY install_vstudio.ps1 .
RUN powershell -Command .\install_vstudio.ps1 -Version $ENV:VSBUILDTOOLS_VERSION -Sha256 $ENV:VSBUILDTOOLS_SHA256 -InstallRoot $ENV:VSBUILDTOOLS_INSTALL_ROOT $ENV:VSBUILDTOOLS_DOWNLOAD_URL

# IIS Express is not included in the Visual Studio Build Tools workload.
ENV IISEXPRESS_VERSION="10.0.2001" \
    IISEXPRESS_SHA256="18304FE8A65E397C65FE77C6E73B0ACB1556E8ED7EC9C94678DD42FA7AC1671F" \
    IISEXPRESS_DOWNLOAD_URL="https://download.microsoft.com/download/c/e/8/ce8d18f5-d4c0-45b5-b531-adecd637a1aa/iisexpress_amd64_en-US.msi"

COPY install_iisexpress.ps1 .
RUN powershell -Command .\install_iisexpress.ps1 -Version $ENV:IISEXPRESS_VERSION -Sha256 $ENV:IISEXPRESS_SHA256 -Url $ENV:IISEXPRESS_DOWNLOAD_URL

# Install SQL Server Express LocalDB for the .NET Framework SQL integration tests.
# Pin the standalone MSI instead of relying on the Express download bootstrapper.
ENV LOCALDB_VERSION="2022" \
    LOCALDB_SHA256="224D483992EF60368DAC70CEA174DCFAF43A3CA06ADA331C67DC6119A26490F6" \
    LOCALDB_DOWNLOAD_URL="https://download.microsoft.com/download/3/8/d/38de7036-2433-4207-8eae-06e247e17b25/SqlLocalDB.msi"

COPY install_localdb.ps1 .
RUN powershell -Command .\install_localdb.ps1 -Version $ENV:LOCALDB_VERSION -Sha256 $ENV:LOCALDB_SHA256 -Url $ENV:LOCALDB_DOWNLOAD_URL

# Install the same pinned Azure Functions Core Tools and Storage Emulator used
# by the Azure Windows integration-test stage. Both are needed by the dedicated
# Azure Functions matrix, and remain isolated inside each ephemeral test container.
ENV AZURE_FUNCTIONS_CORE_TOOLS_VERSION="4.0.6280" \
    AZURE_FUNCTIONS_CORE_TOOLS_DOWNLOAD_URL="https://github.com/Azure/azure-functions-core-tools/releases/download/4.0.6280/func-cli-4.0.6280-x64.msi" \
    AZURE_STORAGE_EMULATOR_VERSION="5.10" \
    AZURE_STORAGE_EMULATOR_DOWNLOAD_URL="https://go.microsoft.com/fwlink/?clcid=0x409&linkid=717179"

COPY install_azure_functions_tools.ps1 install_azure_storage_emulator.ps1 ./
RUN powershell -Command .\install_azure_functions_tools.ps1 -Version $ENV:AZURE_FUNCTIONS_CORE_TOOLS_VERSION -Url $ENV:AZURE_FUNCTIONS_CORE_TOOLS_DOWNLOAD_URL
RUN .\install_azure_storage_emulator.ps1 -Version $ENV:AZURE_STORAGE_EMULATOR_VERSION -Url $ENV:AZURE_STORAGE_EMULATOR_DOWNLOAD_URL

# Install MSMQ for the .NET Framework MSMQ integration tests.
COPY install_msmq.ps1 .
RUN powershell -Command .\install_msmq.ps1

# Install a matched headless Chrome and ChromeDriver for the Selenium CI Visibility tests.
# Versions and download links are published by the Chrome for Testing project.
ENV CHROME_VERSION="151.0.7922.77" \
    CHROME_DOWNLOAD_URL="https://storage.googleapis.com/chrome-for-testing-public/151.0.7922.77/win64/chrome-headless-shell-win64.zip" \
    CHROME_SHA256="24F22654F82ABD4FF7DEFCE511AE84EBCD7A6C4845AEFA516E0C53E3AF615ECD" \
    CHROMEDRIVER_DOWNLOAD_URL="https://storage.googleapis.com/chrome-for-testing-public/151.0.7922.77/win64/chromedriver-win64.zip" \
    CHROMEDRIVER_SHA256="ED5189D0A048FCBC16CCC6ED45B47D4E78A79184A23E2FC12A3F804F3242B7C8"

COPY install_chrome.ps1 .
RUN powershell -Command .\install_chrome.ps1 -Version $ENV:CHROME_VERSION -ChromeUrl $ENV:CHROME_DOWNLOAD_URL -ChromeSha256 $ENV:CHROME_SHA256 -ChromeDriverUrl $ENV:CHROMEDRIVER_DOWNLOAD_URL -ChromeDriverSha256 $ENV:CHROMEDRIVER_SHA256

# Install WIX
ENV WIX_VERSION="3.11.2" \
    WIX_SHA256="32bb76c478fcb356671d4aaf006ad81ca93eea32c22a9401b168fc7471feccd2"
COPY install_net35.ps1 .
RUN Powershell -Command .\install_net35.ps1

COPY install_wix.ps1 .
RUN powershell -Command .\install_wix.ps1 -Version $ENV:WIX_VERSION -Sha256 $ENV:WIX_SHA256

# Install .NET 11
# To find these links, visit https://dotnet.microsoft.com/en-us/download, click the Windows, x64 installer, and grab the download url + SHA512 hash
ENV DOTNET_VERSION="11.0.100" \
    DOTNET_DOWNLOAD_URL="https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-win-x64.exe" \
    DOTNET_SHA512="9777f9c9b8ea136a3aa5284f6bd33b0f1b3133fbc96d05d5c725683ccc101bc2fb2830c4182e199ec236c61a5e703a77b05770dcf3c881552ef77c7ada0584ff"

COPY install_dotnet.ps1 .
RUN powershell -Command .\install_dotnet.ps1  -Version $ENV:DOTNET_VERSION -Sha512 $ENV:DOTNET_SHA512 $ENV:DOTNET_DOWNLOAD_URL

# Copy the CI Identities GitLab Job Client
COPY --from=registry.ddbuild.io/ci-identities/ci-identities-gitlab-job-client:v0.6.3-windows-amd64 C:/ci-identities-gitlab-job-client.exe c:/devtools/ci-identities-gitlab-job-client.exe

# Java and code signing tool environment variables
ENV JAVA_VERSION "25.0.1"
ENV JAVA_SHA256 "d56bed274adb2b16deea2dce3f21718d1b0dcdbe2253bc5cc332b525cbcd1fd1"

# Install JAVA
COPY helpers.ps1 install_java.ps1 ./
RUN powershell -Command .\install_java.ps1

# Install Windows Code Signer
COPY --from=registry.ddbuild.io/windows-code-signer/go:v0.7.0 c:/windows-code-signer/windows-code-signer.exe c:/devtools/windows-code-signer.exe

# Install vcpkg and pre-fetch its helper toolchain. 
# Keep VCPKG_VERSION in sync with the vcpkgVersion constant in
# Build.Steps.cs. See UPDATING_IMAGE.md.
ENV VCPKG_VERSION="2024.11.16" \
    VCPKG_ROOT="C:\vcpkg"

COPY install_vcpkg.ps1 .
RUN powershell -Command .\install_vcpkg.ps1 -Version $ENV:VCPKG_VERSION -InstallRoot $ENV:VCPKG_ROOT

# Container configuration and x64 runtimes shared by build and test jobs.
# .NET Framework 4.8 comes from the base image; .NET 11 comes from the SDK above.
RUN New-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -Name LongPathsEnabled -PropertyType DWord -Value 1 -Force | Out-Null
# Resolve runtime patches only during image publication, as in the Linux test images.
RUN Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 -Uri 'https://raw.githubusercontent.com/dotnet/install-scripts/2bdc7f2c6e00d60be57f552b8a8aab71512dbcb2/src/dotnet-install.ps1' -OutFile dotnet-install.ps1; \
    $channels = @('3.0', '3.1', '5.0', '6.0', '7.0', '8.0', '9.0', '10.0'); \
    $dotnetRoot = Join-Path $env:ProgramFiles 'dotnet'; \
    foreach ($channel in $channels) { \
        foreach ($runtime in @('dotnet', 'aspnetcore')) { \
            powershell -NoProfile -ExecutionPolicy Bypass -File .\dotnet-install.ps1 -Runtime $runtime -Channel $channel -Architecture x64 -InstallDir $dotnetRoot -NoPath -SkipNonVersionedFiles -DownloadTimeout 120; \
            if ($LASTEXITCODE -ne 0) { throw ('Installing {0} {1} runtime failed ({2})' -f $runtime, $channel, $LASTEXITCODE) }; \
        }; \
    }; \
    $installedRuntimes = & (Join-Path $dotnetRoot 'dotnet.exe') --list-runtimes; \
    if ($LASTEXITCODE -ne 0) { throw 'Could not list installed .NET runtimes' }; \
    foreach ($channel in $channels) { \
        foreach ($sharedFramework in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) { \
            $runtimePattern = '^' + [regex]::Escape($sharedFramework) + ' ' + [regex]::Escape($channel) + '\.'; \
            if (-not ($installedRuntimes -match $runtimePattern)) { throw ('Missing {0} {1} runtime' -f $sharedFramework, $channel) }; \
        }; \
    }; \
    $installedRuntimes; \
    Remove-Item -LiteralPath .\dotnet-install.ps1

# Copy everything else
COPY . .
ENTRYPOINT ["/entrypoint.bat"]
