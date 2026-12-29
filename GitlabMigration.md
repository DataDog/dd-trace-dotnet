# GitLab CI migration plan and findings

Last updated: 2026-12-29

## Purpose

Migrate `dd-trace-dotnet` CI from Azure DevOps to GitLab without rewriting the NUKE build system. GitLab starts as non-blocking shadow execution while Azure remains authoritative. Each slice transfers authority only after satisfying the migration RFC's validation and promotion gates; the two providers are never simultaneously required for the same slice.

This document combines:

- Guidance received from the CI Infrastructure team.
- The proposed phased migration plan.
- Completed Windows GitLab performance and log-quality work.
- Findings from the Windows runner-image and vcpkg investigations.
- The remaining implementation and validation work.

## Help and documentation

### Internal documentation

- [Windows Runners V2](https://datadoghq.atlassian.net/wiki/spaces/DEVX/pages/5091983382/Windows+Runners+V2)
- [Create custom macOS Runner](https://datadoghq.atlassian.net/wiki/spaces/DEVX/pages/3457515540/Create+custom+macOS+Runner)
- [Getting Started with macOS Runners](https://datadoghq.atlassian.net/wiki/spaces/DEVX/pages/3557065191/Getting+Started+with+macOS+Runners)
- [Onboarding To GitLab CI](https://datadoghq.atlassian.net/wiki/spaces/DEVX/pages/2411528655/Onboarding+To+Gitlab+CI)
- [GitLab User Documentation](https://datadoghq.atlassian.net/wiki/spaces/DEVX/pages/2411561449/Gitlab+User+Documentation)
- [Using CI Identities](https://datadoghq.atlassian.net/wiki/spaces/SECENG/pages/5324145720/Using+CI+Identities)
- [GitLab CI/CD YAML reference](https://docs.gitlab.com/ci/yaml/)
- [GitLab CI/CD variables](https://docs.gitlab.com/ci/variables/)
- [CI job-sizing dashboard](https://app.datadoghq.com/dashboard/vev-54z-7wr/)

## Current state

CI is split across Azure DevOps and GitLab. Unless explicitly identified as merged, the implementation and coverage described here refer to the experimental [PR #8964](https://github.com/DataDog/dd-trace-dotnet/pull/8964), not `master`. The detailed measurements and failed experiments later in this document are historical evidence, not a claim that the latest pipeline is green. The table below and the **Open decisions and risks** section summarize implementation progress; the migration RFC governs promotion and retirement.

- `.azure-pipelines/ultimate-pipeline.yml` contains the full build and test matrix, with 80 top-level stages at the time of this update.
- Azure DevOps covers Windows, Linux x64 and ARM64, glibc and musl, macOS, unit tests, integration tests, smoke tests, profiler tests, packaging, and publishing.
- GitLab runs generated managed-unit-test matrices on Windows, Linux x64, Linux ARM64, and macOS. Generated integration-test matrices now cover Windows x64/x86 and Linux x64/ARM64, with glibc and musl coverage on Linux. Packaging/publishing work and benchmarks continue to run alongside the migration jobs.
- Existing GitLab jobs import Azure artifacts through `.gitlab/download-single-step-artifacts.sh` and `.gitlab/download-serverless-artifacts.sh`.
- The implementation uses generated child configurations under `.gitlab/generated` and reusable child templates under `.gitlab` instead of the originally proposed `.gitlab/ci/` layout.

The long-term goal is to host the entire build and test pipeline in GitLab, remove the cross-CI artifact handoff, and retire Azure DevOps as each slice satisfies the RFC's parity and rollback requirements.

### Master build/unit foundations integrated (2026-12-23)

PR #9512 has merged into `master`. The experimental branch reuses its image helpers, Linux producer targets, and artifact-based managed unit-test consumers while keeping the existing root pipeline and integration suites; it does not launch a duplicate build/unit shadow child pipeline.

- Linux producers and consumers use the published Ubuntu, Alpine, and universal toolchains and refresh NUKE from the checkout without replacing the published toolchain. The retired Debian/CentOS Dockerfiles are no longer used. SDK pins now match `global.json` (`11.0.100`).
- Docker-dependent integration jobs tag the prepared GitLab tester image with the local image name expected by Azure's Compose services, using the same SDK pin. Both x64 and ARM64 services therefore reuse that image without rebuilding the unmodified `tester` stage. Azure's Compose definitions and dependency orchestration remain unchanged; validate actual Docker-dependent jobs in CI.
- Multi-version samples use one static Windows matrix in the parent pipeline, matching Azure's `build_samples.multi_version` framework list, including net48 and netcoreapp2.1. Both Linux child pipelines wait for that matrix and fetch only their matching framework's artifacts from the same parent pipeline; they no longer launch duplicate Windows sample jobs. As in Azure, reduced test runs still build the full sample matrix. These are sample builds, not additional unit/integration test cells, and the NUKE sample-build commands remain unchanged. Validate the cross-pipeline matrix artifact handoff in CI.
- Managed unit tests execute producer-built binaries. Intermediate reference assemblies remain in experimental producer artifacts for integration consumers that still build tests and samples.
- Windows retains the IIS-enabled ASP.NET base, updated to .NET Framework 4.8.1, and its integration dependencies (IIS Express, LocalDB, MSMQ, and Functions tools). Selenium remains disabled pending investigation of a supported container-based setup.
- Windows x86 Debugger and dedicated IIS/GAC tests must replace the producer's x64 native DLLs in their test output directories. `BuildDebuggerIntegrationTests` and `BuildAspNetIntegrationTests` depend on the existing `CopyNativeFilesForTests` target, ordered before their test runners; it selects `monitoring-home/win-{TargetPlatform}`. Pipeline `164404987` confirmed all x86 Debugger and dedicated IIS/GAC cells pass with this fix.
- Native-copy ordering must also preserve Linux stripping: `CopyNativeFilesForTests` runs after `ExtractDebugInfoLinux` when both are selected. Adding the Windows dependencies changed the incidental order in pipeline `164392708`, copying unstripped tracer libraries into every test output and causing all four Linux tracer artifact uploads to fail with HTTP 413 despite successful builds. Pipeline `164404987` confirmed all four Linux tracer producers upload successfully with the explicit ordering, preserving required artifacts and debug-symbol outputs without forcing extraction in other jobs.
- dd-dotnet IIS checks retain per-test GAC registration/removal so `NoGac` still tests an empty GAC. They invoke the existing Windows SDK `gacutil.exe` directly for `monitoring-home/net461/Datadog.Trace.dll`, avoiding the nested NUKE process that collided with the parent build's `.nuke/temp/build.log` in pipeline `164404987`. Failures report the exit code and captured stdout/stderr. Windows CI confirmation remains pending.
- The process-name instrumentation tests publish for the test process's architecture, explicitly setting `Platform=AnyCPU` to override the Windows image's inherited `Platform=x64`. This keeps x86 apphosts compatible with the x86 native loader; Windows CI confirmation remains pending.
- Image availability checks are read-only. Missing images require reviewed manual publication through the root image jobs before consumers can run; see [Windows image updates](tracer/build/_build/docker/gitlab/UPDATING_IMAGE.md) and [Linux image updates](docs/development/CI/UpdatingGitLabLinuxImages.md).
- The experimental root reuses master's runner-side Git diff collection and NUKE unit-test generator, with integration/macOS generation explicitly enabled. NUKE selects frameworks and reuses Azure's CODEOWNERS/common-change and per-area force rules for ASM, CI Visibility, and Debugger; Tracer and Docker cells remain unconditional as in Azure. The comparison branch follows NUKE's version-to-release mapping unless an MR target is supplied. `run_all_test_frameworks` expands TFMs without forcing unrelated areas. Validate ordinary, broad-impact, mainline, scheduled, and per-area forced selections before extracting the integration-test PR; prior green runs do not validate this wiring.
- Selection/artifact validation: the NUKE build, 16 generated-matrix scenarios, YAML artifact/template checks, and mocked Windows wrapper checks pass. In the December 29 [normal](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/164373803) and [full-framework](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/164376551) runs, all 11 shared sample builds and all Linux integration jobs passed (116 normal / 210 full), confirming shared artifact downloads. Those runs still showed recurring Windows x86 native-copy and dd-dotnet IIS/GAC setup failures. The full run also had one ARM64 net7 test-host crash and an isolated Windows net8 x86 failure. These runs validate the Linux wiring, not overall parity or promotion.
- Latest full-framework validation: [pipeline `164404987`](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/164404987) passed all 210 Linux integration cells, all 52 Windows/Linux unit-test jobs, all Linux producers, and all shared sample builds. Windows integration passed 138/142 cells; the remaining failures were two dd-dotnet GAC setup jobs, the net8 x86 process-name job, and one isolated netcoreapp3.0 Debugger CLR crash. macOS remains runner-blocked. The setup fixes above still need a new CI run; the isolated CLR crash is unchanged.

### Status at a glance

| Area | Current GitLab state | Remaining work |
| --- | --- | --- |
| Platform builds | Windows, Linux x64/ARM64 for glibc and musl, and macOS amd64 producers are implemented. Linux profiler and universal loader/wrapper producers are also present. | Validate new producer changes over repeated pipelines and add variants only when Azure parity requires them. |
| Managed unit tests | Generated matrices cover the Azure-selected TFMs on Windows, Linux x64, Linux ARM64, and macOS. Normal and thorough matrices have completed successfully. | Add code-coverage mode and decide whether managed TRX results should be converted for GitLab's test-report UI. |
| Native unit tests | Windows x64/x86 and Linux x64/ARM64 producers invoke the native tracer, loader, wrapper, and profiler suites where applicable; macOS native suites remain outside this experimental coverage. | Preserve retry and artifact parity and validate newly changed Linux producer paths. |
| Integration tests | Generated Windows x64/x86 and Linux x64/ARM64 matrices cover Tracer, ASM, CI Visibility, Debugger, and the documented dependency-specific cases. | Add macOS and profiler integration tests. GitLab Selenium is temporarily disabled pending investigation of a container-based setup on supported shared runners; Azure coverage is unchanged. Windows Docker-dependent coverage remains deferred while Azure's equivalent setup is disabled. |
| Packaging and publishing | Existing GitLab jobs build, sign, and publish selected artifacts while release workflows still consume some Azure outputs. | Establish complete artifact equivalence, migrate remaining packages and smoke-test consumers, then remove cross-CI download scripts. |
| Switchover | Experimental GitLab execution exists alongside Azure; this is not yet a promoted replacement. | Apply the migration RFC's promotion gates, migrate status/reporting dependencies, and retire Azure incrementally. |

### Post-rebase compatibility fixes (2026-09-28)

Rebasing onto `master` exposed four integration gaps, now corrected in the experimental branch:

- **SDK alignment:** Windows, Linux, and macOS build/test settings now match `global.json` (`11.0.100-rc.2.26504.105`). The Windows installer URL and SHA-512 checksum match Microsoft's RC2 release metadata; the Dockerfile change gives the image a new content-addressed tag, which the image producer builds before consumers run. The intentional SDK 7 native/universal paths remain unchanged. macOS accepts `net11.0` and installs the .NET 10 runtime separately for `net10.0` tests. Before this correction, Linux failed with `NETSDK1045` and macOS could not resolve the requested SDK. Keep the GitLab SDK pins synchronized when `global.json` changes.
- **CI Visibility coverage:** dedicated `:ci-visibility` integration cells run with `Area=CIVisibility` for every selected Windows x64/x86 and Linux x64/ARM64 Debian/Alpine configuration. These are required because master's regular Tracer filter now explicitly excludes CI Visibility tests. Linux cells also invoke the existing `CompilePlatformSpecificSamples` setup; the separate Selenium job is now temporarily disabled.
- **Fixture restore:** GitLab restores both DuckTyping fixture projects before building them, preserving their `netstandard2.0` target and Shared-before-Target ordering. Azure's existing restore behavior is unchanged.
- **Framework evaluation:** the five GitLab test-selection queries now use master's out-of-process `TryGetTargetFrameworks()` through `TargetsFramework`. An evaluation failure stops the build with the project name instead of silently omitting tests or reintroducing in-process MSBuild assembly conflicts.

Local YAML, PowerShell, whitespace, SDK-consistency, and focused framework-helper checks passed. The subsequent pipeline passed the platform builds and Linux/macOS unit tests, but full test validation remains incomplete as described below. SDK 11 was unavailable locally and Docker was stopped during local validation.

### Windows build follow-ups (2026-10-22)

[Pipeline 146719241](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/146719241), at `00054de75e`, passed Linux/macOS producers and managed unit-test child pipelines after the RC2 update. Two Windows build jobs failed; Windows unit tests and integration child pipelines were skipped, so those suites remain unvalidated in this run.

- **Windows `build`:** a missing PowerShell continuation before `--NugetPackageDirectory` caused a parse error and subsequent Docker failures. Restore the continuation and leave packaging/signing in the existing step after native tests, rather than invoking them twice.
- **`build-samples-standalone`:** `Samples.GoogleProtobuf` failed to resolve its generated `Sample` namespace on `net7.0`. Its existing generation step overwrote the same tracked `Sample.cs` across parallel frameworks/package versions, consistent with a race already noted in the project. Generate and compile it under the framework/package-specific intermediate directory instead; leave the tracked source unchanged.

Local validation passed PowerShell parsing and a parallel build of all 11 sample frameworks with SDK 11 RC2 (zero warnings/errors). MSBuild evaluation confirmed distinct intermediate paths for explicit package versions. The fixes still require a GitLab run.

### Windows .NET Framework CI Visibility follow-up (2026-10-22)

[Pipeline 146756580](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/146756580) passed the previously failing Windows build jobs, then exposed missing-testhost failures in both x86 and x64 `net48:ci-visibility` jobs. Local VSTest diagnostics reproduced the cause: samples omit `TargetFrameworkAttribute`, so the SDK runner inferred `.NETCoreApp,Version=v1.0` instead of .NET Framework and selected the wrong test host.

The shared launcher now supplies `/Framework:<sample TFM>` for .NET Framework samples, honoring explicit framework overrides. Direct `dotnet exec`/MTP and .NET Core paths are unchanged. This removes the ambiguous runtime inference rather than skipping tests or changing their assertions. The helper builds cleanly for `net48`; local MSTest sample discovery and a passing sample test succeed on x86 and x64 with `/Framework:net48`. Full instrumented CI validation remains pending.

### Integration follow-ups (2026-10-23)

[Pipeline 146785963](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/146785963), at `f371da5d7f`, passed the builds and all four managed unit-test child pipelines. Integration failures remain:

- **Windows .NET Framework CI Visibility:** explicit framework selection removed the missing-testhost failures. Both architectures now have one failing empty-run discovery case: the SDK's CoreCLR VSTest runner was not instrumented because the sample targets .NET Framework. The launcher now enables CoreCLR instrumentation for this path alongside the existing Framework testhost instrumentation. A focused local x64 empty-run check emitted zero sessions before the fix and exactly one afterward; the helper builds cleanly for `net48`. Full x86/x64 CI validation remains pending.
- **Linux x64 Docker / Azure Functions:** Event Grid delivery logs target `host.docker.internal`, whereas the Functions host runs in the test container. The GitLab launcher now sets `EVENTGRID_WEBHOOK_HOST=integrationtests`, matching Azure. Shell syntax validation passed; Docker was unavailable locally, so delivery and the subsequent messaging tests still need a CI rerun.
- **Linux OpenTelemetry context tests:** recurring `process_vm_readv` failures affect x64/ARM64 Tracer jobs on glibc and musl. `SYS_PTRACE` is already enabled. The reader now includes the native error number and description in its exception to distinguish permission failures from invalid addresses or other syscall errors. The cause remains unresolved; no privilege broadening, skips, or assertion changes were made.

The next run, [pipeline 146977737](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/146977737) at `2a8f7a01eb`, passed all managed unit-test child pipelines and the Windows integration child pipeline. Follow-up findings:

- **Linux context tests:** all 18 failing Tracer cells report the same two `OtelThreadContextTests` failures. The added diagnostics identify `errno 38: Function not implemented` (`ENOSYS`), rather than a conventional permission-denied error. This does not establish whether the syscall is unavailable or filtered by runner policy.
- **Artifact uploads:** two CI Visibility cells (Alpine x64 .NET 10 and Debian x64 .NET 11) completed tests and log validation successfully, then stalled in artifact upload until the 90-minute job timeout. Two Alpine Tracer cells also stalled uploading their failure artifacts. These runner-stage stalls are separate from test failures and also appeared in the build/unit shadow PR #9512; increasing test timeouts is not an established fix.
- **Azure regression:** [build 212293](https://dev.azure.com/datadoghq/dd-trace-dotnet/_build/results?buildId=212293) failed x86/x64 .NET Framework ASM tests on every retry because `TestInstrumentedUnitTests` already supplies `/Framework`, and the shared launcher added a second value. The launcher now preserves explicit caller arguments while retaining the default framework selection needed by CI Visibility samples. Focused argument checks pass; full instrumented validation requires the next CI run.

[Pipeline 147055596](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/147055596), at `84e5c30f58`, again passed all managed unit-test children and Windows integration tests. The 18 Linux Tracer jobs still failed; sampled logs confirm the same `ENOSYS` error. Artifact-upload timeouts did not recur. [Azure build 212336](https://dev.azure.com/datadoghq/dd-trace-dotnet/_build/results?buildId=212336) passed the previously failing Windows ASM jobs but had a separate 90-minute Alpine ARM64 .NET 5 CI Visibility build-setup timeout.

`OtelThreadContextTests.PublishesThreadContextWithoutDisturbingTracing` and `IsInertWhenDisabled` were introduced on `master` by [PR #9147](https://github.com/DataDog/dd-trace-dotnet/pull/9147) on September 30, not by the migration. They use `process_vm_readv` to read their own sample child process. `SYS_PTRACE` is already enabled in the GitLab test container. The recurring failure is an environment-compatibility issue, not evidence of a flaky assertion or a confirmed security prohibition.

The test-only reader now falls back to `/proc/<child-pid>/mem` only for `ENOSYS`, retaining the existing context parsing, consistency checks, and assertions. The fallback uses the existing process permissions; permission errors and other syscall failures do not activate it, and incomplete reads still fail. Docker checks on Linux x64 glibc and Alpine/musl compiled the actual reader and used an additional restrictive seccomp filter to simulate `ENOSYS`: child-memory and offset reads passed, invalid/partial reads failed, and `EPERM`, `EFAULT`, and `ESRCH` remained errors. Full instrumented tests, older runtimes, ARM64, and the GitLab runner environment still require CI validation. If the fallback also fails there, ask CI Infrastructure about syscall availability/filtering and permitted child-memory access; do not broaden privileges or skip coverage.

### Reviewed CI results and follow-ups (2026-09-30)

[Pipeline 141167767](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/141167767), at `7cdae62343`, passed all four unit-test child pipelines and all Windows and Debian CI Visibility cells. Seven Alpine CI Visibility cells passed their test assertions but failed `CheckBuildLogsForErrors`: x64 .NET 3.1/9/10 reported writer mutex timeouts, while ARM64 .NET 5/6/9/10 reported IPC mutex-creation failures with missing `/tmp/.dotnet/lockfiles/session1/` paths. Alpine .NET 11 passed on both architectures. This confirms recurrence across runs, not a failure in every Alpine configuration; the underlying IPC cause remains unresolved.

**Azure comparison:** [Azure build 210295](https://dev.azure.com/datadoghq/dd-trace-dotnet/_build/results?buildId=210295&view=results) has green Alpine CI Visibility jobs, but the affected `XUnitImpactedTests` are skipped rather than passed. The x64 .NET 10 TRX records `GitBranchBasedImpactDetection`, `BaseShaFromPr`, and `DisabledByEnvVar` as `NotExecuted` because "Git not available or not properly configured in current environment"; `EnabledBySettings` has a separate explicit Alpine skip. GitLab's checkout preparation allows the first three to execute and expose the IPC errors. Azure's green status therefore does not establish parity for these paths. The experimental branch now temporarily skips those three tests on Alpine, with the IPC symptoms and re-enable condition documented in `XUnitImpactedTests.cs`. This platform-wide workaround also skips the previously passing .NET 11 cases; it is a coverage gap, not an IPC fix, and still needs CI validation.

[Pipeline 140901788](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/140901788), at `f7ae726438`, passed all four unit-test child pipelines but failed 110 integration jobs. Sampled Linux x64/ARM64 and Windows regular, CI Visibility, Selenium, and Azure Functions jobs share a compilation blocker: `SA1202` on the new cleanup regression test, which was placed after private helpers. Commit `7cdae62343` moves the test alongside the other public tests without changing its behavior. An isolated method-ordering check using the repository's StyleCop version reproduced the old violation and passed the corrected ordering. Full project/CI validation remains pending.

Three parent artifact-download jobs also exhausted their 40-minute polling window waiting for Azure build `210245`. Its serverless, SSI, and runner-tool artifacts were subsequently published (producer stages completed around 14:15, 14:41, and 14:46 UTC, respectively), after the GitLab jobs timed out around 13:56–14:03. All three artifacts are now present, so those download jobs can be retried. This is distinct from the integration compilation error; neither the download timeout nor artifact provenance checks were changed.

[Pipeline 140649168](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/140649168), at commit `6c1cc4c826`, failed in test child pipelines. The Windows image, all parent build jobs, and Linux/macOS unit-test pipelines passed. This confirms the LocalDB download correction: the image now installs the checksum-pinned SQL Server 2022 standalone MSI instead of the bootstrapper URL that returned 404.

Follow-up commit `79a5eee534` exposes vcpkg's existing Git executable on the Windows image's `PATH` for CODEOWNERS tests and installs the .NET 8 runtime required by the CI Visibility runner tool for each Windows job's architecture. PowerShell syntax and whitespace checks passed; these fixes still need CI validation.

Consecutive pipelines `140838844` and `140839023` exposed an image-publication race: the second push had no image-file changes, so its consumers started before the first pipeline published image `31cc48ba2e20`. The image check now runs as a required `.pre` job in every pipeline, serialized across pipelines, and skips rebuilding existing hashes. Signing also explicitly depends on it. This ordering fix still needs CI validation.

Local YAML and dependency checks passed. Validate the race fix with two consecutive pushes sharing a missing image hash: one job must publish the image, the other must subsequently find it and skip rebuilding, and Windows consumers must wait for their own image job to succeed. The shared `windows-ci-image` resource group serializes only image jobs, not all Windows builds; checks for other hashes can also wait behind an active image build. Documentation inside the image directory contributes to the hash, so updating `UPDATING_IMAGE.md` also produces a new image tag.

Partial results from [pipeline 140847758](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/140847758), at `9aaade9284`: all Windows, Linux, and macOS unit-test children passed. The Windows image finished at 09:53:39 UTC, followed by both Windows build consumers at 09:53:42; both builds passed. This validates same-pipeline ordering, not yet the two-pipeline race scenario. Reviewed Windows .NET 10/11 CI Visibility jobs also passed the coverage-memory test after the .NET 8 setup fix.

Outstanding findings:

- **Alpine IPC: investigation deferred, tests temporarily skipped.** Pipeline `141167767` repeats the x64 writer mutex timeouts and ARM64 missing-lockfile errors described above. Retained x64 logs show preceding abandoned-mutex errors, and the reader's exception path returns without releasing acquired ownership; this is a candidate contributor, not a confirmed explanation for both symptoms. The temporary Alpine skips above leave the IPC implementation and log validation unchanged. Resolve the failures and restore coverage before treating these paths as validated.
- **Windows CI Visibility session isolation:** the shared CI test setup clears inherited Datadog/W3C/B3 context and session metadata in child-process overrides only, preserving outer-job telemetry and explicit session injection. In [pipeline 140874297](https://gitlab.ddbuild.io/DataDog/apm-reliability/dd-trace-dotnet/-/pipelines/140874297), at `4603b17ba8`, the reviewed x86 .NET 10 job `2089163240` passed `PipesXUnitTests.SubmitTraces` and the profiler integration assembly (19 passed, 2 skipped). This provides CI evidence for the previous missing-`test.command` fix; it does not establish that all CI Visibility jobs are green.
- **Windows runner test cleanup:** the same pipeline has 17 `ConfigureCiCommandTests` failures in reviewed Windows .NET 3.1, 9, 10, and 11 jobs, with `UnauthorizedAccessException` deleting temporary Git `.idx` files during fixture disposal. The test cleanup now clears read-only file attributes without traversing reparse points. Regression cases cover root and nested temporary files; a focused Windows harness reproduced the old deletion failure and passed with the updated helper. Full-suite/CI validation remains pending; no production code or test assertions were relaxed.
- **Alpine ARM64 CI Visibility:** jobs `2088846148` (.NET 5) and `2088846206` (.NET 6) in pipeline `140847758` again passed test execution but failed log validation on `XUnitImpactedTests` IPC mutex-creation errors. This is now a cross-run recurring symptom requiring investigation, separate from the Windows session-isolation fix; no IPC implementation or log exclusions were changed.
- **Windows x86 Tracer:** pipelines `141167767` and `141203997` each failed 19 `net10.0` `dd-dotnet` tests loading `Datadog.Trace.Tools.Shared`. Producer job `2093301559` first builds the managed library, then publishes `dd-dotnet` for `win-x64`, overwriting the library's shared .NET 10 output. Inspection of its retained DLL confirms AMD64/PE32+, while the .NET 11 output remains AnyCPU. Integration consumers build with `--no-dependencies`, reusing this incompatible output in the x86 test host. `CompileIntegrationTests` now explicitly rebuilds `Tools.Shared` as AnyCPU, restoring packages and disabling incremental compilation, before compiling Windows GitLab tests when the selected TFM includes `dd-dotnet` tests. Azure and Linux paths are unchanged; CI validation is pending.

### Standalone improvements extracted from the experiment

These PRs can be reviewed independently of the migration. Status checked on 2026-09-28; open does not imply merged or validated by a green pipeline.

| PR | Improvement | Status |
| --- | --- | --- |
| [#9316](https://github.com/DataDog/dd-trace-dotnet/pull/9316) | Bounded CI image download retries and installer timeouts, including child-process termination on Alpine. | Open |
| [#9318](https://github.com/DataDog/dd-trace-dotnet/pull/9318) | Remove unnecessary ASP.NET Core module registrations from classic IIS test configurations. | Open |
| [#9319](https://github.com/DataDog/dd-trace-dotnet/pull/9319) | Isolate impacted-test Git caches. | Open |
| [#9320](https://github.com/DataDog/dd-trace-dotnet/pull/9320) | Isolate mocked CI-provider tests from the enclosing CI environment. | Open |
| [#9322](https://github.com/DataDog/dd-trace-dotnet/pull/9322) | Build the managed runner with both `Platform` and `PlatformTarget` set to `AnyCPU`. | Open; shared-helper alternative under investigation |
| [#9323](https://github.com/DataDog/dd-trace-dotnet/pull/9323) | Retry vcpkg downloads and automatically create changed Windows CI images before consumers run. | Open |

When these merge, reconcile the experimental branch with `master` and retain the rationale below rather than maintaining duplicate fixes.

### Why these fixes were needed

- **IIS Express and ANCM:** the Windows image installs checksum-pinned ANCM V1/V2 IIS Express packages for both x64 and x86; shared ASP.NET Core runtimes alone do not supply these modules. Regular Windows integration jobs include IIS Express tests, matching Azure's selection, while the dedicated net48 IIS/GAC suite remains separate. Classic ASP.NET tests still remove unnecessary ANCM registrations ([original fix](https://github.com/DataDog/dd-trace-dotnet/commit/3615eee34ba2c0224adf2563d2ca63f7769da783)). Rebuild/publish the Windows image and validate ASP.NET Core IIS Express in-process/out-of-process cases in CI before extracting this coverage into the migration PR.
- **Managed runner architecture:** the [original runner fix](https://github.com/DataDog/dd-trace-dotnet/commit/a806790b5319e1594cdf390656e00af9c211fc80) records that an inherited `PlatformTarget=x64` can survive `Platform=AnyCPU`, preventing the managed runner from being usable by both x86 and x64 test hosts. Local MSBuild property evaluation reproduced the inheritance behavior; the original test failure is not retained here. Changing all `SetTargetPlatformAnyCPU()` overloads remains under investigation because callers include RID-specific publishing.
- **Download deadlines:** an Alpine runtime download previously exhausted the integration job's 90-minute timeout. Retry counts alone do not bound a hung attempt. #9316 uses GNU `timeout` to signal the installer's process group, including child downloaders, before retrying. Existing mock checks of the parent process alone did not validate that requirement. Image-layer reuse depends on the available Docker cache; a fresh runner is not guaranteed to avoid reinstalling dependencies.
- **Windows image publication:** changing any hashed image input, including `install_vcpkg.ps1`, produces a new required image tag. #9323 initially failed with a missing manifest, before the installer could run. Its follow-up extracts automatic image creation from #8964; an image already published for the experimental branch is not necessarily the image required by the standalone PR.

## Runner guidance

| Workload | Runner tags | Characteristics and intended use |
| --- | --- | --- |
| Linux without a Docker daemon | `arch:amd64`, `arch:arm64` | Kubernetes pod runners. A job may specify its image, sidecars, CPU, and memory. Docker images can be built through the remote BuildKit executor. |
| Linux requiring Docker | `docker-in-docker:amd64`, `docker-in-docker:arm64` | Kubernetes microVM runners with a Docker daemon. Use for Testcontainers, Docker Compose, `kind`, and similar workloads. |
| Windows | `windows-v2:2019`, `windows-v2:2022`, `windows-v2:2025` | Shared, persistent runners. Jobs should use Docker images to isolate dependencies and state. |
| Shared macOS | `macos:sonoma-arm64`, `macos:sonoma-amd64` | Shared native macOS runners available across repositories. |
| Dedicated macOS | Team-specific | Available when a specialized configuration is required; follow the custom-runner documentation. |

### CI Infrastructure recommendations

- Avoid full clones, especially in large repositories.
- Keep the number of jobs within reason because concurrent capacity is shared across repositories.
- Public repositories must not depend on private repositories.
- Use the job-sizing dashboard to select appropriate CPU and memory for Kubernetes jobs.
- On Windows, pre-pull frequently used images into the runner AMI.
- Structure Dockerfiles so frequently changing layers appear late and do not invalidate stable, expensive layers.

## Migration principles

- Keep Azure authoritative until each replacement slice passes the RFC's promotion gates.
- Add GitLab shadows without changing existing Azure behavior; cut over and retire slices independently.
- Reuse NUKE targets as the unit of work.
- Do not rewrite build logic in YAML.
- Keep platform-specific setup in shared templates.
- Use shallow fetches where possible.
- Build and test platforms in parallel.
- Publish artifacts from each platform build and consume them through explicit `needs`.
- Keep experimental jobs reversible through narrowly scoped `rules` while they are being validated.
- Measure correctness, duration, queueing, artifact size, and runner utilization before expanding the matrix.

## Implementation history and findings

### Windows compiler parallelism and memory

[PR #8925](https://github.com/DataDog/dd-trace-dotnet/pull/8925) is merged.

It:

- Enables MSVC multiprocessor compilation.
- Caps `CL_MPCount` at the runner's 16 logical processors.
- Raises the Windows build-container limit from 10 GB to 20 GB.
- Logs runner RAM and logical processors.
- Measures peak container memory during the build.

The runner reported 31.2 GB total RAM and 26.6 GB free before the build. Peak usage with `/MP16` was approximately 9.1 GiB, leaving reasonable headroom within the 20 GB limit.

Measured results:

| Configuration | NUKE | Native compilation | End-to-end | Peak container memory |
| --- | ---: | ---: | ---: | ---: |
| Baseline, MP disabled / 10 GB | 31:45 | 24:52 | ~40 min | Not measured |
| MP2 / 10 GB | 22:27 | 14:40 | ~29–31 min | Not measured |
| MP3 / 10 GB | Not measured | Not measured | ~24–28 min | Not measured |
| MP4 / 16 GB | 15:00–15:54 | Not measured | ~17–23 min | Not measured |
| MP8 / 16 GB | 13:50 | 6:01 | 23:27 | Not measured |
| MP8 / 20 GB | 13:11 | 5:44 | 21:31 | 8.686 GiB |
| MP16 / 20 GB | 11:37 | 4:37 | 19:05–19:54 | 9.105 GiB |

Native compilation detail:

| Configuration | Tracer | Loader | Profiler |
| --- | ---: | ---: | ---: |
| Baseline | 8:38 | 2:46 | 13:28 |
| MP2 / 10 GB | 5:15 | 1:40 | 7:45 |
| MP8 / 16 GB | 2:21 | 0:42 | 2:58 |
| MP8 / 20 GB | 2:13 | 0:41 | 2:50 |
| MP16 / 20 GB | 1:50 | 0:33 | 2:14 |

The optimized job is approximately 50% faster end to end than the original baseline. Run-to-run variance remains significant and was dominated by Docker image pulling.

### CI log cleanup

[PR #8948](https://github.com/DataDog/dd-trace-dotnet/pull/8948) is merged.

It:

- Treats vendored spdlog/fmt headers as MSVC external headers.
- Uses `ExternalWarningLevel=TurnOffAllWarnings`, which generates `/external:W0`.
- Preserves warnings from Datadog and PPDB sources.
- Keeps external-header settings in the relevant `.vcxproj` files.
- Filters routine NuGet restore progress in CI while preserving warnings and errors.
- Keeps verbose NuGet output locally.
- Enables process output before attaching the NUKE custom logger.
- Applies the filter for `IsServerBuild || IsGitlab`, because the Windows Docker invocation does not expose all variables NUKE normally uses to detect GitLab.

Measured log reduction:

| Metric | Original | Intermediate | Latest |
| --- | ---: | ---: | ---: |
| Lines | 17,699 | 7,894 | 3,585 |
| Size | 2.55 MiB | 1.21 MiB | 0.46 MiB |
| Targeted NuGet messages | 5,475 | 4,308 | 0 |
| Compiler warnings | 1,036 | 116 | 116 |
| Errors | 0 | 0 | 0 |

The final log is approximately 80% shorter and is easier to inspect when later migration work fails.

### Content-addressed Windows build image

The Windows image is stored at:

```text
registry.ddbuild.io/ci/dd-trace-dotnet/dd-trace-dotnet-docker-build
```

`tracer/build/_build/docker/gitlab/compute-image-hash.ps1`:

1. Lists each file directly under `tracer/build/_build/docker/gitlab`, sorted by name.
2. Computes the SHA-256 of each file.
3. Concatenates those hashes.
4. Hashes the concatenated value.
5. Uses the first 12 lowercase characters as the image tag.

Do not treat a hash recorded in this document as authoritative. Run the script against the target commit and use its output consistently for the image build, consumers, and runner-AMI pre-pull. At this audit's checkout, the script produced `9eef46c69bf9`.

The normal GitLab build verifies that the exact hash-tagged image exists. In #8964, `build-windows-ci-image` runs as a required `.pre` job in every pipeline, with publication serialized across pipelines. It skips existing images and builds and pushes missing images under both the content-addressed tag and `:latest`. Consumers use the content-addressed tag. Checking every pipeline also handles subsequent pushes while an earlier image build is still running. #9323 extracts automatic creation for Windows image-file changes; until that change merges, `master` requires manually triggering the image job and retrying consumers when an image is missing.

This deliberately prevents a Dockerfile change from silently running against an old image.

### Windows native unit-test migration

The Windows native unit tests have now been added to GitLab and have completed successfully. They run in the existing `build` job immediately after the production build, reusing the same checkout and native compilation state. This matches Azure's build-then-test pattern without transferring intermediate objects between runners.

The build job:

- Uses `windows-v2:2022` and the content-addressed Windows build image.
- Passes `--NugetPackageDirectory c:\mnt\packages`. Without this argument, restoring an individual profiler test `.vcxproj` fails because NuGet cannot infer a packages or solution directory.
- Passes the same repository-mounted package directory to the build, test, and packaging invocations. Each invocation uses a short-lived Docker container, so packages restored to a container's default user profile would otherwise disappear before the next phase.
- Retains the 20 GB container limit and `/MP16` settings.
- Compiles and runs the tracer, native loader, and profiler native test suites.
- Runs packaging and signing targets only after the native tests pass.
- Publishes tracer/loader results from `artifacts/build_data/tests` and profiler results from `profiler/build_data/tests` through GitLab's JUnit report support, including when the job fails.
- Gates the later `publish` stage as part of the build job itself.

The first separated run took approximately 12 minutes. Its original packaging-artifact download took only about 3.5 seconds and did not contain reusable native compilation state. NUKE spent 1:10 restoring and 9:31 compiling/running the native suites; 8:38 of that was compilation. The log confirmed that the profiler, loader, and tracer production projects were rebuilt through project references. This motivated transferring the selective native build-state artifact described above.

A first attempt used a commit-scoped GitLab cache. Creating it added approximately 2:03 to the build, and the runner reported that no shared-cache URL was configured, so the cache remained local to one EC2 runner. It was removed because a downstream test job is not guaranteed to use the same runner. Regular GitLab artifacts provide the required cross-runner guarantee.

The first run with the selective native build-state artifact transferred 631 files with an uncompressed size of 4.68 GB. Downloading and extracting it took approximately 65 seconds. Reusing the production outputs reduced the native-test NUKE invocation from 9:31 to 7:53 and the complete job from approximately 11:59 to 11:13. The largest improvement was in the profiler test compilation, which fell from 5:29 to 3:59. The net improvement for this single consumer was therefore only about 46 seconds, but the same build state can later be reused by Windows unit, integration, and packaging jobs.

Azure provides the closest equivalent through `build-windows-working-directory`. The Windows tracer build publishes the entire working directory, and numerous downstream jobs restore it into `$(System.DefaultWorkingDirectory)`. A measured Azure artifact contained 27,222 files and was shown as 4,483 MB in the artifact UI; a downstream download reported 4,724.1 MB of total content. Azure transferred 2,548.5 MB physically, saved 2,119.1 MB through compression, and reused 56.5 MB from the runner's local cache.

Azure's upload uses chunk-level deduplication. For the measured run, it processed 3,893,529,926 source bytes and reported 7,781.7 MB of deduplicated content, but uploaded only 0.5 MB physically because nearly all chunks already existed in Azure's artifact store. This makes repeated Azure uploads exceptionally cheap, but does not eliminate the multi-gigabyte download on a downstream runner. GitLab's regular job artifact provides reliable cross-runner handoff but does not provide equivalent deduplicated-upload behavior.

The large artifact is CI build state, not a release deliverable. Azure separately publishes the curated `windows-tracer-home` (98 MB), `windows-profiler-home` (15 MB), profiler symbols, and later ZIP, MSI, and NuGet artifacts. GitLab should preserve the same distinction: retain the native bin/object state only as short-lived input for downstream CI jobs, while keeping final monitoring-home, symbols, installer, and package outputs as the artifacts used by release workflows.

Based on these measurements, the separate `test-native-windows` job and its selective 4.68 GB build-state artifact were removed. A single native-test consumer gained only about 46 seconds after paying the transfer cost, while Azure already avoids this handoff by running native tests in its producing build jobs. GitLab now does the same. The measurements remain useful when deciding what build state future managed, integration, or packaging jobs actually require, but native bin/object trees are no longer published solely for native tests.

The first complete run of the final build → test → package topology succeeded. Directing all three short-lived containers to `c:\mnt\packages` fixed the prior `NETSDK1064` failure: the test compilation resolved `System.Collections` 4.3.0 and the other managed dependencies from the shared workspace. The timing breakdown was:

| Phase | NUKE duration |
| --- | ---: |
| Production build | 10:34 |
| Native tests | 6:26 |
| Packaging and signing | 2:15 |
| Total NUKE work | 19:15 |

The complete GitLab job took approximately 35:32. Pulling the hash-tagged Windows image took about 13:49, from the start of the automatic pull until Docker reported the newer image downloaded. This confirms that image availability, rather than build/test/package execution, remains the dominant avoidable cost. The build container peaked at 8.628 GiB, 43.1% of its 20 GB limit. Artifact publication remained small and fast: GitLab found 135 release artifact entries, four tracer/loader XML reports, and two profiler XML reports; both archive and JUnit uploads succeeded.

The first Windows managed-test PoC ran `net8.0` and `net48` sequentially in the existing build job. Both frameworks completed successfully: `net8.0` reported 20,429 passed and 57 skipped tests, while `net48` reported 19,222 passed and 90 skipped tests. The complete job took approximately 59 minutes; the two managed invocations contributed 15:51 and 15:33 respectively. The resulting 2.28 MB log remained below GitLab's 4 MiB limit.

The PoC exposed a Windows-container difference for .NET Framework. Coverage-backfill tests produced temporary paths longer than `MAX_PATH`; `net8.0` passed, while `net48` initially failed with `DirectoryNotFoundException`. Enabling `LongPathsEnabled` inside the managed-test container fixed all 52 failures. The setting is currently applied before the existing Docker entrypoint runs and should later be baked into the Windows build image.

The validated two-framework loop has now been replaced by the Azure-shaped architecture: the `build` job remains the producer and runs native tests inline, while a parallel `generate-unit-tests-pipelines` job invokes NUKE's focused `GenerateGitlabWindowsUnitTestsPipeline` target and publishes only the generated child configuration. A separate artifact is required because GitLab limits a dynamic child-pipeline artifact archive to 5 MiB, while the build artifact is approximately 316 MiB. Both Azure and GitLab therefore use the framework definitions in `GetTestingFrameworks(PlatformFamily.Windows)` as the source of truth. The focused target accepts the parent's thorough-testing decision and does not require Git inside the Windows build image. Normal merge requests generate jobs for `net48`, `netcoreapp3.1`, `net9.0`, and `net10.0`; mainline runs, explicitly forced runs, integration changes, and large snapshot changes generate all nine frameworks from `net48` through `net10.0`. The parent `unit-tests-windows` trigger waits for both producer jobs and uses `strategy: depend`; generated child jobs retrieve the successful parent `build` artifact with `needs:pipeline:job` and the quoted parent pipeline ID.

The first end-to-end run of the generated child pipeline completed successfully. The normal merge-request matrix created four parallel jobs—`net48`, `netcoreapp3.1`, `net9.0`, and `net10.0`—and all four passed. This validates the small configuration-artifact handoff, the parent-to-child build-artifact download, and the reduced Windows framework selection. A later pipeline with `run_all_test_frameworks=true` also completed successfully, validating all nine Windows framework jobs and the expanded Linux matrices.

The next migration slice added a `build-linux-tracer-x64` producer on the `docker-in-docker:amd64` runner. The name follows Azure's `build_linux_tracer` stage and its `x64` matrix cell; x64 implies glibc here, while musl carries an explicit suffix. It mirrors Azure's three-part build: `Clean CompileManagedLoader` in the Debian .NET 10 builder, `BuildNativeTracerHome CompileTracerNativeTests RunTracerNativeTests` in the CentOS 7 .NET 7 builder, and `BuildManagedTracerHome ExtractDebugInfoLinux ValidateNativeTracerGlibcCompatibility` back in Debian. The job publishes a selective artifact for managed-unit-test consumers instead of Azure's entire working directory: monitoring home, managed binaries and reference assemblies, native symbols, and test diagnostics.

The same build template now creates `build-linux-tracer-x64-musl`, matching Azure's Alpine matrix cell. Because both its managed and native phases use the Alpine .NET 10 builder, the job builds that image once and reuses it for all three sequential NUKE invocations. It produces an independent musl monitoring home, managed build state, native symbols, and tracer native-test results. Profiler, native-loader/native-wrapper tests, and packaging remain outside this tracer producer.

The first attempt used `docker.io/library/docker:27-cli` as the job image and was rejected while Kubernetes prepared the pod: the `third-party-registry` admission policy allows only approved registries. The Java tracer provides the applicable precedent: Docker-requiring jobs use `docker-in-docker:amd64`, and its image-building job uses the approved `486234852809.dkr.ecr.us-east-1.amazonaws.com/docker:27.3.1` image. The Linux producer now uses the same pinned ECR image. Java otherwise runs builds and tests directly in prebuilt GHCR builder images, while libdatadog uses approved ECR/`registry.ddbuild.io` images or delegates its internal build; this reinforces the planned follow-up to publish content-addressed .NET Linux builder images instead of rebuilding Debian and CentOS on every pipeline.

The first complete Linux producer run was green in approximately 16:56. Repository and runner preparation took about 0:58, the Debian and CentOS builder images took about 2:25 and 4:31 respectively, the three NUKE phases took 0:11, 3:59, and 4:26, and artifact publication took about 0:19. All 76 tracer native tests passed, glibc compatibility validation and debug extraction succeeded, and both the selective archive and JUnit report uploaded successfully. As a short-term optimization, build the independent Debian and CentOS Docker images concurrently while keeping all NUKE invocations sequential because they share the mounted workspace and artifact directories. This could save up to roughly 2:25 on a cold run, subject to CPU, network, and Docker-daemon contention. Prebuilt content-addressed builder images remain the preferred long-term solution.

The Linux integration-test prerequisites are now implemented as independent GitLab build producers. `build-linux-profiler-x64` mirrors Azure's CentOS 7 native build plus Debian compatibility-validation phases, while `build-linux-profiler-x64-musl` builds and validates in Alpine. Both run the profiler, native-wrapper, and native-loader native suites and retain the profiler monitoring home, native symbols, XML test results, logs, and dumps. [PR #9198](https://github.com/DataDog/dd-trace-dotnet/pull/9198) disables Git progress output for libunwind's CMake download, preventing thousands of clone-progress lines from flooding native build logs across CI systems. Genuine clone failures remain fatal. `build-linux-universal-x64` uses the existing universal builder to produce and validate the native loader/wrapper outputs consumed by both x64 libc variants.

Sample artifacts also mirror Azure's producer boundary. The parent `build-samples-standalone` job publishes `artifacts/bin`. Multi-version sample producers now live beside their consumers in the generated Linux integration-test child pipeline, and each publishes `artifacts/publish` for exactly one selected framework. A normal pipeline creates producers for `netcoreapp3.1`, `net9.0`, and `net10.0`; a thorough pipeline creates producers for all eight Linux-compatible frameworks from `netcoreapp3.0` through `net10.0`. These jobs use the content-addressed Windows build image because Azure also builds the cross-platform sample artifacts on Windows. The prefilled `perform_comprehensive_testing` variable controls whether minor dependency-package versions are included. The first standalone run exposed an ambient `Platform=x64` inherited from the Visual Studio environment, while the generated samples solution only defines `Any CPU`; `CompileSamples` now explicitly selects the solution's exact `Any CPU` platform, while individual project builds continue to use `AnyCPU`.

The first integration-test consumer was a static `net10.0` PoC cell, and that cell is green. It has now been replaced by `GenerateGitlabLinuxIntegrationTestsPipeline`, which derives the framework/base-image combinations from the same `GetLinuxX64IntegrationTestPlatformMatrix` helper used by Azure's `GenerateIntegrationTestsLinuxMatrix`. GitLab now runs every selected TFM on both Debian/glibc and Alpine/musl with `Area=Tracer`: normal pipelines generate three sample jobs shared by six test jobs, while thorough pipelines generate eight sample jobs shared by sixteen test jobs. Keeping each Windows sample producer and its Linux consumers in the same child pipeline allows ordinary same-pipeline `needs` edges to transfer exactly the matching `artifacts/publish` shard. Each consumer separately downloads its matching glibc or musl tracer and profiler outputs, plus the universal loader/wrapper and standalone samples from the parent with `needs:pipeline:job`. Generated consumers set `IncludeAllTestFrameworks=true` because their selected TFM is already authoritative; this prevents a thorough-only cell from being filtered again inside NUKE.

Pipeline `132708384` exposed a significant scheduling bottleneck rather than a test-execution regression. All Windows unit and integration jobs remained pending for approximately 29 minutes with zero execution time, while the per-framework multi-version sample producers remained pending for approximately 32 minutes. Those producers use `windows-v2:2022`, so Linux x64 and ARM64 integration consumers stayed in the `created` state waiting for Windows runner capacity even though their eventual test jobs use Linux Docker-in-Docker runners. The parent `build-samples-standalone` job itself completed successfully in 28:48; its duration is separate from this queue delay. This run demonstrates that Windows runner scarcity can currently stall every integration platform.

The sample build stages are not all duplicates. `build-samples-standalone` produces the ordinary sample binaries once, while each `build-samples-multi-version:<TFM>` producer builds the dependency-package variants required by integration tests. `CompileTrimmingSamples` then publishes RID-, architecture-, and TFM-specific trimming samples and builds instrumentation samples that reference the newly produced tracer. The Windows regression-target addition does not add `CompileSamples` or another trimming-sample build: regular integration cells already invoked `CompileTrimmingSamples`, and `BuildWindowsRegressionTests` reuses the integration-test compilation graph. The optimization opportunity is to remove Windows from the Linux sample-production critical path if the package-version MSBuild targets can run correctly on Linux, then consolidate RID/TFM-specific sample compilation into producer artifacts shared by Tracer, ASM, Docker, and Debugger consumers. Sample compilation should not be removed until those artifacts cover the ordinary, multi-version, direct-tracer-reference, and trimming cases.

Each consumer places the universal loader/wrapper in its target runtime monitoring home (`linux-x64` or `linux-musl-x64`), then mirrors Azure's non-Docker `Test` job by building `BuildIntegrationTests` and `CompileTrimmingSamples` with `IncludeTestsRequiringDocker=false`, and running `RunIntegrationTests` with `Area=Tracer` inside the standard tester container. The approved Docker CLI image does not include the Compose plugin: the first execution attempt reached the test phase after all build prerequisites succeeded, but `docker compose -f ...` was interpreted as an invalid top-level `docker -f` invocation and exited with code 125. Because this PoC used `--no-deps`, it now invokes the same tester image directly with `docker run --rm`, preserving the repository mount, ptrace capability, container hostname, NUKE inputs, Verify settings, and CI Visibility metadata without requiring Compose. The jobs still use the Docker-in-Docker runner because the test process executes inside that container, but they do not start database, broker, or other dependency containers. The build container receives `CI_JOB_ID`, which is NUKE's GitLab marker and enables the on-demand restores required when build and test artifacts originate in separate jobs. This includes restoring the instrumentation samples built as trimming prerequisites and limiting both the runner tool and Linux dd-dotnet integration-test builds to the requested TFM; projects that do not declare that TFM are omitted from both compilation and execution. This matters for the dd-dotnet integration tests, which target only .NET 7 through .NET 10 and therefore must not enter older framework cells such as `netcoreapp3.1`. Azure retains its shared-workspace, all-framework behavior. The runner-tool narrowing excludes `net48` because that project targets only .NET and .NET Core; passing the Windows test TFM as an override created an unsupported runner target and failed with `MSB3644`. GitLab also resolves the thorough-testing decision once in the parent checkout and forwards it through `IncludeAllTestFrameworks`. Nested test containers trust that value instead of rerunning Git comparisons. GitLab's checkout borrows objects through `.git/objects/info/alternates` from the runner-local `/opt/git-cache`, which is outside the repository bind mount; the job now repacks those borrowed objects locally and removes the alternates file before starting the nested container. This preserves current-checkout metadata for the Git parser tests. Source-code integration metadata has a separate producer requirement: it is read from SourceLink in the sample PDB, so the Windows sample jobs explicitly provide `SourceRevisionId`, the canonical GitHub `RepositoryUrl`, and `GITLAB_CI` to MSBuild because the build image has no Git CLI from which to infer them. Both CI integration-test bases that deliberately simulate Azure clear the inherited `GITLAB_CI` marker in their spawned sample processes, preventing the real outer GitLab provider from overriding their mocked metadata. Their shared snapshot scrubber also removes the `c:/mnt/` source prefix embedded by the Windows GitLab sample producers, matching the existing normalization for Azure build roots without changing verified snapshots. The latest run confirmed that all EVP snapshot cases and source-path normalization are green; the remaining non-EVP snapshot failures and Git-metadata failures motivated these follow-up fixes.

The Git-metadata follow-up showed that supplying `SourceRevisionId` and `RepositoryUrl` alone is insufficient: SourceLink also requires a `SourceRoot`. Materializing GitLab's borrowed object database did not make SDK repository discovery reliable in the Windows build image, so that approach has been removed. GitLab sample builds now disable source-control-manager queries and provide a normalized repository `SourceRoot` with its URL and revision explicitly. The SDK then deterministically emits the expected GitHub SourceLink document into the sample PDB consumed by `SourceCodeIntegrationGitMetadataTests`; Azure retains normal checkout discovery.

The jobs retain test results, tracer and CI Visibility logs, dumps, and snapshot output; obtain a short-lived API key through dd-sts; and run `CheckBuildLogsForErrors` after the tests. The Debian/glibc framework matrix is green. The initial Alpine/musl `net10.0` run passed 1,223 tests and exposed two variants of `XUnitImpactedTests.GitBranchBasedImpactDetection`. The detailed failure showed that the test's temporary commit lacked an author identity, not that impacted-test detection was incompatible with Alpine. The test now supplies an invocation-local Git identity, records the original commit, and restores either the original branch or detached HEAD before deleting its temporary branch. This keeps the test enabled and prevents one theory case from leaking its branch into the next.

The generated Linux matrix now adds Azure-shaped ASM, Docker-dependent, and Debugger coverage on both Debian/glibc and Alpine/musl. Each selected TFM gets ordinary Tracer and ASM cells, Docker dependency groups 1 and 2, and portable-PDB Debugger cells with optimized and unoptimized builds. Docker cells install Docker Compose v1 in the approved Docker CLI job image, reuse `docker-compose.yml`, and always collect dependency logs and remove the per-job Compose project. These new cells run unconditionally during initial validation; reproducing Azure's area-change gating is a follow-up optimization.

Linux ARM64 integration coverage follows the same generated-child-pipeline model on `docker-in-docker:arm64`. Debian/glibc and Alpine/musl cells consume ARM64 tracer, profiler, and universal loader/wrapper producers. Every selected ARM64 TFM gets Tracer, ASM, the dedicated Azure-compatible ARM64 Docker dependency set, and optimized/unoptimized Debugger cells. The ordinary pipeline generates four sample jobs and forty integration jobs; thorough pipelines expand from the ARM64 framework source of truth. The matrix has completed successfully in GitLab. The Alpine tester image also bounds each `dotnet-install` runtime download to five minutes and retries it up to three times, preventing a stalled download from consuming the complete 90-minute job timeout.

The Windows integration-test slice follows the same generated-child-pipeline pattern. `GenerateGitlabWindowsIntegrationTestsPipeline` uses the Windows framework selection from NUKE and emits x64 and x86 Tracer and ASM jobs for every selected TFM. Debugger coverage now spans both architectures, portable and full PDBs, and optimized and unoptimized builds; matching Azure, the x86 `netcoreapp3.1` and `net6.0` Debugger combinations are omitted because their apphosts are unavailable. The historically named IIS matrix is the dedicated GAC/IIS suite: it contains separate `net48` x64 and x86 Tracer and ASM cells, calls `RunWindowsTracerIisIntegrationTests`, and therefore runs both tracer and security integration projects with `LoadFromGAC=True`. Regular Windows cells use `LoadFromGAC!=True`, preventing duplicate execution. LocalDB uses a dedicated `net48` x64 Tracer cell.

The content-addressed Windows build image derives from Microsoft's .NET Framework ASP.NET image and now includes IIS, SQL Server Express LocalDB, MSMQ, Azure Functions Core Tools, Azure Storage Emulator, Chrome for Testing, and the matching ChromeDriver while preserving the common build toolchain. Regular `net48` Tracer cells initialize MSMQ. Every pipeline verifies or publishes its image in a required `.pre` job, serialized across pipelines. Windows sample producers participate in stage ordering rather than declaring `needs: []`, so they cannot race image publication. Each child combines the parent `build` and `build-samples-standalone` artifacts, installs an end-of-life runtime on demand when required, and restores integration projects in the GitLab consumer workspace. The ordinary cells invoke their NUKE build/run targets inside the image; the Selenium exception is described below. Results, CI Visibility logs, tracer logs, dumps, snapshots, and debugger approvals are retained, and build logs are validated even when the test invocation fails.

The dependency-expanded pipeline validated LocalDB, MSMQ, GAC/IIS, x86, and ASM coverage. All 28 Windows Debugger cells also passed, including x64/x86, portable/full PDB, and optimized/unoptimized variants. A dedicated x64 Azure Functions matrix covers `net6.0` through `net10.0` using the same pinned Functions Core Tools and Storage Emulator as Azure; both dependencies are installed in the content-addressed Windows image and the emulator is initialized inside each ephemeral test container. Regular Windows Tracer and ASM cells build and run `BuildWindowsRegressionTests` and `RunWindowsRegressionTests` alongside the main integration suite, matching Azure. Docker-dependent Windows tests remain a follow-up dimension. ASM, Debugger, GAC/IIS, and dependency-specific cells currently run without Azure-style area-change gating while the matrix is being validated.

**Selenium is temporarily disabled as of 2026-10-01.** ChromeDriver session creation failed inside the current Windows Server Core image, which lacks components such as Media Foundation. This does not rule out running Selenium in a suitable Windows container image; that approach still needs investigation and validation on the supported GitLab runners. The experimental `net10.0` x64 cell instead compiled inside the image, copied checksum-verified portable Chrome/ChromeDriver out, installed a checkout-local SDK, and ran the test on the host. That path passed and was previously blocking, but success does not establish that host execution is supported on shared Windows runners. Job generation and entry-script execution are now disabled pending investigation of a container-based setup; Azure coverage is unchanged. The implementation is retained, including workspace-local CLI state, packages, logs, browser cleanup, and the .NET 10 test's opt-out from `GacFixture`.

Linux managed unit tests use the same generated child-pipeline architecture as Windows. `GenerateGitlabLinuxUnitTestsPipeline` reads `GetTestingFrameworks(PlatformFamily.Linux)` and emits paired x64 glibc and musl jobs for every selected TFM: six jobs (`netcoreapp3.1`, `net9.0`, and `net10.0` on both libc variants) for a normal merge request and sixteen jobs for a thorough run. Existing `unit-tests-linux-x64:*` names remain the Debian/glibc cells; `unit-tests-linux-musl-x64:*` cells use Alpine.

The `unit-tests-linux-x64` bridge waits for both x64 Linux producers. Each glibc child downloads only `build-linux-tracer-x64`, while each musl child downloads only `build-linux-tracer-x64-musl`, then builds the matching Debian or Alpine `tester` image and runs `BuildManagedUnitTests RunManagedUnitTests` for one framework. Child jobs set `IncludeAllTestFrameworks=true` because the generated framework is already authoritative; without it, a thorough-only framework such as `net6.0` would be filtered out again inside NUKE and could produce a false-green job with no tests. The same guard is applied to Windows child jobs. Building the tester image in every consumer is intentionally temporary; a content-addressed prebuilt test image should replace it after the job behavior is validated. The Alpine producer, default generated musl matrix, and thorough sixteen-job x64 Linux matrix are green.

Linux ARM64 now has two equivalent producers on `docker-in-docker:arm64`: `build-linux-tracer-arm64` uses Debian/glibc and `build-linux-tracer-arm64-musl` uses Alpine/musl. They reuse the existing Azure-tested Dockerfiles and run `Clean CompileManagedLoader BuildNativeTracerHome BuildManagedTracerHome ExtractDebugInfoLinux ValidateNativeTracerGlibcCompatibility`. They deliberately omit tracer native tests because Azure's ARM64 build does not invoke those targets. `GenerateGitlabLinuxArm64UnitTestsPipeline` uses `GetTestingFrameworks(PlatformFamily.Linux, isArm64: true)` and emits eight jobs normally (`net5.0`, `net6.0`, `net9.0`, and `net10.0` on both libc variants) or twelve for thorough runs (`net5.0` through `net10.0` on both variants). Both the default and thorough ARM64 build and managed-unit-test matrices are green, validating the private ECR Docker CLI mirror and the Debian, Alpine, and Datadog CA-certificate images on the ARM64 runner.

Inspection of the first downloaded ARM64 musl artifacts confirmed the expected output. The producer finished in 9:47 and uploaded a 164.9 MB archive containing 909 entries (520.4 MB uncompressed). Its `linux-musl-arm64` monitoring home contains `Datadog.Tracer.Native.so`, `libdatadog_profiling.so`, and `libddwaf.so`; all three report ELF machine 183 (AArch64). The compatibility target found no glibc dependency, all undefined symbols were available in the supported Alpine baseline, and the symbol snapshot was unchanged. The sampled `net10.0` child finished in 17:49, including a 14:35 NUKE build-and-test invocation, and its nine TRX files reported 20,399 passed, 80 skipped, and zero failed tests. The 7.1 MB compressed test artifact retained the TRX files, Datadog test-logger results, and tracer logs. The dd-sts API key exchange succeeded, but the `infra_logs` directory was empty; confirm ARM64 test events in the CI Visibility backend instead of relying on that diagnostic file.

The first generated Linux unit-test pipeline was green, and its framework artifacts contained the expected ordered TRX results and tracer logs. Glibc managed tests execute in the Debian `tester` container; the glibc producer's downloaded artifact also contains native outputs previously built and tested on CentOS 7, but CentOS is not a second managed-test environment. Musl managed tests execute separately in Alpine using the Alpine producer artifact. Both Windows and Linux managed-test containers explicitly enable the Datadog test logger and receive the GitLab pipeline, job, commit, runner, and merge-request variables consumed by `GitlabEnvironmentValues`. `CI_PROJECT_DIR` is translated to the mounted in-container checkout path. Every test assembly produces a `Datadog_TestResult_*.txt` file, and Linux test events have been confirmed in CI Visibility under `test.service:dd-trace-dotnet`. The jobs configure a dedicated diagnostic log path, but the sampled ARM64 artifact still contained an empty `infra_logs` directory, so backend events and the Datadog test-result files are currently the reliable telemetry evidence.

The first macOS PoC follows Azure's `build_macos` → `unit_tests_macos` boundary on the shared `macos:sonoma-amd64` runner. Azure builds the universal native tracer and the managed tracer/native loader in two parallel jobs, then merges their monitoring-home artifacts. GitLab initially runs the same target groups sequentially in one `build-macos-tracer-amd64` workspace, avoiding the intermediate merge while still publishing a combined producer artifact. The native targets continue to build universal `x86_64` and `arm64` dylibs. This producer experienced repeated Apple clang 15 `SIGSEGV` failures in unrelated translation units and in both target architectures while CMake used every reported processor. GitLab macOS native tracer and loader builds are therefore capped at four compiler processes; Azure and local builds retain their existing processor-count parallelism.

The first consumer, `unit-tests-macos-amd64:net10.0`, was green. It validated access to the shared amd64 runner, job-local SDK installation, universal native compilation, the selective build-artifact handoff, and net10 managed-test execution. The static consumer has now been replaced by the same generated child-pipeline architecture used for Windows and Linux. `GenerateGitlabMacosUnitTestsPipeline` reads `GetTestingFrameworks(PlatformFamily.OSX)` and selects the macOS framework matrix. At the time of that validation, it emitted three jobs (`netcoreapp3.1`, `net9.0`, and `net10.0`) normally or eight for a thorough run; the current matrix also includes `net11.0`. The parent `unit-tests-macos-amd64` bridge waits for the macOS producer and generator, and each child downloads the producer artifact with `needs:pipeline:job`.

Each macOS child installs the SDK version pinned to match `global.json` under the checkout's `.dotnet` directory and, for older TFMs, installs only the requested x64 runtime into that same directory. Checkout-local CLI home and NuGet package directories avoid modifying the persistent shared runner globally. Every child retains TRX results, tracer/CI Visibility logs, and dumps, and requests the same short-lived dd-sts API key used by the Windows and Linux unit jobs. The earlier SDK 10 default and thorough matrices passed; those results do not validate the post-rebase SDK 11 configuration.

### Unit-test parity with Azure

The GitLab managed-unit-test architecture now covers every platform, architecture, libc variant, and framework selected by Azure's unit-test matrices. Both systems derive their framework lists from `GetTestingFrameworks()`, and GitLab runs the same `BuildManagedUnitTests` and `RunManagedUnitTests` targets for each generated cell. Azure's macOS managed tests run on amd64 only; producing a universal native macOS artifact does not add a separate ARM64 unit-test matrix.

| Managed matrix | Normal cells | Thorough cells | GitLab validation |
| --- | ---: | ---: | --- |
| Windows x64 | 4 | 9 | Normal and thorough green |
| Linux x64, glibc and musl | 6 | 16 | Normal and thorough green |
| Linux ARM64, glibc and musl | 8 | 12 | Normal and thorough green |
| macOS amd64 | 3 | 8 | Normal and thorough green |

This is managed-unit-test matrix parity. Windows already matches Azure by running the tracer, native-loader, and profiler native tests. Linux x64 runs the tracer native tests in both glibc and musl producers, and the newly added profiler producers run Azure's profiler, native-wrapper, and native-loader suites on both libc variants. Those new jobs still require CI validation. Azure and GitLab both omit explicit native-test targets from the Linux ARM64 and macOS build paths.

Code-coverage parity is also pending. Azure passes `CodeCoverageEnabled` into managed unit tests when `run_code_coverage=true`; GitLab does not yet translate that variable or aggregate coverage artifacts. Consequently, the current milestone establishes ordinary managed-test coverage parity, while validation of the new Linux native producers and coverage-mode execution remain follow-up work.

### Azure queue-time variable compatibility

Azure exposes several queue-time variables used to expand coverage, force conditional stages, or diagnose failures. Do not add a variable to GitLab's prefilled **New pipeline** form until its complete behavior is wired and tested. A visible but unused control would imply coverage that the pipeline does not provide. Preserve the Azure name where practical during parallel validation, even when GitLab must translate it to a differently cased environment variable inside a container.

| Azure variable | Azure behavior and default | Current GitLab state | Migration decision |
| --- | --- | --- | --- |
| `enable_crash_dumps` | NUKE enables CLR minidumps when `true`; Azure explicitly enables it for Windows tracer integration tests and selected tool artifact tests. The NUKE default is `false`, while several Docker Compose services default it to `true`. | Integration runners explicitly enable crash dumps and retain them; unit-test containers do not currently forward this variable. | Consider exposing the variable for diagnostic runs after the integration matrices are validated. |
| `force_run_tests_with_isAsmChanged` | Forces `isAsmChanged=true` during `GenerateVariables`, adding ASM cells to applicable Windows/Linux integration matrices. Default `false`. | ASM cells are generated unconditionally during initial validation; the variable and change detection are not wired. | Gate ASM cells after they are stable, while preserving an explicit force option. |
| `force_run_tests_with_isDebuggerChanged` | Forces debugger change detection, enabling debugger integration stages and debugger exploration coverage. Default `false`. | Debugger integration cells are generated unconditionally during initial validation; the variable and change detection are not wired. | Gate Debugger cells after they are stable, while preserving an explicit force option. |
| `force_run_tests_with_isProfilerChanged` | Forces profiler change detection, enabling profiler integration, sanitizer, and exploration coverage. Default `false`. | Not used. | Add with the profiler integration/exploration phase. |
| `force_run_tests_with_isTracerChanged` | Forces tracer change detection, principally enabling tracer exploration coverage. Default `false`. | Not used. | Add with exploration tests. |
| `force_ssi_run` | No consumer exists in the current repository YAML, scripts, or NUKE code. | No effect. | Do not migrate or prefill. Confirm whether an external/retired pipeline once consumed it, then remove it from Azure if obsolete. |
| `ForceDebugRun` | Sets `DD_TRACE_DEBUG=true` globally and makes NUKE enable debug tracing for test processes. NUKE also enables this for the Azure schedule named `Daily Debug Run`. Default `false`. | Not forwarded into current test containers. | Add as a diagnostic `false`/`true` option after log-volume behavior is validated in GitLab. Scheduled behavior must use `CI_PIPELINE_SOURCE` or an explicit schedule input. |
| `GIT_PROFILER_REF` | No consumer exists in the current repository YAML, scripts, or NUKE code. | No effect. | Do not migrate or prefill. Confirm whether it is a remnant of an older profiler checkout workflow. |
| `perform_comprehensive_testing` | Includes minor package versions in sample, integration, debugger, and profiler test builds. Default `false`. | Implemented as a prefilled `false`/`true` variable and forwarded to multi-version samples plus Linux ordinary, Docker, and Debugger integration builds. Profiler integration consumers have not migrated. | Forward the same value when profiler integration tests migrate. |
| `push_artifacts_to_azure_storage` | Tri-state release control: `true` uploads from any eligible run, `false` disables upload, and unset uploads only from main/release branches. Requires Azure storage credentials. | Not applicable to the current GitLab PoC. | Keep Azure-only during parallel validation. Replace it with an explicit GitLab release/publication policy rather than exposing an Azure-specific control prematurely. |
| `random_seed` | Azure exposes it to scripts as `RANDOM_SEED`; the custom xUnit framework uses an integer seed to reproduce randomized collection and test ordering. Unset chooses a new random seed and logs it. | Not forwarded into current test containers. | High-value diagnostic candidate. Add a prefilled free-text value only after mapping it explicitly to `RANDOM_SEED` in Windows and Linux containers. |
| `run_all_installer_tests` | Forces installer-related smoke stages that otherwise run on main/release or the automated Docker-image-bump PR. Default `false`. | Installer smoke stages have not migrated. | Add with installer smoke tests. |
| `run_all_test_frameworks` | Expands NUKE's reduced TFM set to every supported framework. Main/release/hotfix non-scheduled Azure runs also expand automatically. Default `false` for ordinary PRs. | Implemented. The parent generators accept the Azure-compatible lowercase name (and uppercase alias), and expand the Windows, Linux x64, Linux ARM64, and macOS child pipelines. | Already exposed as a prefilled `false`/`true` dropdown. Thorough matrices are green on all four platform groups. |
| `run_code_coverage` | Sets Azure's `CodeCoverageEnabled`, which NUKE passes to managed, integration, debugger, and profiler test targets. Default `false`; coverage can break tests that inspect IL. | Not translated to NUKE's `CodeCoverageEnabled`, and no merged coverage artifact/report flow exists. | Migrate as a complete coverage feature—not just a visible boolean—after defining artifact aggregation, reporting, duration, and exclusions. |

Suggested exposure order after `run_all_test_frameworks`: `random_seed`, `enable_crash_dumps`, and `ForceDebugRun` are useful diagnostics; `run_code_coverage` requires a dedicated coverage slice; area-force, comprehensive-package, and installer controls should land with the stages they affect. `force_ssi_run`, `GIT_PROFILER_REF`, and `push_artifacts_to_azure_storage` should not be added to the GitLab form under the current design.

### CI Visibility API key and secret management

GitLab pipeline visibility is already available without a repository-managed API key. On 2026-08-07, CI Visibility showed `DataDog/apm-reliability/dd-trace-dotnet` pipeline and `build` stage executions for non-default branches, including failures that occurred after only three seconds. This data is produced by Datadog's server-side GitLab integration: GitLab emits authenticated pipeline and job webhook events, and a background service reports them to CI Visibility. It therefore works even when a job fails before repository scripts run or before a container could retrieve a secret.

This must be distinguished from test visibility:

| Telemetry | Producer | Repository API key required? | Current state |
| --- | --- | --- | --- |
| Pipeline, stage/job status, duration, branch, and links | Server-side GitLab integration/webhooks | No | Already visible for default and non-default branches |
| DDCI orchestration around a GitLab pipeline | Server-side DDCI integration | No | Available for pipelines triggered through DDCI; may appear alongside the GitLab record |
| Managed test sessions, modules, suites, individual tests, and test traces | In-process `DatadogTestLogger` | Yes, unless a reachable Datadog Agent provides intake | Linux ingestion is confirmed; dd-sts supplies a temporary key to both Linux and Windows jobs |
| `dd_trace_dotnet.ci.tests.retries` and related build-side metrics | Test/build process | Yes | dd-sts supplies the temporary key; validate retry metrics in the next run |
| GitLab test-result artifacts | GitLab artifact/report upload | No Datadog key | TRX files are retained as ordinary artifacts; conversion to GitLab JUnit reports remains pending |

The existing Pipeline Executions data therefore does not prove that test events are being submitted. Validate test ingestion separately in the CI Visibility test views by filtering on a known GitLab pipeline or job ID and looking for test sessions and individual tests. The pipeline provider should be `GitLab`; DDCI-triggered work can additionally have a `DDCI` provider record.

Test-level GitLab ingestion is proven for both the existing microbenchmark pipeline and the migrated Linux unit-test jobs. The unit-test events were initially missed because the UI was filtered on the wrong service; they are present under `@test.service:dd-trace-dotnet` for the feature branch and corresponding child jobs.

The initial SSM experiment exposed an important platform difference. Linux could read `ci.dd-trace-dotnet.dd_api_key-prod` through broad ambient runner credentials, while both the Windows runner role and the repository's untrusted CI Identity received `AccessDeniedException`. Extending the inherited CI Identity policy would expose the reusable production key to branch-controlled untrusted jobs, so the proposed `cloud-inventory` permission is not the correct solution. The benchmark pipeline's ambient SSM access is legacy behavior to migrate later, not a model to expand.

The shared APM SDK GitLab pipeline already provides the appropriate mechanism. Its `apm-sdks-api-key` dd-sts policy accepts GitLab OIDC subjects matching `DataDog/apm-reliability/.*` branches and tags, which includes this repository. Jobs request `DD_STS_OIDC_TOKEN` with the dd-sts GitLab audience (`dd-sts`) and exchange it at `https://dd-sts.us1.ddbuild.io/sts/datadog/exchange?policy=apm-sdks-api-key`. The response contains a temporary Datadog API key, so no long-lived project variable, SSM grant, new Vault path, or new policy is required. Do not use `rapid-seceng-sit` here: that audience is for Rapid internal-service authentication, and dd-sts rejects it for GitLab OIDC exchange with HTTP 401.

The Windows child jobs perform the exchange on the runner and pass only `DD_LOGGER_DD_API_KEY` into the test container. The disabled Selenium path previously consumed it in a checkout-local host process; its entry guard now stops execution before credential exchange. Linux forwards the OIDC token into its short-lived tester container, whose Datadog CA bundle allows NUKE to perform the same exchange immediately before launching tests. Neither the OIDC token nor the returned key is logged. The old CI Identities client and SSM fallback have been removed from these paths.

Validate the next run by checking for `CI Visibility API key configured using dd-sts` and then confirming individual tests in CI Visibility with `@test.service:dd-trace-dotnet`, the feature branch, and the relevant GitLab child-job name. The existing `cloud-inventory` draft that adds SSM access should be closed or revised because it is no longer needed for unit-test telemetry.

The producer publishes `artifacts/bin`, `artifacts/monitoring-home`, and only the managed intermediate `ref`/`refint` assemblies needed by `dotnet build --no-dependencies`; broad `obj` trees are not transferred. The `dd_dotnet` apphost is also included because its net7 test project copies that intermediate executable. Each consumer restores its own package and MSBuild metadata, builds only projects that declare its requested test TFM, and runs that framework. This filtering is required because some unit-test projects intentionally target only one runtime, such as `Datadog.Trace.Tools.dd_dotnet.Tests` on `net7.0`. During matrix validation, jobs for .NET 3.0, 3.1, 5.0, 6.0, and 7.0 install only their requested runtime inside the container, allowing the existing image to remain usable. Once the runtime set is verified, these runtimes should be baked into and published as a new Windows image.

The first successful matrix consumer was `net7.0`. It downloaded and extracted the producer artifact in approximately 10 seconds, pulled the two missing image layers in approximately 3 seconds, and installed the 7.0.20 x64 runtime in approximately 4 seconds. NUKE completed in 15:03, including 0:48 to compile the selected test projects and 12:52 to run them; the complete GitLab job took approximately 15:56. All 10 applicable test assemblies produced TRX files: 20,463 tests passed, 57 were skipped, and none failed. The downloaded result artifact contains 10 TRX files and 11 tracer logs, totalling 53.4 MB uncompressed and 6.4 MB as the downloaded ZIP. The artifact upload succeeded. The only pipeline warnings were the expected `NU1503` messages for native projects included in the generated solution and the absent dumps directory on a successful run. The stored size of the producer handoff should still be measured from GitLab's build artifact UI.

Managed test results use TRX rather than JUnit XML. Each framework job retains its own `artifacts/build_data/results`, logs, and dumps as ordinary artifacts. Converting TRX to JUnit, or otherwise surfacing the managed results directly in GitLab's test-report UI, remains pending.

The first managed-test execution exceeded GitLab's 4 MiB job-log limit before the actual failure was printed. By the cutoff, the Datadog xUnit logger had emitted 7,230 per-test `STARTED` or `SUCCESS` lines. GitLab temporarily overrides NUKE's static `DotNetTasks.DotNetLogger` while managed tests run and filters only those two successful-event forms. This avoids NUKE 6.3's inability to clone settings containing delegates. Failures, skips, diagnostics, summaries, Azure output, and local output remain unchanged. The framework-specific TRX artifacts remain the source of truth if a failure occurs after any future log truncation.

The first managed-test attempts exposed a broader restore boundary. The solution-level Windows `NuGet.exe restore` did not populate every SDK-style `PackageReference` dependency needed by the managed test graph in the shared directory. This first appeared as a missing `StyleCop.Analyzers.Unstable` package in `BuildRunnerTool`; after restoring that project directly, compilation reached another missing package, `Microsoft.NET.ILLink.Analyzers`, through `Datadog.Trace.Tools.dd_dotnet`. GitLab now runs one `RestoreManagedUnitTestPackages` prerequisite against the solution using `Release|Any CPU`; otherwise NUKE's Windows `x64` target platform produces an invalid generated-solution configuration. Projects outside or incompletely represented by that solution restore—the instrumentation-verification generator, test helpers, and unit-test projects—restore explicitly for the selected GitLab TFM before building. The reduced producer artifact includes managed `ref`/`refint` assemblies so existing `--no-dependencies` builds can resolve project references without rebuilding the full production graph. It also includes the small `Datadog.Trace.Tools.dd_dotnet` apphost set required by its net7 test project. A macOS restore later terminated natively with `SIGSEGV` (exit code 139) while the full framework matrix was running. macOS now uses `dotnet restore --disable-parallel` for this solution-wide prerequisite to avoid nested restore fan-out across already-parallel TFM jobs; Windows and Linux retain parallel restore. All of this behavior is gated by `IsGitlab`; Azure and local builds retain their original restored-workspace and all-TFM behavior.

The first run also revealed that the configured JUnit paths pointed at `build-out`, while NUKE writes results to `artifacts/build_data/tests` and `profiler/build_data/tests`. The paths are corrected. Native-loader x64 and x86 previously wrote the same filename; the filename now uses the loop architecture so both reports are retained.

The Windows commands are:

```text
CompileTracerNativeTests
RunTracerNativeTests
CompileNativeLoaderNativeTests
RunNativeLoaderNativeTests
CompileProfilerNativeTests
RunProfilerNativeTests
```

Windows coverage compared with Azure:

| Coverage | GitLab | Azure DevOps |
| --- | --- | --- |
| Runner definition | `windows-v2:2022` | `azure-managed-windows-x64-2` |
| Tracer native tests | x64 and x86 | x64 and x86 |
| Native loader tests | x64 and x86 | x64 and x86 |
| Profiler native tests | x64 and x86 | x64 and x86 |
| Windows ARM64/ARM64EC | Not tested | Not tested |
| Multiple Windows versions | No | No |

NUKE defaults to an x64 target on these runners, but the Windows native-test targets explicitly compile and execute both x64 and x86. GitLab therefore has parity with Azure for these Windows native suites.

Structural differences remain:

- Azure runs tracer/loader tests in the Windows tracer build job and profiler tests in a separate Windows profiler build job. GitLab runs all three suites after its unified Windows build in the same job.
- Azure retries each native-test command once. GitLab now forwards `DD_LOGGER_DD_API_KEY` to the test container but does not yet provide Azure's task-level retry.
- GitLab runs tracer native tests inline in both Linux x64 producers and now has separate glibc and musl profiler producers for the profiler, native-loader, and native-wrapper suites. The profiler producers await their first CI validation.
- Azure's Linux ARM64 and macOS build stages do not currently invoke these native unit-test targets.

## Active Windows image work and findings

### Pre-pull the image into the Windows runner AMI

Repeated logs show that pulling the dd-trace Windows image takes approximately 7–9 minutes. The four base Windows layers are already present, but the remaining dd-trace layers are downloaded for each fresh runner.

The CI Infrastructure team confirmed that the intended optimization is:

```text
ci-platform-machine-images/packer/windows/scripts/base/pre-pull-docker-images.ps1
```

Findings:

- The script runs while the Windows AMI is baked.
- The Windows root volume defaults to 300 GB, so the additional cached image should not create a material storage problem.
- Pre-pull the exact content tag consumed by CI, not only `:latest`.
- The exact tag must be refreshed whenever a file under `tracer/build/_build/docker/gitlab` changes.
- A modified copy was prepared at `citemp/packer/windows/scripts/base/pre-pull-docker-images.ps1`.
- Its recorded `814a0509e85a` tag is stale after PR #8962 and later image changes. Recompute the hash, build and publish the image, and then update the AMI PR before submission.

Expected benefit: remove approximately 7–9 minutes from a fresh Windows job. Based on measured runs, that could reduce a roughly 19–24 minute job to approximately 12–17 minutes, subject to runner and build variance.

### Pre-install vcpkg helper tools

[PR #8962](https://github.com/DataDog/dd-trace-dotnet/pull/8962) merged on 2026-07-30.

The PR:

- Installs and bootstraps vcpkg in the GitLab Windows image.
- Pre-fetches helper tools such as Git, CMake, 7-Zip, PowerShell Core, and Ninja.
- Uses vcpkg's default downloads root so the pre-fetched helper tools are reused.
- Avoids downloading the helper toolchain on every GitLab build.

The latest GitLab build, Azure Windows tracer build, and Azure Windows profiler build are green.

Remaining follow-ups identified during review:

- The vcpkg version remains duplicated between `gitlab.windows.dockerfile` and `Build.Steps.cs`.
- `GetVcpkg()` prefers any `vcpkg.exe` on `PATH` and does not validate its version. A future one-sided version bump could therefore make GitLab and fallback builds use different versions.
- Prefer a single checked-in version source, for example `vcpkg-version.txt`, read by both NUKE and the Docker installation.
- `install_vcpkg.ps1` downloads a GitHub tag archive without verifying a checksum. Pinning and verifying SHA-256 would align it with the other image installers.
- A checksum calculated from the same first download pins the observed bytes but is not independent publisher verification.
- GitHub-generated source archives may eventually change their compressed byte layout. For stronger reproducibility, pin the tag's commit SHA as well; a release asset with a publisher-provided digest would be preferable if one exists.
- Removing the explicit downloads root changes all Windows builds, not only GitLab. The successful Azure Windows jobs reduce the immediate compatibility risk, but the behavior should remain documented.
- Pre-downloading libdatadog itself remains a possible later optimization and is intentionally out of scope for PR #8962.

## Implemented GitLab file layout

The original proposal used phase-specific files under `.gitlab/ci/` and temporary `gl-` job prefixes. The implementation instead evolved around generated child pipelines and should be treated as the source of truth:

- `.gitlab-ci.yml` defines parent stages, platform producers, bridge jobs, packaging, publishing, and image orchestration.
- `.gitlab/*-unit-tests-child.yml` and `.gitlab/*-integration-tests-child.yml` provide reusable child-job templates.
- NUKE targets in `tracer/build/_build/Build.VariableGenerations.cs` generate the platform/framework matrices consumed by those templates.
- `.gitlab/generated/` is the generation output location; generated configurations are artifacts, not hand-maintained pipeline definitions.
- `.gitlab/*.ps1` and `.gitlab/*.sh` hold focused platform setup and execution logic that would be unwieldy in YAML.
- `tracer/build/_build/docker/gitlab/` defines the content-addressed Windows build image and its update procedure.
- `.gitlab/benchmarks/` remains the home of benchmark-specific pipelines.

Current jobs use descriptive names such as `build-linux-tracer-x64`, `unit-tests-linux-x64`, and `integration-tests-windows`. New jobs should follow the established `<phase>-<platform>-<component>-<architecture>` style and use child-job suffixes for framework or test dimensions. Do not introduce the superseded `.gitlab/ci/` layout, `gl-` prefixes, or a `GITLAB_POC` switch without a new design decision.

## Phase 1: builds and unit tests (implemented)

### Implemented scope

- Build Windows x64.
- Build Linux x64 and ARM64 on glibc and musl.
- Build universal macOS binaries on an amd64 runner.
- Produce platform monitoring-home and diagnostic artifacts.
- Run the native suites required for Azure parity in their producing Windows and Linux x64 jobs.
- Run generated managed-unit-test matrices by target framework on Windows, Linux x64, Linux ARM64, and macOS.

Packaging, publishing, integration tests, and smoke tests are tracked in their later phases even where partial GitLab implementations already exist.

### Image strategy and remaining work

Windows:

- Reuse `tracer/build/_build/docker/gitlab/compute-image-hash.ps1`.
- Require the serialized `build-windows-ci-image` check in every pipeline, skipping rebuilds for existing hashes; do not rely on image-file changes to establish availability.
- Continue failing consumers when their expected content-addressed image is absent.

Linux follow-up:

- Define content-addressed hash inputs and an update script for reusable Linux builder images.
- Publish only the Debian, Alpine, CentOS 7, universal, and ARM64 variants demonstrated to reduce pipeline cost.
- Use `arch:amd64` or `arch:arm64` runners with remote BuildKit.
- Publish content-addressed images under a repository such as:

  ```text
  registry.ddbuild.io/ci/dd-trace-dotnet/dd-trace-dotnet-linux-build-<variant>:<hash>
  ```

Derive the exact Linux image set from measured producer costs; avoid publishing unused variants.

### Build jobs

| Job family | Runner | Purpose |
| --- | --- | --- |
| `build` | `windows-v2:2022` | Unified Windows build, native tests, packaging, and signing using the content-addressed Windows image. |
| `build-linux-tracer-{x64,arm64}[-musl]` | Matching Docker-in-Docker architecture | Managed/native tracer producer for Debian/glibc or Alpine/musl. |
| `build-linux-profiler-{x64,arm64}[-musl]` | Matching Docker-in-Docker architecture | Continuous Profiler producer; x64 jobs also run the Azure-equivalent profiler, native-loader, and native-wrapper suites. |
| `build-linux-universal-{x64,arm64}` | Matching Docker-in-Docker architecture | Universal native loader/wrapper artifacts shared by libc-specific consumers. |
| `build-macos-tracer-amd64` | `macos:sonoma-amd64` | Universal macOS tracer/loader producer for the amd64 managed-test matrix. |

Keep architecture and libc explicit in job and artifact names. Use a matrix only when runner tags, images, artifact names, and `needs` mappings remain easy to audit.

#### Native-test requirement

Do not assume that `BuildTracerHome` or `BuildProfilerHome` automatically runs the native unit tests. Azure invokes them explicitly.

Windows parity requires at least:

```text
CompileTracerNativeTests
RunTracerNativeTests
CompileNativeLoaderNativeTests
RunNativeLoaderNativeTests
CompileProfilerNativeTests
RunProfilerNativeTests
```

The current `build` job provides this Windows parity inline, matching Azure's build-then-native-test topology. It should be moved into the proposed Phase 1 file layout rather than reimplemented.

Additional native-test jobs required for current Azure parity:

| Job | Coverage | Principal NUKE targets |
| --- | --- | --- |
| `build` | Windows x64 and x86, inline after the build | The six tracer, loader, and profiler targets listed above |
| `build-linux-tracer-x64` and `build-linux-profiler-x64` | Linux x64 on glibc | Tracer, profiler, native-loader, and native-wrapper compile/run targets split across the matching producers |
| `build-linux-tracer-x64-musl` and `build-linux-profiler-x64-musl` | Linux x64 on musl | The same Linux native targets in Alpine |

Azure does not currently invoke these native unit-test targets in its Linux ARM64 or macOS build stages, so those platforms are not required for native-test parity in Phase 1.

### Build artifacts

Publish the minimum artifacts required by downstream tests:

- `artifacts/monitoring-home/`
- Required managed build outputs under `artifacts/bin/`
- Required profiler outputs
- Required shared/native outputs
- Native test reports from the producing Windows build job and downstream Linux native-test jobs

Do not publish broad working directories by default. Measure artifact size and transfer time, then add only missing paths required by downstream jobs. Native tests run in their producing build jobs and therefore do not require native bin/object artifacts solely for test handoff.

Current Windows measurements:

| Measurement | GitLab selective build state | Azure `build-windows-working-directory` |
| --- | ---: | ---: |
| Files | 631 | 27,222 |
| Reported/uncompressed size | 4.68 GB | 4,483 MB in the artifact UI |
| Downstream total content | 4.68 GB uncompressed | 4,724.1 MB |
| Physical downstream download | Not reported separately | 2,548.5 MB |
| Download and extraction | Approximately 65 seconds | Duration not available in the captured excerpt |
| Current native-test benefit | Approximately 46 seconds end-to-end | Tests run in the producing build jobs |

Azure's artifact is broader, while the tested GitLab artifact selected native tracer, loader, and profiler state and excluded vcpkg. It was removed from the current pipeline because the transfer had limited value for one native-test consumer. Reconsider a minimal build-state artifact only when additional downstream Windows jobs demonstrate that its shared benefit exceeds its upload, storage, and download cost.

### Managed unit-test jobs

| Job pattern | Matrix | Runner | Dependency | NUKE target |
| --- | --- | --- | --- | --- |
| `unit-tests-windows:*` | NUKE-selected Windows TFMs: 5 normally, 10 for thorough runs | `windows-v2:2022` | parent `build` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |
| `unit-tests-linux-x64:*` | NUKE-selected Linux x64 TFMs: 4 normally, 9 for thorough runs; Debian/glibc | `docker-in-docker:amd64` | parent `build-linux-tracer-x64` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |
| `unit-tests-linux-musl-x64:*` | Same NUKE-selected TFMs; Alpine/musl | `docker-in-docker:amd64` | parent `build-linux-tracer-x64-musl` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |
| `unit-tests-linux-arm64:*` | NUKE-selected Linux ARM64 TFMs: 5 normally, 7 for thorough runs; Debian/glibc | `docker-in-docker:arm64` | parent `build-linux-tracer-arm64` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |
| `unit-tests-linux-musl-arm64:*` | Same ARM64-selected TFMs; Alpine/musl | `docker-in-docker:arm64` | parent `build-linux-tracer-arm64-musl` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |
| `unit-tests-macos-amd64:*` | NUKE-selected macOS TFMs: 4 normally, 9 for thorough runs | `macos:sonoma-amd64` | parent `build-macos-tracer-amd64` via `needs:pipeline:job` | `BuildManagedUnitTests RunManagedUnitTests --framework $FRAMEWORK` |

Native suites publish JUnit-compatible XML with `artifacts:reports:junit`. Managed suites currently retain TRX results as ordinary artifacts; converting them for GitLab's test-report UI remains follow-up work.

Current implemented build-and-unit-test slice:

- 6 primary tracer/platform producers: Windows, Linux x64 glibc and musl, Linux ARM64 glibc and musl, and macOS amd64. Separate Linux profiler and universal loader/wrapper producers support integration-test consumers. Native tests run inside the relevant Windows and Linux x64 producers.
- 1 matrix-generator job and 4 child-pipeline bridge jobs.
- 5 Windows managed-unit-test jobs normally; 10 for thorough runs.
- 8 Linux x64 managed-unit-test jobs normally; 18 for thorough runs.
- 10 Linux ARM64 managed-unit-test jobs normally; 14 for thorough runs.
- 4 macOS managed-unit-test jobs normally; 9 for thorough runs.
- Continue validating the concurrency budget with the CI Infrastructure team because generated integration matrices and shared runner capacity make a single static job count misleading.

### Phase 1 validation criteria

- Normal and thorough generated matrices pass on representative merge requests.
- Existing Azure and pre-migration GitLab jobs remain green during parallel validation.
- Each build publishes the expected platform artifacts.
- Native test reports appear in GitLab's test-report UI, and every managed test job retains complete TRX results and diagnostics.
- GitLab and Azure monitoring-home outputs are equivalent for the same commit, allowing timestamps and explicitly documented signing differences.
- Compare artifacts manually for approximately the first ten successful migration runs after a material producer or packaging change.
- No unexplained binary or file-set differences.
- Windows build remains below 25 minutes before AMI pre-pull and targets approximately 12–17 minutes after pre-pull.
- Each Linux build cell targets 25 minutes or less.
- macOS build targets 30 minutes or less.
- Total build and unit-test wall clock targets 75 minutes or less, including queueing.
- Experimental additions remain reversible through focused GitLab `rules` or isolated commits without disabling established coverage.

## Phase 2

No separate Phase 2 is currently required. Managed and native unit tests are part of Phase 1.

## Phase 3: integration tests

The implementation uses the generated child pipelines and reusable templates under `.gitlab` described above rather than a single `.gitlab/ci/test-integration.yml` file.

Current implementation:

- Linux x64 integration jobs use `docker-in-docker:amd64` and cover both glibc and musl across the NUKE-selected frameworks. Dependency-free cells run the tester image directly; Docker-dependent cells reuse `docker-compose.yml`.
- Tracer, ASM, CI Visibility, two Docker dependency groups, and portable-PDB optimized/unoptimized Debugger cells are generated as separate Linux x64 jobs.
- Windows x64 and x86 generate Tracer, ASM, and CI Visibility cells. Debugger cells cover portable/full PDBs and optimized/unoptimized builds on both architectures, subject to the Azure-compatible x86 framework exclusions.
- Windows IIS runs in separate `net48` x64/x86 Tracer and ASM cells. LocalDB has a dedicated `net48` x64 cell and MSMQ runs in eligible regular Tracer cells. Chrome runs in one blocking `net10.0` x64 host cell with checkout-local tools because Server Core lacks its runtime dependencies. Regular Tracer and ASM cells also run the Windows regression-test target used by Azure.
- Linux ARM64 generates Debian and Alpine cells for Tracer, ASM, CI Visibility, Docker-dependent tests, and optimized/unoptimized Debugger tests. The newly added CI Visibility cells still require pipeline validation.
- Windows Azure Functions has a dedicated x64 `net6.0`-`net10.0` matrix with pinned Functions Core Tools and Storage Emulator dependencies in the ephemeral test image.
- Windows Docker-dependent coverage remains pending; Azure currently skips these tests too while its Windows Docker test-agent setup is disabled.

Remaining integration work:

- Add macOS integration tests per supported framework.
- Mirror profiler integration tests on Windows and Linux.

The generated per-framework, per-platform matrix favors failure isolation. Continue measuring durations and split further only where a job approaches its timeout or becomes too costly to retry.

Queue duration must be evaluated independently from execution duration. In particular, the current Linux integration critical path includes `windows-v2:2022` multi-version sample producers. Confirm whether those MSBuild targets can move to Linux; otherwise reserve or increase Windows capacity before expanding the matrix further. After correctness parity is established, introduce per-TFM/platform sample producer artifacts so multiple Tracer, ASM, Docker, Debugger, and regression consumers do not repeat compatible sample compilation.

## Phase 3.5: packaging (partially implemented)

The existing Windows `build` job creates and signs GitLab-built deliverables and five NuGet packages. `sign-nuget-packages` imports and signs the three packages whose complete multi-platform inputs still come from Azure. The `publish` job uploads the combined set, and release preparation replaces matching Azure artifacts with those GitLab-published copies before checksums and publication. [PR #9196](https://github.com/DataDog/dd-trace-dotnet/pull/9196) extends this path so symbol packages emitted by the GitLab-built package set are uploaded with their `.nupkg` counterparts and replaced during release preparation; the three imported Azure packages do not produce symbol packages.

Remaining packaging work:

- Remove the Azure handoff for the packages and platform artifacts that GitLab does not yet build independently.
- Produce Linux tar.gz, deb, and rpm artifacts from the matching architecture/libc producers.
- Verify and reproduce Azure's package-signing behavior, including any GPG signing.
- Compare names, contents, permissions, symbols, checksums, retention, and signing for the same commit.
- Keep packaging complete before enabling smoke tests that consume installed artifacts.

## Phase 4: smoke tests (planned)

Add smoke-test jobs using the established parent/child layout; do not create the superseded `.gitlab/ci/test-smoke.yml` path.

Candidate categories:

- Installer
- NuGet
- Tool
- Trimming
- Self-instrumentation
- Fleet Installer
- `dd-dotnet`

Use matrices over architecture, libc, and .NET version where appropriate.

- Linux smoke tests use Docker-in-Docker microVMs.
- Windows smoke tests use `windows-v2:2022`.
- macOS should initially cover applicable tool tests on `macos:sonoma-amd64`, matching the migrated macOS build and unit-test runner.

Start with approximately 10–12 job definitions and measure the expanded matrix before enabling all cells by default.

## Phase 5: validation and switchover

Follow the migration RFC's **Validation and promotion**, **Cutover**, and **Completion criteria** sections rather than maintaining separate thresholds here. Experimental runs are not automatically promotion evidence. Record equivalent Azure/GitLab comparisons, classify disagreements, and use CI Visibility to check test counts, attribution, and results; matching failures do not qualify a slice for promotion.

Promote independent slices as soon as they satisfy those gates. Migrate and validate downstream artifact consumers before retiring their Azure producers. Transfer required-check authority through the reviewed One Pipeline configuration change, retaining Azure definitions and resources for the RFC's observation and rollback windows.

After consumers no longer depend on them, remove the cross-CI download scripts, Azure status/reporting integrations, and Azure pipeline resources according to the RFC's decommissioning and retention requirements.

## Verification procedure

### Local command sanity

Windows:

```powershell
docker run --rm `
  -v "${PWD}:C:\src" `
  $WINDOWS_BUILD_IMAGE `
  BuildTracerHome BuildProfilerHome BuildNativeLoader BuildDdDotnet
```

Run the six explicit Windows native-test targets immediately after the production build in the same job when validating Phase 1 parity.

Linux:

```bash
docker run --rm -v "$PWD:/src" <image> \
  ./tracer/build.sh <platform build targets>
```

Run the x64 glibc and musl native-test targets separately to match Azure. ARM64 native unit tests are not part of current Azure parity.

macOS:

```bash
./tracer/build.sh \
  CreateRequiredDirectories \
  CompileManagedLoader \
  BuildNativeTracerHome \
  BuildManagedTracerHome \
  BuildNativeLoader
```

No macOS native unit-test targets are required for current Azure parity.

### Pipeline dry run

- Push a branch and confirm the expected normal or thorough generated matrices are created.
- Inspect the generated configuration artifacts before relying on their child-pipeline bridges.
- Confirm each job selects the intended runner and image.
- Confirm build and sample artifacts are available through same-pipeline or `needs:pipeline:job` dependencies as appropriate.
- Confirm native JUnit reports and managed TRX artifacts are retained.
- Record execution and queue duration separately.

### Artifact comparison

For the same commit:

1. Download GitLab and Azure artifacts.
2. Normalize timestamps and known signing differences.
3. Compare file lists, binary contents, symbols, permissions, and expected executable formats.
4. Treat every other difference as a migration defect until explained.

### AMI pre-pull validation

Before updating the runner AMI:

- Record the exact requested image tag.
- Record the `Unable to find image ... locally` timestamp.
- Record the final `Downloaded newer image` timestamp.

After deployment:

- Confirm the exact hash-tagged image exists locally.
- Confirm no layers are downloaded before the build.
- Compare fresh-runner duration with the prior 7–9 minute pull.

### Parallel-pipeline safety

- Confirm `.azure-pipelines/ultimate-pipeline.yml` remains functionally unchanged until each equivalent GitLab slice completes its parallel-validation window.
- Confirm existing GitLab build, publish, benchmark, OCI, and serverless jobs remain functional.
- Run a clean `master` build after foundational image changes.

## Open decisions and risks

### Immediate

- **Windows Selenium:** the generator no longer emits the host-based Selenium cell, and the Windows entry script rejects `TEST_SUITE=selenium` before image checks, credential exchange, or host setup. Investigate whether a suitable Windows container image can run these tests on supported shared runners; the failure in the current image does not establish that containers cannot support them. Retain the implementation and re-enable the cell once that container-based approach is validated. Azure Selenium coverage remains unchanged; this is an explicit GitLab coverage gap, not a passing test result. Already-created pipelines use their original revision and are unaffected by this source change.
- **macOS virtualization:** validate GitLab's shared macOS virtualization offering with CI Infrastructure instead of assuming dedicated EC2 hosts are needed. Confirm Intel/x64 availability, required SDKs and native toolchains, build/test compatibility, isolation, and performance before changing the current runner configuration. Existing macOS jobs remain unchanged pending that validation.
- Decide whether to centralize the vcpkg version or explicitly document why the Docker and NUKE copies may diverge.
- Pin and verify the vcpkg archive checksum, or document the accepted reproducibility tradeoff.
- Recompute and publish the final Windows image hash.
- Update the `ci-platform-machine-images` PR to pre-pull that exact tag.
- Make `docker pull` failures explicit in the pre-pull script:

  ```powershell
  docker pull $image
  if ($LASTEXITCODE -ne 0) {
      throw "Failed to pull Docker image '$image' (exit code $LASTEXITCODE)."
  }
  ```

- Run the Windows 2022 Packer build manually on the AMI PR.
- Deploy the AMI and validate the measured pull-time reduction.
- Decide whether the Windows Packer job must become a required PR check. It is manual on PR branches and automatic on `main`.

### Build and unit-test follow-ups

- Rename the existing Windows `build` job to `build-windows-tracer-x64` after updating and validating every artifact, packaging, publishing, and child-pipeline consumer.
- Confirm the concurrent-job and runner-capacity budget with CI Infrastructure.
- Validate changes to the Linux x64 profiler/native-loader/native-wrapper producers and their artifacts over repeated pipelines; the Windows mapping is complete and green.
- Define the minimum artifact set for each downstream test job.
- Continue monitoring generated child pipelines' same-pipeline sample-artifact `needs` edges and parent build-artifact downloads as matrices evolve.
- Decide which content-addressed Linux image variants are worth publishing instead of building on every pipeline.
- Define Linux image ownership, rebuild procedure, hash inputs, and publication permissions.
- Decide how image-building jobs authenticate without creating private-repository dependencies that violate public-repository guidance.

### Later phases

- Decide when to add the Linux x64 R2R variant.
- Decide whether later integration families can reuse these per-TFM sample jobs or require additional sample variants.
- Extend the generated-child-pipeline approach to macOS and profiler integration tests as they migrate.
- Confirm Linux package-signing parity.
- Re-evaluate Dockerfile layer splitting if AMI pre-pull and vcpkg initialization do not meet the Windows target.
- Consider pre-caching libdatadog after measuring its remaining contribution.
- Define status-reporting and Datadog metrics for Azure/GitLab agreement.

## Critical files

### Current implementation

- `.gitlab-ci.yml`: parent pipeline, producers, bridges, packaging, publishing, and image orchestration.
- `.gitlab/one-pipeline.locked.yml`: shared pipeline integration.
- `.gitlab/windows-unit-tests-child.yml`, `.gitlab/linux-unit-tests-child.yml`, and `.gitlab/macos-unit-tests-child.yml`: managed-unit-test child templates.
- `.gitlab/windows-integration-tests-child.yml` and `.gitlab/linux-integration-tests-child.yml`: integration-test child templates.
- `.gitlab/run-windows-integration-tests.ps1` and `.gitlab/run-linux-integration-tests.sh`: platform integration-test orchestration.
- `.gitlab/build-multi-version-samples.ps1`: per-framework sample producer.
- `.gitlab/download-single-step-artifacts.sh` and `.gitlab/download-serverless-artifacts.sh`: temporary Azure handoff to remove during switchover.
- `tracer/build/_build/Build.VariableGenerations.cs`: NUKE-owned generated matrix definitions.
- `tracer/build/_build/docker/gitlab/UPDATING_IMAGE.md`, `gitlab.windows.dockerfile`, and `compute-image-hash.ps1`: Windows image definition and lifecycle.
- `build/cmake/FindLibunwind.cmake`: libunwind dependency build, including CI-safe clone verbosity.
- `.gitlab/benchmarks/`: benchmark-specific pipelines and scripts.
- `ci-platform-machine-images/packer/windows/scripts/base/pre-pull-docker-images.ps1` in the separate runner-image repository: Windows AMI image pre-pull.

### Existing sources of truth

- `.azure-pipelines/ultimate-pipeline.yml`: current parity reference until Phase 5.
- `tracer/build/_build/Build.cs` and related partial files: NUKE orchestration and target source of truth.
- `tracer/build.sh` and `tracer/build.cmd`: platform launchers.
- Existing Dockerfiles and Docker Compose files: test and packaging environment definitions.
