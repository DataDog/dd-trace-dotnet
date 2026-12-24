To run the smoke tests locally, you can do the following.

1. Choose a `SmokeTestCategory` and `SmokeTestScenario` to run.
2. Build (or download) the required artifact for the test category you wish to run. Consult `ultimate-pipeline.yml` for the appropriate artifact.
3. Move the artifact to `./artifacts`.
4. Ensure Docker Desktop is running (in `Linux` mode for Linux categories and `Windows` mode for Windows categories).
5. Run the following command, passing in your chosen  `SmokeTestCategory` and `SmokeTestScenario`. The examples below use `LinuxX64Installer` and `ubuntu_10_0-noble` as the category and scenario:

**Windows (PowerShell):**
```powershell
.\tracer\build.ps1 RunArtifactSmokeTests CheckSmokeTestsForErrors -SmokeTestCategory 'LinuxX64Installer' -SmokeTestScenario 'ubuntu_10_0-noble' --Artifacts './artifacts'
```

**macOS/Linux:**
```bash
./tracer/build.sh RunArtifactSmokeTests CheckSmokeTestsForErrors -SmokeTestCategory 'LinuxArm64Installer' -SmokeTestScenario 'ubuntu_10_0-noble' --Artifacts './artifacts'
```

This will build the smoke test image, pull the test-agent (if not already available), set up a session, and run snapshot tests. Any failures should be shown in the logs.

## ARM64 glibc 2.17

On a native Linux ARM64 machine with Docker, download `linux-packages-linux-arm64` from one
build. Put just the combined `datadog-dotnet-apm-<version>.arm64.tar.gz` in `./artifacts/arm64` (not
the musl-only tarball). From the repository root:

```bash
sha256sum ./artifacts/arm64/datadog-dotnet-apm*.arm64.tar.gz
./tracer/build.sh RunArtifactSmokeTests CheckSmokeTestsForErrors \
  -SmokeTestCategory LinuxArm64Installer \
  -SmokeTestScenario centos7_8_0-bookworm-slim --Artifacts "$PWD/artifacts/arm64"
```

`bookworm-slim` identifies the [pinned ASP.NET Core 8 image](../../../tracer/build/_build/SmokeTests/smoke-test-images.docker-compose.yml)
that supplies `/usr/share/dotnet`. The [runtime fixture](../../../tracer/build/_build/docker/smoke.centos7-arm64.dockerfile)
runs on CentOS 7, with its original glibc and a checksum-pinned `libstdc++` for the .NET host.
This is a compatibility test, not a production image or a replacement for the ELF checks.

Record the build ID, package name and hash, image digests and both launch results.
Look for the live .NET version, `Process arch: Arm64` and `glibc: 2.17`. The app prints
`Verified open64` only after confirming that the process resolves `open64` to the packaged
wrapper and using it to open `/proc/self/exe`. The runner checks the trace snapshot, profile
receipt and crash detection for both the environment-variable and `dd-dotnet.sh` launches.