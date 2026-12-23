# GitLab build and unit-test shadows

These notes describe the build and unit-test shadow implementation, not the broader experimental integration-test branch or the full migration roadmap.

## Scope and merge authority

- Windows x64 runners build the tracer, loader, Continuous Profiler, and tools, run the existing x64/x86 native-test targets, and run managed unit tests.
- Linux x64/ARM64 runners build the tracer, loader, Continuous Profiler, and tools for glibc/musl, including universal loader/wrapper builds. Both architectures run managed unit tests and invoke the native tracer, Continuous Profiler, loader and wrapper test suites.
- Integration tests, macOS jobs, coverage aggregation, and migration of signing/publication are outside this shadow's scope. Existing publication jobs do not consume shadow artifacts.

`shadow-build-unit-tests` is the only optional boundary: failures inside its child pipelines propagate to that trigger through `strategy: depend`. Individual shadow jobs are not marked `allow_failure`. Azure remains authoritative.

Windows image preparation is a shared prerequisite for existing build/signing jobs as well as the shadow, so it remains blocking when needed. The image check currently gates the entire shadow, including Linux jobs; matrix generation also uses the Windows image. It is skipped when all consumers are excluded. The shadow itself is excluded for tags, release-environment deployments, and package-version runs; see the rules in [the root pipeline](../../../.gitlab-ci.yml).

## Why generate child-pipeline YAML?

We generate YAML to keep framework lists and selection rules in NUKE, shared with Azure. Maintaining static GitLab matrices would duplicate those lists and require separate selection rules or jobs that start only to skip themselves. That creates another place to update when supported frameworks or test-selection behavior changes.

NUKE determines the applicable matrix during a job, after the parent pipeline has been created. GitLab cannot use that job's output to expand a matrix in the same pipeline. [Dynamic child pipelines](https://docs.gitlab.com/ci/pipelines/downstream_pipelines/#dynamic-child-pipelines) let us create only the selected jobs afterward, while keeping their execution steps in static templates.

Both providers therefore consume the same NUKE selection through different mechanisms:

| Provider | How the selected matrix becomes jobs |
| --- | --- |
| Azure | `GenerateVariables` publishes JSON output variables consumed by `strategy.matrix` in the static pipeline. |
| GitLab | `GenerateGitlabUnitTestsPipelines` writes YAML artifacts that trigger child pipelines. Generated jobs extend committed, static templates. |

Ordinary changes use reduced framework lists. Mainline, non-scheduled release/hotfix branch runs, relevant broad-impact changes, or `run_all_test_frameworks=true` select the full framework lists. That flag expands frameworks only; it does not enable integration tests or other test families. Keep framework and thorough-testing selection in NUKE, shared with Azure.

The generated files are **CI artifacts, not checked-in files**:

- `.gitlab/generated/windows-unit-tests.yml`
- `.gitlab/generated/linux-unit-tests.yml`
- `.gitlab/generated/linux-arm64-unit-tests.yml`

## Execution and file responsibilities

1. [build-and-unit-tests.yml](../../../.gitlab/build-and-unit-tests.yml) defines producers, the matrix-generation job, and managed-test child triggers. The `build-windows` shadow producer is separate from the root pipeline's signed `build` job. Windows and Linux tracer/profiler producers compile products and tests and execute their native suites in one NUKE invocation. Shared Windows Docker setup stays in [run-windows-container.ps1](../../../.gitlab/run-windows-container.ps1).
2. [generate-unit-tests-pipelines.ps1](../../../.gitlab/generate-unit-tests-pipelines.ps1) asks NUKE for the comparison branch, captures changed paths on the runner, then invokes [the NUKE generator](../../../tracer/build/_build/Build.Gitlab.UnitTests.cs) inside the Windows image. Both steps use the merge-request target when supplied, otherwise Azure's shared version-to-release-branch mapping. Git runs on the host because runner-specific Git alternates may be inaccessible inside the container. The script does not select frameworks itself.
3. Generated jobs extend [windows-unit-tests-child.yml](../../../.gitlab/windows-unit-tests-child.yml) or [linux-unit-tests-child.yml](../../../.gitlab/linux-unit-tests-child.yml). These templates own execution steps, runner selection, and artifact dependencies.
4. Windows and Linux tracer producers also call the existing `BuildManagedUnitTests` target before uploading `artifacts/bin` and the monitoring home. Each managed-test job downloads its corresponding producer's artifacts using `PARENT_PIPELINE_ID`, then calls only `RunManagedUnitTests --RunManagedUnitTestsFromArtifacts true --framework <TFM>`. Tests run through their projects with `--no-build --no-restore`, letting MSBuild resolve assembly names and output paths. Artifact mode explicitly sets `IsTestProject=true` because consumers lack the restored test-SDK imports; otherwise the command can succeed without running tests. A missing expected test assembly fails the job. Azure and ordinary local runs retain their existing behavior.
5. Linux image checks, producers and managed-test jobs use [linux-ci-images.sh](../../../.gitlab/linux-ci-images.sh) to resolve image references and export SDK versions directly from their same-commit checkout. There is no metadata job or environment-file artifact. The root trigger passes the chosen image repository as `SHADOW_LINUX_CI_IMAGE_BASE`; shadow jobs resolve it directly, and Linux test triggers map it to `LINUX_CI_IMAGE_BASE`. Distinct names avoid circular variable expansion while preserving overrides without forwarding all pipeline variables.
6. `check-linux-ci-images-x64` and `check-linux-ci-images-arm64` check registry manifests using the publication inventory. Each gates only its architecture's producers (and consequently their test children), without gating Windows or the other architecture. These checks never build or push images; consumer pulls still fail visibly if availability changes afterward.

