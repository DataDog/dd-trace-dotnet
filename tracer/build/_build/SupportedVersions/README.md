# Integration support inventory

Run `./tracer/build.ps1 GenerateSupportedVersions` (or `./tracer/build.sh GenerateSupportedVersions`)
from the repository root to generate the ignored root `supported_versions.json`. In CI,
one-pipeline runs `.gitlab/generate-supported-versions.sh` on every pipeline, validates the
file, and publishes it nightly from master and for each release tag.

Run `dotnet test tracer/build/SupportedVersions.Tests/SupportedVersions.Tests.csproj` to check the
generator against local fixtures. The CI generation job runs these tests before creating the inventory.

## Supported ranges

Support ranges come from the CallTarget inventory (`supported_calltargets.g.json`), mapped to
published NuGet releases by inspecting the assemblies in each package, plus the explicit Quartz
listener range. An attribute cap such as `2.*.*` becomes an upper bound even when no release
beyond it exists yet, provided the latest release's assembly version tracks its package
version. Otherwise the range ends at the latest release, the highest bound the packages prove.

Assemblies that the runtime provides, such as `System.Web` or `System.Net.Http`, have no
package releases. They are reported under their assembly name with the attribute range in
assembly versions, which on .NET 5+ match the runtime version, and an empty `tested` list.
`InstrumentationSupport.GetRuntimeProvider` lists them. IAST vulnerability detectors and
internal SDK hooks are excluded.

## Test evidence

Coverage comes from what CI runs, not from what the matrices configure. The generator parses
`Datadog.Trace.ClrProfiler.IntegrationTests` with each CI job's preprocessor symbols and
selects tests with each job's trait filter, built from the constants in `Build.Steps.cs`.
Tests that a job's filter or an `#if` excludes provide no evidence.

- The Linux Test and DockerTest jobs run every version in the checked-in LatestMinors and
  LatestSpecific matrices for the tests that consume them.
- The other jobs, including every Windows job, build each sample with its default
  `$(ApiVersion)` (`DEFAULT_SAMPLES`), so they contribute only that version.

Each matrix in `PackageVersionsGeneratorDefinitions.json` declares the instrumentation
integration it tests in `TestedIntegrationName`, so a package shared by two integrations never
shares coverage between them: the `Protobuf` matrix covers `Google.Protobuf` / `Protobuf`, not
`Google.Protobuf` / `Grpc`. `InstrumentationSupport.GetMatrixExclusionReason` lists the matrices
that provide no coverage. Integrations without a matrix, or whose tests don't consume it,
declare their test classes in `InstrumentationSupport.GetTestClasses`, and count at the version
that the test class's sample references.

Evidence is per test class, so runtime skips inside a test can't be seen.

The one-pipeline contract requires non-empty `testedRuntimes` for every range and cannot
represent unknown coverage (see
[the pinned validator](https://github.com/DataDog/libdatadog-build/blob/c7d74d1a2efccddfa4b8d8b05d1bedf7c29020cb/scripts/supported-versions/validate.py#L186-L200)).
So a supported range with no test evidence is omitted, and so is a library/integration pair
left with no ranges. The generator logs each omission.

To validate the output locally, install the validator's dependencies as described in
[the one-pipeline README](https://github.com/DataDog/libdatadog-build#generate-supported-versions--validate-supported-versions--publish-supported-versions)
and run `validate.py --language dotnet supported_versions.json`.
