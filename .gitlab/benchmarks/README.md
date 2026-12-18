# Benchmarks

GitLab CI configuration for the benchmarks that run on the
[Benchmarking Platform](https://datadoghq.atlassian.net/wiki/spaces/APMINT/pages/2419261562/Benchmarking+Platform).

## Layout

- `microbenchmarks.yml`: BenchmarkDotNet microbenchmarks.
    - `run-benchmarks` runs them on an ephemeral Windows instance via `bp-infra`, then converts,
      uploads and comments on the PR.
    - `check-big-regressions` fails on regressions above the threshold defined on
      `bp-runner.fail-on-regression.yml`.
- `microbenchmarks/`: files used by `run-benchmarks`.
    - `infrastructure/`: `bp-infra` provision files.
    - `scripts/`: fetch, convert, upload and PR comment steps.
- `macrobenchmarks.yml`: k6 load tests against a sample ASP.NET app on x86, arm64 and Windows.
    - Runs on every pipeline, non-interruptible on `master`.
    - `check-slo-breaches` gates releases based on SLOs defined on `bp-runner.fail-on-breach.yml`.
    - Steps, k6 script, and bp-infra provisioning live in `macrobenchmarks/`; scripts shared
      with other suites (Azure pipeline wait) live in `shared/`.
- `shared/`: scripts shared by multiple suites (`wait-for-pipeline.sh` and its
  `steps/retry.sh` dependency).
- `dsm-throughput.yml`: Data Streams Monitoring throughput benchmark.
    - Runs on every pipeline, non-interruptible on `master`.
    - Steps live in the `dd-trace-dotnet/data-streams-monitoring` branch of
      [benchmarking-platform](https://github.com/DataDog/benchmarking-platform).
- `dotnet-aspnet-realworld-parallel` stages: included in the root `.gitlab-ci.yml` from
  [apm-sdks-benchmarks](https://github.com/DataDog/apm-sdks-benchmarks/tree/main/.gitlab).
    - Change them there.
- Speedlab macrobenchmarks: included in the root `.gitlab-ci.yml` from
  [speedlab](https://gitlab.ddbuild.io/DataDog/apm-reliability/speedlab), see below.

## Macrobenchmarks: Speedlab

The root `.gitlab-ci.yml` includes the Speedlab macrobenchmark jobs from
[`DataDog/apm-reliability/speedlab`](https://gitlab.ddbuild.io/DataDog/apm-reliability/speedlab)
in the `benchmarks` stage, next to the suites above. They measure this pipeline's commit:
`speedlab-dotnet-azdo-build` waits for the Azure DevOps build of `CI_COMMIT_SHA`, each
benchmark job runs the workload against that build on its own EC2 host, and its convert job
turns the results into Benchmarking Platform format.

| Include | Workload |
| --- | --- |
| `ci-sdk-dotnet-aspnet-realworld.yml` | ASP.NET realworld app: baseline, tracing and tracing with the bridge API |
| `ci-sdk-dotnet-aspnet-simplecontroller-tracer.yml` | ASP.NET simple controller with tracer configurations (baseline, calltarget NGEN, single span, trace stats, manual and manual plus automatic instrumentation, tracer disabled) |
| `ci-sdk-dotnet-aspnet-simplecontroller-profiler.yml` | ASP.NET simple controller with profiler configurations (profiler, walltime, exceptions, CPU) |
| `ci-sdk-dotnet-kafka-dsm.yml` | Kafka throughput with and without Data Streams Monitoring |

The jobs are allowed to fail. Setting `SPEEDLAB_RUN=true` on a pipeline starts
them; `SPEEDLAB_RUN_JOBS`, a job-name regex, limits that to matching benchmark jobs and
leaves the others manual (`speedlab-dotnet-azdo-build` starts either way). The
`workflow:rules` in `.gitlab-ci.yml` set these variables per pipeline:

| Pipeline | Benchmark jobs started |
| --- | --- |
| `master`, "Benchmark nightly run" schedule (`BENCHMARK_RUN=true`, 22:00 UTC) | all |
| `release/*` and `hotfix/*` branches | all |
| `master`, any other pipeline (e.g. push, other schedules) | `speedlab-dotnet-aspnet-realworld` and `speedlab-dotnet-kafka-dsm` |
| PRs and other branches, tags | none (manual) |

Convert and check jobs run after their benchmark job succeeds.

To start them on another pipeline, run it with the pipeline variable
`SPEEDLAB_RUN=true`, optionally with `SPEEDLAB_RUN_JOBS=/regex/` to start only
the matching jobs. Pipeline variables take precedence over the `workflow:rules`
ones; on `master`, such a pipeline still gets the `SPEEDLAB_RUN_JOBS` subset above
unless it also sets `SPEEDLAB_RUN_JOBS=/.*/`. To run one benchmark by hand on a
manual pipeline, play `speedlab-dotnet-azdo-build` first: the benchmark jobs need it.

`speedlab-check-dotnet-aspnet-realworld` compares the `datadog-tracing` condition
with thresholds committed in Speedlab. Suites, conditions and thresholds are
maintained in Speedlab; see its `docs/sdk-ci.md` and `docs/grid.md`.

## The "Benchmarks" PR comment

The "Benchmarks" PR comment (`microbenchmarks/scripts/post-pr-comment.sh`) reports `allocated_mem`
changes only, via `--metrics='["allocated_mem"]'` on `benchmark_analyzer compare pairwise`.
`execution_time` and `throughput` changes are covered by "Execution-Time Benchmarks Report" comments.
`check-big-regressions` still checks every metric; only the comment is filtered.

## Marking a benchmark as flaky

Add it to `FLAKY_BENCHMARKS_REGEX` in the suite's file:

- Microbenchmarks: `run-benchmarks` in `microbenchmarks.yml`.
- Macrobenchmarks: top-level `variables` in `macrobenchmarks.yml`.

The benchmark still runs and reports, but doesn't fail performance quality gates:
`check-big-regressions` (percentage-based) and `check-slo-breaches` (SLO-based).

- The regex matches anywhere in the scenario name.
    - `SpanBenchmark` quarantines every `SpanBenchmark` method and framework.
    - Anchor with `^...$` to target one scenario.

```yaml
FLAKY_BENCHMARKS_REGEX: "SpanBenchmark|^Benchmarks\\.Trace\\.RedisBenchmark\\.SendReceive netcoreapp3\\.1$"
```

Open a ticket to fix or remove it. See
[Flaky Benchmarks Monitoring](https://datadoghq.atlassian.net/wiki/spaces/APMINT/pages/7223313012/Flaky+Benchmarks+Monitoring).

## Updating the .NET SDK

The benchmark environments pin their own SDKs, decoupled from the repo's
`global.json` (see [Updating the .NET SDK Version](../../docs/development/UpdatingTheSdk.md)).
The sample app is built with these SDKs in CI, so on an SDK bump, update the
pins and rebuild:

- Linux macrobenchmarks:
    - Update the pins in `macrobenchmarks/container/Dockerfile` (the
      dotnet-install `--version` and the `dotnet/sdk` base tag).
    - Run the manual `build-benchmark-ci-images` job, then repin
      `MACROBENCHMARKS_CI_IMAGE` in `macrobenchmarks.yml` to the produced tag
      (on the build logs, or reconstructed from `BASE_CI_IMAGE_SUFFIX`).
- Windows macrobenchmarks:
    - Update `NET_CORE_SDK_VERSION` (and the ASP.NET/Desktop runtime versions)
      in `macrobenchmarks/infrastructure/ami.yaml`.
    - Run the manual `build-dd-trace-dotnet-macrobenchmarks-ami` job; bp-infra
      picks up the new AMI.