Producers build the test projects' declared frameworks once; the generated matrix still selects which frameworks execute. An explicit `--framework` selects that framework in either project or artifact execution mode; project-based calls without it use the normal NUKE matrix. Test jobs consume the complete output folders, including runtime dependencies, adapters, and the Datadog logger/collector. Producers also transfer the analyzer tests' pre-cached reference-pack versions under `packages/` to avoid runtime downloads. Keep those artifact paths aligned with `Datadog.Trace.Tools.Analyzers.Tests.csproj`; producer `obj` trees and the full NuGet package cache are not transferred. The same-commit checkout is still required for test fixtures, snapshots, and the NUKE runner. Check producer duration and artifact size in CI: compiling tests has moved into producers, not disappeared.

Native suites run inside `build-windows`, `build-linux-tracer-*` and `build-linux-profiler-*`. Their results belong to those producer jobs; retry the failed producer rather than looking for a separate native-test job. A native failure in a producer required by a managed-test trigger prevents that trigger from starting. Native failures also propagate to the shadow aggregate.

Forward required variables explicitly across nested triggers: variables inherited from the root are not automatically forwarded again. The root and Windows test triggers explicitly pass `SHADOW_WINDOWS_BUILD_IMAGE_BASE`; in child pipelines (`CI_PIPELINE_SOURCE=parent_pipeline`), the Windows image helper prefers this resolved value over `WINDOWS_BUILD_IMAGE_BASE`. Root jobs and local calls ignore the shadow alias and use `WINDOWS_BUILD_IMAGE_BASE`, keeping publication tags in the same repository. Manual and scheduled overrides are preserved without forwarding unrelated pipeline variables.

Generator containers must also receive `GITLAB_CI` for NUKE to detect the GitLab host. `CI_JOB_ID` alone is insufficient: without host detection, NUKE treats execution as local and selects all frameworks.

## Images, SDKs, and shared setup

