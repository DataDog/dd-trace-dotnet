# Integration support inventory

`GeneratePackageVersions` refreshes the checked-in [`supported_versions.json`](../../../../supported_versions.json)
after regenerating the test package matrices. The scheduled package bump can include inventory
changes even when no test package version changes.

Pass `--use-checked-in-support-matrix` to `GeneratePackageVersions` to export coverage from
the `LatestSpecific` matrix on disk before regeneration.

To refresh just the inventory, run `./tracer/build.ps1 GenerateSupportedVersions` (or
`./tracer/build.sh GenerateSupportedVersions`) from the repository root. Generation needs access
to NuGet.org to inspect published packages.

One Pipeline validates the checked-in file and publishes it to the Integrations Portal's S3
bucket on pushes to `master`, nightly `master` builds, and stable release tags. The snapshot is
stored under `master` or the release tag. One Pipeline skips the upload when the stored file
has identical contents.

## Supported ranges

The generator maps the CallTarget inventory (`supported_calltargets.g.json`) to published NuGet
releases by inspecting assemblies in packages and their dependencies. An attribute cap such as
`2.*.*` becomes an upper bound even when no release beyond it exists yet, provided the latest
release's assembly version tracks its package version. Otherwise the range ends at the latest
release, the highest bound the packages prove. Quartz has an open-ended listener range starting
at the test matrix's `MinVersion`.

For each tested runtime, the exporter narrows package ranges using NuGet target framework
compatibility. It checks declared dependency frameworks and inspects package assets when
the declarations do not establish a match. Unqualified dependency groups apply to any
framework. Tested releases also count as compatible, since CI can exercise packages
through framework fallback.

The inventory reports runtime-provided assemblies, such as `System.Web` and `System.Net.Http`,
under their assembly names. Their ranges use assembly versions and their `tested` package lists
are empty. `testedRuntimes` lists the runtimes that provide the assembly and run the integration's
tests in CI. `InstrumentationSupport.GetRuntimeProvider` lists these assemblies. The exporter
excludes IAST-only CallTargets and internal SDK hooks.

Each library and integration has at most one `supportedRange` expression per runtime version.
The generator merges overlapping intervals and intervals that meet at an endpoint included by at
least one of them. For example, `[1.0.0,4.0.0)` and `[4.0.0,5.0.0)` become `[1.0.0,5.0.0)`.
Disjoint intervals are joined with a comma, as required by the One Pipeline validator.
Runtime versions share a JSON row only when both the combined range and the full set of tested
package versions match. The `testedRuntimes` map uses `.NET` and `.NET Framework` as runtime names.

## Test evidence

The generator infers coverage from the test sources and the CI jobs listed in
[`Build.SupportedVersions.cs`](../Build.SupportedVersions.cs). It parses
`Datadog.Trace.ClrProfiler.IntegrationTests` with each job's preprocessor symbols and applies
the job's trait filter. Tests excluded by the filter or an `#if` provide no evidence.

- The Linux Test and DockerTest jobs contribute versions from the generated `LatestSpecific`
  matrix for the tests that consume it. This is the matrix selected with `IncludeMinorPackageVersions`
  set to false in regular CI.
- Windows and other default-sample jobs contribute the sample's `$(ApiVersion)`
  (`DEFAULT_SAMPLES`) for every framework where they run the tests. When both job types test
  the same framework, the `tested` list includes the versions from both.

The exporter matches a matrix to its package and integration name. When the names differ,
it uses the package's sole exported integration. For example, the `GraphQL7` matrix maps to
`GraphQL`. A package shared by multiple integrations needs a matching integration name.
`InstrumentationSupport.GetMatrixExclusionReason` lists the excluded matrices.
`InstrumentationSupport.GetTestClasses` maps integrations to additional test classes.
For NuGet packages, those classes contribute the version their sample references.
`InstrumentationSupport.GetSampleProjectOverride` identifies samples exercised indirectly,
such as the Lambda sidecar.

Runtime skips inside test bodies are outside this analysis.

For each package interval, the generator records only the runtime versions that tested a package
release inside that interval. One Pipeline requires non-empty `testedRuntimes` on every exported
row. The generator logs and omits intervals with no test evidence, and drops library and
integration pairs with no remaining intervals.

To validate the output locally, install the validator's dependencies as described in
[the one-pipeline README](https://github.com/DataDog/libdatadog-build#generate-supported-versions--validate-supported-versions--publish-supported-versions)
and run `python3 validate.py --language dotnet supported_versions.json`.
