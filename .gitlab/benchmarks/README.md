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