- All Linux environments, including universal, use `LINUX_DOTNET_SDK_VERSION` from [linux-build-common.yml](../../../.gitlab/linux-build-common.yml) during publication; keep it aligned with `global.json`. Consumer images inherit that SDK unchanged. Ubuntu builders use the shared glibc 2.17 sysroot; Alpine builders use the harvested musl sysroot. Shadow producers run Azure's glibc/musl `dd-dotnet` and post-strip Universal validation. NUKE source and restore inputs do not invalidate published tags: consumers refresh NUKE from the checkout without rebuilding the published environment.
- The Windows SDK remains pinned in its image definition and must be kept compatible with `global.json`. The image also enables `LongPathsEnabled` and uses a pinned Microsoft `dotnet-install.ps1` revision for the additional x64 .NET and ASP.NET Core runtime channels listed in [the Dockerfile](../../../tracer/build/_build/docker/gitlab/gitlab.windows.dockerfile), preparing it for later integration tests too. Both runtime families are installed explicitly; publication checks and logs `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` for each requested channel. Patch versions resolve only during publication, as on Linux; there is no separate runtime URL/checksum manifest. Test jobs do not install runtimes or edit this registry setting. The runner's Git long-path checkout hook remains separate.
- Windows images use content-addressed tags with automatic availability checks and manual publication after review; see [UPDATING_IMAGE.md](../../../tracer/build/_build/docker/gitlab/UPDATING_IMAGE.md) for the workflow and recovery steps.
- Windows jobs share [run-windows-container.ps1](../../../.gitlab/run-windows-container.ps1) for image lookup, the checkout mount and common environment. The launcher leaves Docker's memory limit unspecified by default; build, generator and test callers explicitly request 20 GB. Job-specific CI metadata, signing identity and test credentials remain explicit caller options. The existing signed build retains its container name/memory monitoring and artifact commands; NuGet signing retains its unspecified memory limit.
- Linux builds and unit tests share the Docker CLI image and BuildKit setting in [linux-build-common.yml](../../../.gitlab/linux-build-common.yml). Environment publication uses manual architecture/toolchain-family matrix jobs so large Docker toolchains do not accumulate in one job; ordinary producers and tests pull content-addressed images and refresh NUKE layers locally without publishing. See [UpdatingGitLabLinuxImages.md](UpdatingGitLabLinuxImages.md) for inputs, inventory and recovery steps.
- Linux producers and managed tests use [run-linux-container.sh](../../../.gitlab/run-linux-container.sh) for the checkout mount, `/project` path mapping and an explicit allowlist of project/pipeline/job/commit/runner metadata. Producers delegate through [run-nuke-linux.sh](../../../.gitlab/run-nuke-linux.sh); test jobs pass the framework as a NUKE argument and explicitly forward logger/STS variables, logger settings and `GITLAB_CI` (which affects NUKE host detection). Both platforms construct the test container's credential-free `CI_REPOSITORY_URL` from `CI_PROJECT_URL` rather than forwarding the token-bearing clone URL. Both Linux call sites explicitly request `SYS_PTRACE`; the launcher does not forward the full host environment or grant extra capabilities by default.
- Consumers use [linux-nuke.dockerfile](../../../.gitlab/linux-nuke.dockerfile) to refresh NUKE on top of the selected published image, preserving its toolchain, runtimes and certificates even when Docker has no build cache. The baked `/build` tree is replaced to remove stale sources, then jobs execute `/build/bin/Debug/_build.dll` from the local result. Local refresh layers may be cached; cold runners rebuild NUKE using the inherited package cache. Within this shadow, only managed-test containers receive CI Visibility credentials.
- The `gitlab-tester` stages in the shared Ubuntu/Alpine Dockerfiles extend `tester` with Datadog CA certificates using the same pinned multi-architecture digest. Azure/local `builder` and `tester` targets do not pull the private CA image; the devcontainer, Compose services and local build scripts explicitly select `tester`. Publication builds `builder` or `gitlab-tester` directly, without a separate overlay Dockerfile/build step. Preserve x64/ARM64 support and keep both CA pins aligned.

## Results and validation

Managed-test jobs explicitly invoke `ConfigureGitlabCiVisibility` and `RunManagedUnitTests` in the same NUKE process. The shared setup target in [Build.Gitlab.UnitTests.cs](../../../tracer/build/_build/Build.Gitlab.UnitTests.cs) obtains a temporary API key through `dd-sts` when none is configured, with a 60-second HTTP timeout and fatal missing/invalid credentials. Normal Azure/local test targets do not depend on this setup. The OIDC token is passed to the managed-test runtime container, not the Docker build; setup clears `DD_STS_OIDC_TOKEN` immediately after reading it, before any early return or request, so test processes inherit only the API key. This does not erase credentials from process memory or dumps. Never log or persist the returned credentials.

Windows shadow producers and matrix generation retain CI Identity tokens on the runner for [registry authentication](https://datadoghq.atlassian.net/wiki/spaces/SECENG/pages/4956889069), but do not forward them into their containers, which do not need an AWS role.

Results, logs, and dumps are retained on failure. Producer jobs publish native XML as GitLab JUnit reports. Windows and Linux profiler producers collect both `profiler/build_data/tests` and `artifacts/build_data/tests`: native-loader results are written to the latter. Managed TRX files remain downloadable artifacts, not native GitLab test reports; managed test telemetry is sent to CI Visibility.

Managed-test templates set `DD_TEST_LOG_ROUTINE_EVENTS=false` so the custom test framework omits STARTED/SUCCESS diagnostics at their source. Failure, skip, retry and hang diagnostics remain enabled; no console-output filter is applied. Azure and local runs keep routine logging by default.

A green ordinary run validates only its selected matrix. Before treating coverage as equivalent to Azure, check generated job lists, full-framework executions, actual test counts, retained results, and CI Visibility attribution. Local syntax checks do not validate runner access, image publication, nested artifact downloads, or credential exchange.

## Remaining migration work

- **Test signed release artifacts:** Reuse existing GitLab signing/packaging workflows so applicable tests consume the signed outputs intended for release, without rebuilding or replacing them afterward. Validate artifact provenance, signatures and downstream consumption while preserving signing credential boundaries, and evaluate Fleet Installer build coverage. Changes to production publication remain separate work. See the [review discussion](https://github.com/DataDog/dd-trace-dotnet/pull/9512#discussion_r4799271222) for background.
