# Datadog .NET Tracer (`dd-trace-dotnet`) Release Notes

































































## [Release 3.61.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.61.0)

## Summary

* [Tracer] Activity integration improvements
* [CI Visibility] Fixes for code-coverage rewriter
* [ASM] Add API Security normalized route tag
* [Continuous Profiler] Various performance improvements and bug fixes
* [Debugger] Various performance improvements and bug fixes
* [Serverless] Update Datadog.Serverless.Compat to 1.13.0

## Changes

### Tracer
* Fix manual-only `TracerSettings` fallback defaults (#9819)
* Require explicit opt-in for OTLP APM RED metrics computation (#9628)
* Remove some `Activity` duck-type boxing (#9848)
* Optimise OTel ResourceAttributeProcessor  (#9910)
* Add `Activity` telemetry for missed Stops and ID formats (#9939)

### CI Visibility
* [CI Visibility] Stop coverage rewrites from chaining path-lock waits (#10014)
* [CI Visibility] Drop per-test coverage after an uninstrumented assembly loads (#10015)

### ASM
* [ASM] Add the API Security normalized route tag for ASP.NET Core (#9552)
* [IAST] Bound hardcoded secrets buffer and catch analyzer exceptions (#9972)
* [IAST] Trim weak hash/cipher algorithm config entries (#9988)
* [IAST] Resolve stack source info only for vulnerabilities kept by deduplication (#9990)

### Continuous Profiler
* [Profiler] Disable signal-based profiling for .NET Finalizer on .NET 8 Linux ARM64 (#9867)
* [Profiler] Stop queuing allocation samples when only live heap profiling is enabled (#9879)
* [Profiler] Fix duplicate export heartbeat metric and null metadata check in GetInfoJson (#9897)
* [Profiler] Refactor SsiManagerTest with fixture, bounded polling, and idiomatic assertions (#9901)
* [Profiler] Remove sleep races and Sample::ValuesCount pollution in collector and provider tests (#9903)
* [Profiler] Do not count failed allocations in the allocation profile (#9912)
* [Profiler] Deduplicate ReferenceChainTest setup with a shared fixture (#9922)
* [Profiler] Consolidate configuration tests with ScopedEnvVar and TEST_P tables (#9923)
* [Profiler] Limit the clang-tidy report to the profiler code (#9948)
* [Profiler] Initialize the members that are read before they are set (#9953)
* [Profiler] Fix overflows found by static analysis and remove the operational metrics (#9954)
* [Profiler] Prevent duplicate Windows x64 thread resumes (#9981)
* [Profiler] Release leftover Windows x64 suspend before resampling (#9983)
* [Profiler] Reserve the laptop for reference-chain measurements (#10003)
* [Profiler] Exercise .NET 11 runtime async in profiler samples (#10004)
* [Profiler] Separate forced reference-chain walks from live admission (#10006)
* [Profiler] Compare reference trees and verify per-root paths with an independent oracle (#10007)
* [Profiler] Wait for _pLoopThread publication before sampling (#10020)
* [Profiler] Fix the Windows StackSamplerLoop test after the constructor change (#10033)
* [Profiler] Handle Agent rejections of ETW registration and unregistration (#10047)

### Debugger
* [Debugger] Surface C# local functions in symbol database under their source name (#9518)
* [Debugger] Remove the unused adaptive cache (#9543)
* [Debugger] DEBUG-6536 Check the probe's rate first and skip known-dropped conditional probes (#9845)
* [Debugger] DEBUG-2606 Serialize primitive arrays without boxing (#9850)
* [Debugger] DEBUG-6463 Begin async span probes only on a call's first MoveNext (#9851)
* [Debugger] DEBUG-4673 Apply maxReferenceDepth to nested collections (#9852)
* [Debugger] DEBUG-4009 Stop tagging a captured frame with a no-capture reason in Exception Replay (#9854)
* [Debugger] Capture values by their runtime type and don't run customer exception overrides (#9894)
* [Debugger] Avoid IndexOutOfRangeException for short state machine field names (#9944)
* [Debugger] Limit the matches Regex timeout to a few values on .NET 6+ (#9978)

### Serverless
* [Azure Functions] Skip Git metadata extraction in isolated Azure Functions host processes (#9921)
* [Serverless] Bump Datadog.Serverless.Compat to 1.13.0 (#10021)

### Fixes
* [Tracer] Reject non-lowercase-hex version in W3C traceparent parsing (#9896)
* Fix a couple of minor ActivityHandler bugs (#9975)

### Miscellaneous
* [Profiler] Add the fault address and loaded modules to Linux crash reports (#9911)
* [SCA] Report the core library file version as runtime_version in telemetry (#9987)
* Revert "[SCA] Report the core library file version as runtime_version in telemetry" (#10067)

### Build / Test
* Fix flake in Activity tests (#10032)
* Fix broken Sqlite integration tests in .NET Core 3.0 (#9970)
* [Benchmarks] Migrate macrobenchmarks into the repo (#9828)
* Update and test newer System.Data.SQLite (#9895)
* Use restored NuGet cache for managed unit tests (#9919)
* [Test Package Versions Bump] Updating package versions (#9930)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9934)
* Fix flake in hangfire tests (#9936)
* [Benchmarks] Narrow flaky quarantine to detected benchmarks, comment on allocated_mem only (#9937)
* [Build] Check that the test agent receives a profile in the smoke tests (#9960)
* [Test Package Versions Bump] Updating package versions (#9968)
* Run native unit tests on Linux arm64 (#9973)
* Run gRPC and RabbitMQ integration tests with the OTel bridge enabled (#9974)
* [CI] Stop leftover sample processes before the profiler Windows benchmarks (#9976)
* Fix CI restore failure by updating System.Text.Json (#9986)
* Double number of prs to end code freeze on (#9989)
* [CI] Remove the macOS job from the tracer CppCheck stage (#9991)
* Build Windows smoke test agent on ltsc2025 (#9992)
* Stop uploading .nupkg archives in working-directory artifacts (#9996)
* [CI] Keep the inherited NU1901-1904 suppression in projects that set their own NoWarn (#9999)
* Swap pools and bump the docker version used in some tests (#10000)
* [Test Package Versions Bump] Updating package versions (#10005)
* [Smoke Test Docker Image Bump] Updating docker image tags (#10010)
* [Benchmarks] Add missing macrobenchmark SLOs and modify stale ones (#10025)
* Fix swapped NuGet version comments (#10028)
* Bump windows docker image (#10029)
* Restore legacy Serilog test coverage on modern .NET (#10052)
* Add a review rule for recording calculated configuration telemetry (#9893)
* [DSM] Fix flaky AWS SQS DSM test by waiting for agent discovery (#9938)


[Changes since 3.60.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.60.0...v3.61.0)

## [Release 3.60.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.60.0)

## Summary

* [DSM] Encode AWS / Kinesis pathway context with a single Base64 layer (#9595)
* Add support for RabbitMQ.Client 7.3.0+ (#9824)
* Add support for MySqlConnector 3.x (#9748)
* Add support for Npgsql 11 (#9781)
* Add support for Microsoft.Data.SqlClient 8.x.x (#9872)
* [AppSec] Export security reports and metadata over OTLP (#9715)
* [Azure Messaging] Inherit producer sampling on receive spans (#9861)
* [Azure Messaging] Tag inherited sampling decisions (#9891)
* [AWS] Tag resource ARNs on Kinesis, Step Functions, SNS and DynamoDB spans (#9758)
* [Test Optimization] Collect per-test coverage when dotnet test runs Microsoft.Testing.Platform on built assemblies (#9838)

## Changes

### Tracer
* Skip telemetry for log we can't do anything about (#9787)
* [Tracer] Refetch re2 when its version changes (#9820)
* Add support for RabbitMQ.Client 7.3.0+ (#9824)
* Add fixes for OpenTelemetry Activity bridge (#9830)
* Fix nullability of Activity duck-type members (#9842)
* [Azure Messaging] Inherit producer sampling on receive spans (#9861)
* [Azure Messaging] Tag inherited sampling decisions (#9891)

### CI Visibility
* [CI Visibility] Preserve diagnostics when the coverage memory stress test fails (#9696)
* [CI Visibility] Write portable PDBs when coverage rewrites Windows PDBs (#9761)
* [Test Optimization] Skip VSTest-only arguments when dotnet test runs Microsoft.Testing.Platform (#9797)
* [CI Visibility] Use the shared file path comparer in coverage and runner code (#9821)
* [Test Optimization] Collect per-test coverage when dotnet test runs Microsoft.Testing.Platform on built assemblies (#9838)
* [CI Visibility] Replace Regexes with basic string manipulation (#9870)

### ASM
* [AppSec] Export security reports and metadata over OTLP (#9715)
* [IAST] Make JWT and email redaction regexes linear and cap value length (#9908)
* [IAST] Use 5 s regex timeout in RedactionTests to fix macOS flakes (#9920)

### Continuous Profiler
* [Profiler] Use NiceMock instead of custom mock (#8773)
* [Profiler] Make sure we run OpenLDAP test on all frameworks (#9336)
* [Profiler] Add feature presets and a common test run result (#9675)
* [Profiler] Migrate wave A profiler tests to the new APIs (#9678)
* [Profiler] Migrate wave B profiler tests to the new APIs (#9689)
* [Profiler] Add a named builder for test stack frames (#9782)
* [Profiler] Migrate the remaining profiler tests to the new APIs (#9783)
* [Profiler] Migrate smoke, Linux-only and Windows-only profiler tests to the new APIs (#9784)
* [Profiler] Bump libunwind to v1.8.3-custom-4 (aarch64 signal-frame hang fix) (#9786)
* [Profiler] Remove legacy profiler test helpers (#9793)
* [Profiler] Refetch libunwind when its pin changes (#9802)
* [Profiler] Use Fluent Assertions in profiler integration tests (#9804)
* [Profiler] Use the shared pprof protobuf file in AllocSimulator (#9805)
* [Profiler] Enable tcp_tw_reuse=1 on ProfilerIntegrationTests to avoid OpenLDAP port exhaustion (#9823)
* [Profiler] Start Samples.WaitHandles waiters only after the owner holds every resource (#9840)
* [Profiler] Cache all native code versions in ManagedCodeCache (#9846)
* [Profiler] Fix TieredCompilationCodeCacheTest on Windows (#9881)
* [Profiler] Fall back to the base symbol for LFS64 wrappers on musl (#9882)
* [Profiler] Replace tmpnam with RAII TempDirectory and refactor ProfileExporterTest (#9902)
* [Profiler] Prevent tracer warmup contention in TieredCompilationCodeCacheTest (#9905)
* [Profiler] Skip live heap tracking when AllocationSampled has no object address (#9906)

### Debugger
* [Debugger] Make redaction cache hits lock-free and allocation-free (#9538)
* [Debugger] DEBUG-6536 Count later snapshots toward the global snapshot limit (#9799)
* [Debugger] DEBUG-6472 Test several line probes on the same line at once (#9849)
* [Debugger] DEBUG-4976 Emit probe statuses with the current service name (#9853)
* [Debugger] DEBUG-4002 Support DD_DYNAMIC_INSTRUMENTATION_UPLOAD_INTERVAL_SECONDS (#9855)
* [Debugger] Check the runtime type before calling ToString in snapshots (#9873)
* [Debugger] Check the runtime type before calling ToString in expression dumps (#9874)

### Serverless
* [AWS] Tag resource ARNs on Kinesis, Step Functions, SNS and DynamoDB spans (#9758)

### Feature Flags
* test(ffe): update canonical fixtures (#9060)
* [FFE] Index ONE_OF and NOT_ONE_OF lists when the configuration is parsed (#9866)
* fix(feature-flags): replace selected remote configuration (#9899)

### Fixes
* [OTEL] Export unchanged async and carried-forward synchronous cumulative metric series (#9714)
* Fix rare startup-shutdown logging crash (#9795)
* [OTEL] Accept only ASCII instrument names, as the OTel spec requires (#9831)
* Merge `IActivity` and `IW3CActivity` (#9835)
* Handle null Aerospike user keys (#9865)

### Miscellaneous
* Fix spankind for AWS Kinesis (#8562)
* Add integration manifests for .NET data-store integrations (#9660)
* Add integration manifests for .NET Serverless integrations (#9673)
* Add integration manifests for .NET messaging, RPC, and job integrations (#9674)
* Add support for MySqlConnector 3.x (#9748)
* Enable (and address) LINQ efficiency analyzers (#9760)
* Add support for Npgsql 11 (#9781)
* [Benchmarks] Disable telemetry in microbenchmarks (#9791)
* Resolve inherited private property accessors when duck typing (#9858)
* Add support for Microsoft.Data.SqlClient 8.x.x (#9872)

### Build / Test
* Build profiler and tracer native libs on recent linux os (#9174)
* Remove BenchmarkDotNet IterationSetup and CLI overrides to increase stability (#9458)
* Use a complete sysroot instead of a link-based sysroot (#9487)
* Use sysroot to build dd-dotnet (#9489)
* Add additional .NET 11 smoke tests and consolidate (#9703)
* Publish to nuget.org using a staging group (#9755)
* Enable (and address) string/reflection efficiency analyzers (#9766)
* Shift the biweekly release schedule (#9771)
* [Test Package Versions Bump] Updating package versions (#9774)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9775)
* Update labeller and release notes generator (#9777)
* Fix broken `[Test Package Versions Bump]` PRs (#9778)
* Route all instrumentation manifests to apm-idm-dotnet in CODEOWNERS (#9779)
* Enable (and address) readonly struct analyzer (#9785)
* Enable (and address) API-design analyzers (#9789)
* Fix tests for Quartz 4.8.1 (#9796)
* Enable (and address) syntax and style analyzers (#9807)
* Use the .NET 11 SDK in universal dockerfile (#9839)
* Make `AspNetCoreDiagnosticObserverTests` writer stub thread-safe (#9843)
* Remove NativeValidation.Tests project (#9856)
* Pin benchmarking-platform-tools-ubuntu to 7cfba0c4 (#9859)
* ci: update LLM validation platform to v0.1.8 (#9860)
* Bump the gh-actions-packages group across 4 directories with 6 updates (#9863)
* [Build] Fix leaks, split callback tests, and run native loader tests in Linux tracer CI (#9868)
* [Tracer] Fix COM leaks, remove empty MetadataBuilderTest, and clean up native unit tests (#9869)
* [Benchmarks] Rename UNCONFIDENCE_THRESHOLD to SIGNIFICANT_IMPACT_THRESHOLD (#9890)

### Data Streams Monitoring
* [DSM] Encode AWS / Kinesis pathway context with a single Base64 layer (#9595)


[Changes since 3.59.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.59.0...v3.60.0)

## [Release 3.59.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.59.0)

## Summary

- [CI Visibility] Improvements and bug fixes for code coverage
- [AAP] Automatically enable OTel thread context when AAP is enabled
- [Continuous Profiler] Bug fixes for arm64 unwinding
- [Dynamic Instrumentation] Capture fields of non-null nullable structs
- [FFE] Add flag selection option to the OpenFeature provider
- [Serverless] Add option to strip injected _datadog context from Lambda payloads

## Changes

### Tracer
* [Tracer] Keep running shutdown hooks after one throws (#9617)
* Separate trace normalization from stats processing (#9669)

### CI Visibility
* [CI Visibility] Fix coverage rewriter and counter lifetime defects (#9663)
* [CI Visibility] Reject incomplete coverage IPC snapshots at the deadline (#9697)

### ASM
* [AppSec] Report appsec.waf.requests once per request with block_failure and rate_limited (#9699)
* [AppSec] Report WAF input truncation as the RFC defines it (#9711)
* [AAP] Enable OTel thread context by default when AppSec is enabled (#9721)
* [IAST] Test the source method of a generic async method called with a reference type (#9730)

### Continuous Profiler
* [Profiler] Pin libunwind 2420d068 (v1.8.3-custom-3) and test bad frame pointers (#9704)
* [Profiler] Make MustExportAfterStop independent of collector timing (#9705)
* [Profiler] Fix SIGSEGV handler hang on the second NullReferenceException (#9710)

### Debugger
* [Debugger] Clear cached probe data when a probe is removed (#9565)
* [Debugger] Require segment boundaries in line probe exact path match (#9570)
* [Debugger] Fix EverGrowingCollection growth when index is twice the capacity (#9680)
* [Debugger] Publish method metadata entries and probe updates as one reference (#9681)
* [Debugger] Capture fields of non-null nullable structs (#9723)

### Feature Flags and experimentation
* [FFE] Add a flag selection option to the OpenFeature provider (#9642)
* [FFE] Fix holdouts review follow-ups for ExposureHook and deferred exposures (#9644)
* [FFE] Send DD-Service on agentless configuration requests (#9687)

### Serverless
* [Serverless] Add option to strip injected _datadog context from Lambda payloads (#9445)

### Fixes
* [AAS] Split the agent keep-alive loop into one method per step (#9568)

### Miscellaneous
* Use libdatadog API to propage OTel thread context (#9583)
* Close gap in instrumentation between runtime-async and state-machine async (#9706)
* Stop using an `async void` method in a delegate (#9664)
* Add instrumentation manifest pilots for StackExchange.Redis, Npgsql, and ASP.NET Core (#9656)
* Add integration manifests for .NET AWS SDK integrations (#9670)
* Add integration manifests for .NET HTTP, web, logging, and telemetry integrations (#9671)
* Add integration manifests for .NET Test Optimization integrations (#9672)
* Revert "[CI Visibility] Fix coverage rewriter and counter lifetime defects (#9663)" (#9745)
* Reapply "[CI Visibility] Fix coverage rewriter and counter lifetime defects (#9746)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#9676)
* Run `dd-dotnet` smoke tests (#9693)
* [Tests] Mark flaky tests and allow flaky retries for AspNetWebApi snapshots (#9695)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9719)
* ci: update one-pipeline version (#9724)
* Skip .NET 9 for OpenTelemetry.Api 1.21.+ (#9728)
* Enable (and address) bug-risk analyzers (#9729)
* Fix `create_hotfix_branch` workflow (#9731)
* Exclude version.props from triggering a build (#9732)
* [Benchmarks] Mark more flaky benchmarks as flaky (#9734)
* Prevent SQL Server primary key name collisions (#9736)
* Enable (and address) exception and argument validation analyzers (#9737)
* Add serverless-azure-and-gcp as an AgentProcessManager owner (#9738)
* Revert "Skip .NET 9 for OpenTelemetry.Api 1.21.+ (#9728)" (#9742)
* Skip .NET 8 gRPC Logs Export for OpenTelemetry.Api 1.21.0+ (#9743)
* Retry failed git operations (#9744)
* ci: update one-pipeline version (#9756)
* Pin system tests to Ubuntu 24.04 to reduce docker space (#9759)
* ci: update one-pipeline version (#9762)
* Skip the Cosmos emulator's background package update at start (#9764)


[Changes since 3.58.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.58.0...v3.59.0)

## [Release 3.58.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.58.0)

## Summary

- Adds support for .NET 11
- [Tracing] Add support for percent-encode literal % in W3C baggage
- [CI Visibility] Add test automation exclusion attributes
- [AAP] Redact URL attributes
- [Continuous Profiler] Add cpu_arch tag to profiles
- [DBM] Propagate Oracle service hash through the session ACTION
- [FFE] Add split features, exposure verdicts and exposure hooks
- [Serverless] Add Azure FrontDoor support


## Changes

### Tracer
* [Tracer] Send Datadog-External-Env header to the agent (#9452)
* [Tracer] Give a new IIS AppDomain a new runtime ID when its AppDomainID is reused (#9577)
* [Tracer] Percent-encode literal % in W3C baggage (#9587)
* Warm up gzip up at start (#9615)
* [OTel] Remove OTEL_ENABLED and add OTEL_TRACES_EXPORTER in the startup log (#9564)

### CI Visibility
* [SDTEST-4054][SDTEST-4055][SDTEST-4056] Add test automation exclusion attributes (#9578)
* [CI Visibility] Index skippable test parameter matching (#9599)
* [CI Visibility] Align Attempt to Fix with the other tracers (#9619)
* [CI Visibility] Add guard test for netstandard2.0 consumers of Datadog.Trace (#9657)
* [CI Visibility] Fix coverage instrumentation of expression-bodied finalizers (#9661)

### ASM
* [AppSec] Fix WAF and RASP runtime span metrics (#9600)
* [AppSec] Emit API Security missing_route and request schema telemetry (#9605)
* [AAP] Update embedded WAF ruleset to v1.19.0 (#9633)
* [AAP] Fix downstream WAF inputs for API10 rules and redact URL attributes (#9650)
* [IAST] Report the source method of async and iterator state machines in vulnerability locations (#9682)

### Continuous Profiler
* [Profiler] Optimize reference chain traversal (#9345)
* Mark two profiler integration tests as flaky (#9449)
* [Profiler] Add cpu_arch tag on profile (#9585)
* [Profiler] Increase startup timeout in 32 bit to reduce flackiness in CI (#9622)
* [Profiler] Add a profiler log model with readable assertions (#9635)
* [Profiler] Keep loader configuration files in the per-test output directory (#9636)
* [Profiler] Share one multipart request parser across profiler tests (#9637)
* [Profiler] Add an immutable pprof read model for profiler tests (#9638)
* [Profiler] Add typed test application and framework context (#9639)
* [Profiler] Use SkipTestException and Flaky for profiler tests (#9648)
* [Profiler] Bump libunwind to v1.8.3-custom-2 (#9694)

### Debugger
* [Debugger] Mark some guardrail tests as flaky (#9630)

### Serverless
* [Tracer] Fix statemachinename for qualified AWS Step Functions ARNs (#9646)
* [APMSVLS-442] Adding azure frontdoor support (#8861)

### Feature Flags
* [FFE] Add split features, exposure verdicts and a customer exposure hook to OpenFeature metadata (#9592)
* [FFE] Split evaluation counts by EVALUATION features and keep feature value types (#9593)
* [FFE] Send exposures only after the OpenFeature evaluation succeeds (#9591)

### Fixes
* [Tracer] Preserve Cosmos DB spans when metadata access fails after disposal (#9535)
* Fix null ref in IpcTcpProcessMessageIntegration (#9627)
* Handle transient Windows module reads in dd-dotnet (#9640)
* fix(ducktype): Update duck typing so we don't call `IDuckType.Instance` when the `IDuckType` is null (#9668)
* [DBM] Add missing parameter prefixes to stored-procedure EXEC commands (#9688)
* Fix bugs in CallTarget machinery (#9618)
* Add `runtime-async` bug fix + CallTarget integration tests (#9625)

### Miscellaneous
* [DuckTyping] Validate target ToString methods before emitting IL (#9236)
* [OTLP] Default OTLP protocols to http/protobuf (#9506)
* [OTel] Disable OpenTelemetry mode when OTEL_SDK_DISABLED=true (#9514)
* [Configuration] Ignore unsupported OTEL_PROPAGATORS values with a warning (#9515)
* [Configuration] Keep invalid results in composite configuration source (#9522)
* [DBM] Add Oracle stored-procedure service comments (skip .NET Framework) (#9533)
* [OTel] Make semantics mode default OTEL_TRACES_EXPORTER to otlp (#9544)
* [OTLP] Write global tags once as OTLP trace resource attributes (#9596)
* Enable (and address) async + threading analyzers (#9665)
* [DBM] Propagate the Oracle service hash through the session ACTION (#9582)
* [DBM] Don't use single-character strings when building params (#9691)

### Build / Test
* Mark seven flaky integration tests as Flaky (#9621)
* [ai tooling] Load `.claude/skills` in the pi coding agent (#9571)
* [ASM] Mark flaky ASM tests as [Flaky] (#9626)
* [Test Package Versions Bump] Updating package versions (#9398)
* Add Feature Flags section to release notes (#9463)
* Add .NET agent setup evaluation pilot (#9474)
* ci: update one-pipeline version (#9477)
* Explicitly record the `-prerelease` flag in `version.props` (#9569)
* Bump DataDog/commit-headless from 3.4.0 to 3.4.1 in the gh-actions-packages group across 1 directory (#9574)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9576)
* [Build] Bump to libdatadog v2.2.0 (#9579)
* Fix linux release artifact names and versioning for prereleases (#9580)
* Skip arm64 .NET 5 buster-slim smoke tests (#9581)
* Collect more Couchbase logs in CI on failure (#9601)
* Report semantic version instead of 4-part Assembly Version (#9602)
* Allow creating dev/nightly builds (#9603)
* [OTel] Fix semantics mode traces encoding test after http/protobuf default (#9604)
* [Test Package Versions Bump] Updating package versions (#9610)
* Fix Azure Functions Event Grid test flakiness (#9612)
* Optionally remove unused files from `Datadog.Trace.Bundle` NuGet package when user app is published (#9623)
* Move macOS CI runners to macOS 15 (#9624)
* Fix Windows benchmark choosing invalid commits (#9629)
* Update LLM validation platform to v0.1.6 (#9634)
* Enable Meziantou.Analyzer analyzers for all production code (#9641)
* [CI] Install the global.json SDK in the FFE fixtures workflow (#9643)
* [Test Package Versions Bump] Updating package versions (#9647)
* Enable (and address) culture-sensitive analyzers (#9651)
* [Tests] Rebind HttpListener on port conflict in FeatureFlags EVP transport tests (#9652)
* Bump Microsoft.Azure.Functions.Worker from 2.2.0 to 2.52.0 (#9654)
* Bump Microsoft.Azure.Functions.Worker.Sdk from 2.0.5 to 2.1.0 (#9655)
* Mark two RASP telemetry tests as flaky (#9662)
* Run StatsD settings concurrency test without parallel tests (#9666)
* Update to .NET 11 GA (#9677)
* [CI] Add apm-dotnet as co-owner of the telemetry metrics JSON files (#9684)
* Add retries for test-agent startup (#9707)
* Assign ownership of bundle tests (#9713)
* Enable (and address) process analyzers (#9667)


[Changes since 3.57.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.57.0...v3.58.0)

## [Release 3.57.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.57.0)

## Summary

* [Tracer] Event Grid instrumentation (#8920 
* [Test Optimization] Add NUnit 5 support (#9407)
* [Test Optimization] Add dynamic automatic test retries (#9480)
* [Debugger] Fix native stack buffer overflow on large return type signatures (#9388)
* Fix baggage leak between Kafka messages (#9529)
* Fix DynamoDB instrumentation for AWS SDK `4.0.109.3`+ (#9555)

## Changes

### Tracer
* [Tracer] Event Grid instrumentation (#8911)
* Refactor `ApiWebRequest` (#9145)
* [AAS] Recover agent processes after overlapped recycles, and log their lifecycle (#9397)
* [Tracer] Use double precision for trace sampling rates (#9467)
* Use branchless hex encoding in `HexString.ToHexBytes` (#9503)
* [Tracer] Decode percent-encoded OTLP header values (#9516)
* Fix OTLP sampling rule return type (#9561)
* Guard OnActivityWithSourceStopped for null Activity (#9584)

### CI Visibility
* [CI Visibility] Fix message loss and abandoned mutexes in the IPC channel (#9335)
* [Test Optimization] Add NUnit 5 support (#9407)
* [Test Optimization] Add dynamic automatic test retries (#9480)
* [Test Optimization] Report sessions where VSTest ran no tests as skipped (#9486)
* [Test Optimization] [NO TICKET] Send test_level in settings request (#9510)

### ASM
* [IAST] Skip frames without debug info when choosing the vulnerability location (#9332)
* [AppSec] Emit appsec.waf.config_errors telemetry (#9481)

### Continuous Profiler
* [profiler tests] keep profiler mock agent listener alive when test handlers throw and decompress gzipped telemetry (#9367)
* [Profiler] Fix "Delayed start failure creates a logical zombie" issue (#9403)

### Debugger
* [Debugger] DEBUG-4637 Fix DI remote enablement (#9344)
* [Debugger] Fix native stack buffer overflow on large return type signatures (#9388)
* [Debugger] Report telemetry metrics in the debugger namespace (#9423)
* [Debugger] DEBUG-5961 Emit lowercase {redacted} placeholder in expression templates (#9482)
* [Debugger] Support snapshot sampling below 1 per second (#9496)
* [Debugger] Treat StackOverflowException as unsupported for Exception Replay (#9499)
* [Debugger] Add root timestamp to snapshot payloads (#9532)
* [Debugger] Remove probes when Dynamic Instrumentation is disabled remotely (#9560)
* [Debugger] Update safety guide and add redaction guardrails (#9562)
* [Debugger] Add Dynamic Instrumentation rules to `/sdk-review` (#9566)

### Serverless
* [Serverless] Respect DD_TRACE_ENABLED in AWS Lambda integration (#9424)
* [Serverless] Use aca.function.* tag prefix in Azure Container Apps (#9479)

### Fixes
* [Tracer] Fix Azure Service Bus producer/consumer trace disconnect for ServiceBusProcessor (#8867)
* [Feature Flags] Preserve 256 attributes alongside targeting key (#9511)
* Fix baggage leak between Kafka messages (#9529)
* Fix DynamoDB instrumentation for AWS SDK `4.0.109.3`+ (#9555)

### Build / Test
* Update Testcontainers infrastructure (#9066)
* Normalize resource schema URLs in OTLP snapshots added in 1.19.0 (#9298)
* [Tracer] Warm up OpenSSL with SHA-256 instead of MD5 (#9329)
* [Tracing] Test stable Quartz 4 releases (#9385)
* [CI] Bump LLM validation platform to v0.1.5 (#9420)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9459)
* Add ability to skip running Azure DevOps CI (#9473)
* Clarify LLM benchmark criteria (#9484)
* Ensure `alpine.build.dockerfile` can still build (#9502)
* Consolidate versioning approach for the tracer (#9521)
* Stop trusting compromised eMudhra roots in CI and smoke-test images (#9527)
* Stop trusting compromised eMudhra roots in the build-toolchain images (#9528)
* Move AutoInstrumentation.Generator to `tools` folder (#9549)
* Remove unused Python requirements from Windows GitLab image (#9550)
* Fix some `apm-serverless` CODEOWNERS (#9556)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9557)
* Bump the gh-actions-packages group across 2 directories with 3 updates (#9558)
* Remove the phrase skip ci within the square brackets from the PR template (#9588)

### Miscellaneous
* Migrate Couchbase tests to Testcontainers (#9108)
* [Feature Flags] Add privacy-protected flagevaluation EVP events through the Agent (#9351)
* [DBM] Add Oracle stored-procedure service comments (#9415)
* [Tracer] Wake up the trace serialization and DogStatsD threads at shutdown (#9419)
* Make CI curl calls fail on HTTP errors and retry (#9450)
* Add agent skill for introducing lint and static analysis rules (#9464)
* [Feature Flags] Add debug logging for provider onboarding (#9465)
* fix(otel-metrics): export the aggregation temporality stored on MetricPoint (#9468)
* Implement `/sdk-review` lens-based review skill (#9471)
* Seed .NET review rules in `/sdk-review` (#9472)
* fix(otel): treat empty OTEL_* environment variables as unset (#9497)
* [OTLP] Export the tracer's sampling decision in OTLP traces (#9498)
* fix(otel): unify OTLP endpoint and protocol resolution (#9505)
* Revert "[DBM] Add Oracle stored-procedure service comments (#9415)" (#9525)
* [Tracer] Use the Default sampling mechanism in OTLP mode when no rule is configured (#9531)

### Data Streams Monitoring
* [DSM] Fix RabbitMQ time in queue treating AMQP timestamp seconds as milliseconds (#9455)
* [DSM] Fix sync Kinesis GetRecords never recording consume checkpoints (#9456)
* [DSM] Fix node-hash retention and evict idle tag cache entries (#9457)


[Changes since 3.56.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.56.0...v3.57.0)

## [Release 3.56.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.56.0)

## Summary

* [Debugger] Fix native stack buffer overflow on large type signatures (#9377)
* [ASP.NET MVC] Stop child actions from naming the request (#9346)
* [Profiler] Take the heap snapshot memory threshold into account (#9399)

## Changes

### Tracer
* [Debugger] Fix stale local variable names from PDB lookup (#9389)
* [Tracer] Check only new methods in Desktop CLR NGen inliner replays (#9412)
* [Tracer] Restore OTLP adoption markers and fix smoke snapshots (#9363)
* [ASP.NET MVC] Stop child actions from naming the request (#9346)
* feat(telemetry): report Quartz and Azure Service Bus spans (#9183)
* feat(otel): Enable the OTel operator init container build (#9368)
* Expose resolved OpenTelemetry configuration in startup logs (#9376)

### CI Visibility
* [Test Optimization] Fix MSTest 4.4.0 discovery and native retries (#9192)
* [CI] Bump DatadogTestCollector and DatadogTestLogger to 0.0.60 (#9417)

### ASM
* perf(tracer): reduce query-string matching cost (#9374)
* perf(tracer): use lookbehind for JWT prefix in default query-string regex (#9405)
* Attempt to work around runtime flake for ASM (#8884)

### Continuous Profiler
* Mark CheckCpuSamples as Flaky (#9392)
* Mark CheckTimestampAsLabel as Flaky (#9393)
* [Profiler] Take the heap snapshot memory threshold into account (#9399)

### Debugger
* [Debugger] Fix native stack buffer overflow on large type signatures (#9377)

### Serverless
* [Serverless] Remove serverless-azure-and-gcp and serverless-aws from CODEOWNERS (#9354)

### Feature Flags
* [Feature Flags] Add agentless EVP fallback transport (#9235)
* [Feature Flags] experimental synchronous provider APIs (#9334)
* [Feature Flags] Bind discovery results to the Agent endpoint (#9352)
* [Feature Flags] Bound exposure shutdown and own the existing EVP sender (#9353)

### Fixes
* Defer Desktop CLR NGen inliner enumeration to CLR callbacks (#9370)
* fix(otel): emit stable deployment environment in logs (#9371)
* Fix false positives in LLM validation benchmarks (#9357)
* Fix hotfix branch creation from release tags (#9390)
* Fix regex test on .NET 5 (#9391)
* Fix flaky exposure shutdown flush test (#9396)

### Build / Test
* Update to .NET 11 RC2 (#9404)
* [Test Package Versions Bump] Updating package versions (#9290)
* [Remoting] Fix bug when only a single server formatter is registered (#9333)
* Local Agentic Code Review Scripts (#9338)
* Ignore stale legacy benchmark results (#9349)
* Run smoke tests on PRs when the likely have changed (#9365)
* Use base APM SDK capabilities team in CODEOWNERS (#9369)
* Update log4net to 3.5.0 and fix log correlation tests (#9378)
* Attempt to correct `tracer/` CODEOWNERS (#9379)
* test: snapshot mock agent telemetry before casting to avoid race (#9381)
* Removes LLM related skills and settings that are unused or invalid (#9386)
* Make exposure shutdown flush test deterministic (#9401)
* Pin Windows VMs to v1.16.0 to fix .NET 11 RC2 requirements  (#9409)
* [Tracer] Add .NET Framework regression tests for the NGen inliner crash (#9413)
* Run Windows microbenchmarks on processor group zero (#9350)

### Miscellaneous
* ci: update one-pipeline version (#9358)
* ci: update one-pipeline version (#9375)
* ci: update one-pipeline version (#9395)
* ci: update one-pipeline version (#9416)

[Changes since 3.55.2](https://github.com/DataDog/dd-trace-dotnet/compare/v3.55.2...v3.56.0)

## [Release 3.55.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.55.0)

## Summary
* [Tracer] support OTel thread context propagation on Linux (#9147)
* [Tracer] Add Azure Durable Functions tracing (#9217)
* Fix cross-language DSM pathway extraction for AWS messages (#9289)

## Changes

### Tracer
* fix(openfeature): accept empty string as valid targeting key (#8384)
* [Tracer] support OTel thread context propagation on Linux (#9147)
* [Tracer] Add Azure Durable Functions tracing (#9217)
* Copy ASP.NET Core activity tags we haven't set, instead of filtering them (#9297)
* Initial runtime-async support for .NET 11 (#9305)
* Fix various minor issues identified in .NET 11 update (#9280)
* Enforce ot tracestate value limit (#9324)
* feat(otel): Emit OpenTelemetry HTTP semantic conventions on HTTP server spans (ASP.NET) (#9027)
* feat(otel): Support the required startup hook for opentelemetry-operator installation (#9314)
* [Docs] Keep customer data out of pull requests (#9356)

### CI Visibility
* [CI Visibility] Secure reduced tracer home cache (#8804)
* [CI Visibility] Restore request configurations in skippable responses (#9339)

### ASM
* [AppSec] Report the WAF version when the WAF fails to initialize (#9308)
* [AppSec] Disable instrumentation telemetry in managed unit tests (#9309)

### Continuous Profiler
* [Profiler] Log the ARM64 gate reason when the Continuous Profiler is disabled (#9258)

### Debugger
* [Debugger] Disable Exception Replay when FIPS blocks MD5 (#9176)
* [Tracer] Synchronize ReJIT state access (#9254)
* [Tracer] Keep ReJIT requests bound to module generations (#9255)
* [Tracer] Harden ReJIT worker failures (#9256)
* [Debugger] Coordinate snapshot sampling per trace (#9266)
* [Debugger] Emit truncated:true when snapshot strings are clipped (#9272)
* [Debugger] Box value-type keys when indexing IDictionary (#9274)
* [Tracer] Forget processed NGen inliner modules when they unload (#9292)
* [Debugger] Hash Exception Replay exceptions with FNV-1a instead of MD5 (#9328)

### Serverless
* [Serverless] Expand apm-serverless CODEOWNERS coverage (#9326)

### Fixes
* fix(otlp): emit non-overlapping trace metric windows (#9159)
* [FeatureFlags] Return the caller's default value on every provider error (#9299)
* [FeatureFlags] Stop serving flags removed from a modified Remote Configuration file (#9304)

### Miscellaneous
* Use `StringUtil.ToLowerInvariant()`/`StringUtil.ToUpperInvariant()` on .NET Framework (#9180)
* Declare FLAKY_BENCHMARKS_REGEX and document benchmarks CI (#9306)
* ci: update one-pipeline to 1.5.4 (#9312)
* [Propagators] OTLP trace export carries `ot.th/rv`[APMAPI-2170] (#9062)

### Build / Test
* Rework CODEOWNERS tests to try and aim for exclusive ownership (#9155)
* Isolate Git changes in impacted tests (#9195)
* Disable Continuous Profiler in legacy security policy smoke test (#9197)
* [Build] Disable libunwind clone progress output (#9198)
* Produce snupkg for feature flags NuGet package (#9200)
* Add team freeze guard workflow (#9220)
* Prevent duplicate integration test runs and filter overlaps (#9269)
* chore(codeowners): give FFE sole ownership of product paths (#9273)
* [Test Package Versions Bump] Updating package versions (#9275)
* [CI] Bump llm-validation to v0.1.4 (signed image) (#9281)
* Upload microbenchmark results to BP_EXTERNAL_S3_URL (#9282)
* Update retry on infra failures for benchmarks (#9283)
* Change ownership of timeit benchmarks (#9284)
* Fix token timing out (#9293)
* Build updates in preparation for .NET 11 (#9294)
* Update version of ClrMD used by dd-dotnet to support .NET 11 (#9295)
* .NET 11 test/build prerequisites (#9302)
* [Tests] Wait for app-closing telemetry before exiting func (#9315)
* Update to building with .NET 11 RC1 (#9317)
* Remove ASP.NET Core modules from classic IIS test configurations (#9318)
* Isolate impacted-test Git caches (#9319)
* Isolate mocked CI-provider tests (#9320)
* Re-enable .NET 11 benchmarks (#9321)
* Extend Azure artifact polling timeout (#9330)
* Explicitly forward BP_EXTERNAL_S3_URL on benchmark triggers (#9337)
* Bump the gh-actions-packages group across 2 directories with 7 updates (#9348)

### Data Streams Monitoring
* Fix cross-language DSM pathway extraction for AWS messages (#9289)


[Changes since 3.54.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.54.0...v3.55.0)

## [Release 3.54.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.54.0)

## Summary

* [Propagators] Add OpenTelemetry consistent probability sampling (#9178)
* [CI Visibility] Add support for MSTest 4.4.0 (#9189)
* [CI Visibility] Add xUnit v4 support (#9162)

## Changes

### Tracer
* [DuckTyping] Generate proxies in target AssemblyLoadContext (#9167)
* [DuckTyping] Prevent memory corruption for by-ref value types (#9221)
* [DuckTyping] Reject incompatible open generic method signatures (#9226)
* [DuckTyping] Work around concurrent ExceptionDispatchInfo runtime crash (#9209)
* [FeatureFlags] Remove the manual (non-OpenFeature) Feature Flags API (#9260)
* [tracer] Fix heap corruption (#9199)
* [Propagators] Add OpenTelemetry consistent probability sampling (#9178)
* [ASP.NET MVC] Handle malformed request URLs when creating scopes (#9212)
* Support stable OTel deployment environment attribute (#9150)
* feat(feature-flags): wire source-agnostic activation and OpenFeature InitializeAsync (#9044)
* [FeatureFlags] Replay the configuration handler on registration and bump the OpenFeature package (#9264)

### CI Visibility
* [CI Visibility] Add xUnit v4 support (#9162)
* [CI Visibility] Fix TIA missing line coverage response field (#9165)
* [CI Visibility] Add support for MSTest 4.4.0 (#9189)
* [CI Visibility] Preserve oversized test parameters for ITR (#9214)
* [CI Visibility] Fix quarantine with automatic retries across test frameworks (#9229)
* [CI Visibility] Stabilize test session working directory fingerprint (#9243)
* [CI Visibility] Fix custom MSTest attribute skipping across MSTest 2-4 (#9271)

### ASM
* [AppSec] Send the real response status to the WAF and stop resending the request addresses (#9082)
* [AppSec] Emit rasp.error and rasp.rule.skipped telemetry (#9090)
* [IAST] Guard stack walks against stack exhaustion (#9227)

### Continuous Profiler
* [Profiler] Fix `Unknown-Method` bug (Arm64 only) (#9232)
* [Profiler] Fix `Unknown-Method` part2 (#9244)

### Debugger
* Support GitHub/GitLab/Azure DevOps/Bitbucket Server SourceLink variants (#8505)
* [Debugger] Skip nested byref-like locals after type-forward resolution (#9205)
* [Debugger] Fail closed when async Exception Replay cannot clone SetException args (#9225)
* [Debugger] Guard async catch-entry instrumentation (#9242)

### Serverless
* [Serverless] Bump Datadog.Serverless.Compat to 1.9.0 (#9248)

### Data Streams Monitoring
* Add additional guards to Kafka cluster ID discovery (#9261)

### Build / Test
* Drop V1 schema rows in pairwise mode (#8536)
* Add `[Trait("Area", "CiVisibility")]` to CI Vis tests, and run in dedicated jobs only when required (#9169)
* Fix RunNativeLoaderTestsWindows artifact name (#9170)
* Split ARM64 integration tests by area (#9172)
* [Test Package Versions Bump] Updating package versions (#9187)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9188)
* Build managed samples as AnyCPU (#9193)
* Ensure we push the correct symbol packages as part of a release (#9196)
* [CI] Skip Aerospike tests on transient Docker failures (#9202)
* Allow choosing which system test branch to run (#9208)
* [Test Package Versions Bump] Updating package versions (#9216)
* Remove deleted projects from OSX and Security solution filters (#9218)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9224)
* [CI] bump llm-validation-platform to v0.1.3 (#9230)
* [CI] Bump LLM validation platform to v0.1.2 (#9177)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9241)
* Skip ExceptionReplayRewrite_DoesNotThrowInvalidProgramException (#9251)
* Stop hardcoding the sample version in XUnit V3_X4 tests (#9259)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9263)
* ci: update one-pipeline to 1.5.1 (#9257)
* ci: update one-pipeline to 1.5.3 (#9268)

### Miscellaneous
* Add non-allocating `ToLowerInvariant()` / `ToUpperInvariant()` for .NET Framework (#9173)
* [Native] Downgrade high-frequency ReJIT logs to debug (#9215)

[Changes since 3.53.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.53.0...v3.54.0)

## [Release 3.53.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.53.0)

## Summary

* [Tracing] Improve memory_load metric in .NET 10
* [Tracing] Reduce buffer contention when writing spans
* [CI Visibility] Improve CODEOWNERS parsing
* [Continuous Profiling] Bug fixes and performance improvements
* [Feature Flagging] Send split serial ids on exposure events 

## Changes

### Tracer
* Avoid unobserved tasks for synchronous delegate exceptions (#9071)
* Reduce locking in `AgentWriter` to avoid contention (#9107)
* Expose the `TrailerSize` of an `ISpanBufferSerializer` (#9115)
* Fix lock-contention causing trace to be "stranded" (#9120)
* Improve `GcMemoryLoadCalculator` by using `GC.GetConfigurationVariables()` where possible (#9146)


### CI Visibility
* [CI Visibility] Refactor CODEOWNERS parsing and source ownership resolution (#9099)
* [CI Visibility] Fix coverage rewrites with shared framework dependencies (#9102)
* [CI Visibility] Keep CODEOWNERS matches inside repository (#9127)
* [CI Visibility] Stabilize CODEOWNERS concurrency test (#9143)
* [CI Visibility] Resolve CODEOWNERS from matching local checkout (#9148)

### Continuous Profiler
* [Profiler] ManagedCodeCache updates synchronously (#8840)
* [Profiler] Fix flaky tests caused by failing`timer_create` (#8988)
* [Profiler] Fix start/stop crash at shutdown (#9037)
* [Profiler] Fix crashes at shutdown (#9050)
* [Profiler] Measure and reduce GC profiling impact (#9119)
* [Profiler] Fix flacky tests (#9126)
* [Profiler] Fix bug in FrameStore (#9140)

### Feature Flags and Experimentation
* [Feature Flags] Send the split serial id on exposure events (#9088)
* feat(feature-flags): add agentless configuration keys, settings, and endpoint derivation (#9040)
* feat(feature-flags): add UFC parser and agentless HTTP poller (#9042)
* feat(openfeature): support arbitrary semver parts (#9122)

### Build / Test
* Migrate remaining integration tests to CombinatorialOrPairwiseData (#8528)
* Move secrets to be protected environment secrets (#8865)
* Try to make it so that CODEOWNERs triggers tests (#9092)
* Split system-test docker image creation to work in both protected and unprotected environments (#9094)
* [Test Package Versions Bump] Updating package versions (#9100)
* Consolidate and fix bugs in GitLab "download from Azure" scripts (#9103)
* Don't need to download and sign when pushing a tag (#9105)
* Mark DSM TransportsWorkCorrectly as flaky (#9116)
* Mark DSM ContextPropagation as flaky (#9117)
* [Test Package Versions Bump] Updating package versions (#9124)
* Bump test logger to latest (to try to fix codeowners) (#9128)
* Add `new Random()` to the banned API list, to discourage using those APIs (#9129)
* Add SDK capabilities and LP as owners in addition to tracing-dotnet (#9130)
* Bump SLO for throughput tests (#9131)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9134)
* Add many timeouts and retries to build stages in Azure DevOps (#9141)
* Move CI uploads to new subscription (#9142)
* Refine listed non-IDM tests to single owner (#9149)
* [CI Visibility] Bump Datadog test packages to 0.0.59 (#9151)
* [Test Package Versions Bump] Updating package versions (#9152)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9153)
* Increase profiler integration test timeout (#9158)
* Bump the gh-actions-packages group across 2 directories with 4 updates (#9161)
* [Test Package Versions Bump] Updating package versions (#9163)
* Don't run high-concurrency tests in parallel with other tests (#9166)
* Fix release creation (#9190)
* Fix broken unit tests in `GcMemoryLoadCalculatorTests` (#9101)

### Miscellaneous
* [Propagators] Add OpenTelemetry consistent probability sampling (#8983)
* Revert "[Propagators] Add OpenTelemetry consistent probability sampling" (#9171)
* feat(otel): Emit OpenTelemetry HTTP semantic conventions on HTTP server spans (ASP.NET Core) (#8995)
* [Propagators] Generalize tracestate parsing (#9000)
* Remove exception throwing from `CanCreate()` paths in DuckTyping (#9005)
* Revert "[Propagators] Add OpenTelemetry consistent probability sampling" (#9171)

[Changes since 3.52.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.52.0...v3.53.0)

## [Release 3.52.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.52.0)

## Summary

* [Tracing] Reduce dropped traces during forced flush
* [Tracing] Improve runtime metrics memory_load calculation
* [ASM[ Various bug fixes and improvements
* [Code Origins] Add code-origin support for ASP.NET
* [Dynamic Instrumentation] Add time budgets for probe expression evaluation

## Changes

### Tracer
* Change `AgentWriter` to only flush from a single task (#9007)
* `AgentWriter` cleanup (#9010)
* `AgentWriter` testing cleanup (#9011)
* Fix minor `AgentWriter` bugs (#9013)
* Ensure `AgentWriter` serialization always happens on the same thread (#9014)
* Avoid flinalizer crash on .NET Framework with `FreeConsole`/`AllocConsole`/`AttachConsole` (#9079)
* Partially fix runtime metrics memory_load calculation (#9095)

### ASM
* [AAP] Open module metadata for writing only when we rewrite the module (#8991)
* [AppSec] Free the WAF diagnostics of every config applied to the builder (#9056)
* [AppSec] Dispose the WAF context when a non-web local root span closes (#9057)
* [AppSec] Emit appsec.waf.error telemetry (#9075)
* [IAST] Fix entry loss in DefaultTaintedMap under concurrency (#9041)

### Continuous Profiler
* [Profiler] Improve reference chain  (#8966)
* [Profiler] Fix flakiness due to Libraries Info Cache (#8997)

### Debugger
* [Code Origin] Add code-origin support for ASP.NET MVC4/5 and Web API2 (#8739)
* [Debugger] Bound Dynamic Instrumentation probe expression evaluation with a time budget (#8806)
* [Debugger] Add guardrail telemetry metrics (#8998)
* [Debugger] Stabilize ClrMD heap assertions (#8999)
* [Debugger] Harden ClrMD memory assertions (#9035)
* [Dynamic Instrumentation] DEBUG-4669 change default string length limit from 1000 to 255 (#9065)
* [Debugger] Record Dynamic Instrumentation guardrail metrics (#9070)

### Serverless
* [Serverless] Bump Datadog.Serverless.Compat to 1.8.0 (#9034)


### Miscellaneous
* feat(otel): Emit OpenTelemetry HTTP semantic convention on HTTP client spans (#8975)
* [Configuration] Enforce sensitive configuration redaction at compile time (#8976)
* Fix OTLP trace metrics attribute gaps in span stats serializer (#8992)
* Update libdatadog-dotnet to 2.1.1 (#9091)

### Build / Test
* test(ffe): use canonical FFE fixtures (#8616)
* Add the LLM Validation gate for AGENTS.md + the libdatadog-bump skill (#8845)
* Add `environment` to subject in chainguard policies (#8866)
* [Tracer] Fix integration test span wait thresholds (#8970)
* Fix flake in RabbitMQ DSM snapshots across bucket boundaries (#8972)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8990)
* chore(feature-flags): expand CODEOWNERS coverage (#8994)
* Disable default launchSettings.json generation for the Fleet Installer integration tests (#9004)
* Fix SnapshotSlicerTests verify prefix (#9009)
* [Test Package Versions Bump] Updating package versions (#9018)
* Fix typo: IncludeAllTestFrameworks in hotfix branches (#9019)
* Fix native validation (#9020)
* ci: update one-pipeline to 1.3.0 (#9025)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9036)
* [Test Package Versions Bump] Updating package versions (#9043)
* ci: update one-pipeline to 1.3.1 (#9047)
* Pin LLM validation gate to v0.1.1 (#9048)
* Update CODEOWNERS for integration tests ownership (#9049)
* Fix flake in `AgentWriterTests` (#9052)
* Fix flaky grpc tests (#9058)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9061)
* Bump testing of Microsoft.Data.SQLite (#9063)
* Fix flaky WhenSupported_WritesAStatsPointAfterDelay test (#9074)
* [Test Package Versions Bump] Updating package versions (#9076)
* Fix IisCheckTests concurrency (#9077)
* [Tests] Retry non-application dotnet commands after SIGSEGV (#9080)
* LLM validation platform moved to ddoghq (#9081)
* Sign .nupkg contents (exe, dll etc, not package itself) (#9083)
* Remove * CODEOWNERS and fixup a few stale rules (#9084)
* [Smoke Test Docker Image Bump] Updating docker image tags (#9085)
* ci: update one-pipeline to 1.4.0 (#9087)
* Change /tracer/ to be unrooted tracer/ in CODEOWNERS (#9089)

[Changes since 3.51.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.51.1...v3.52.0)

## [Release 3.51.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.51.0)

## Summary

* [Tracer] Add support for Ocelot 25.x.x (#8984)
* [Tracer] Add support for MySql.Data 26.x.x (#8985)
* [Feature Flagging] APM feature-flag span enrichment (#8795)
* [CI Visibility] Support MSTest 4.3.3 (#8979)
* [CI Visibility] Implement bounded-memory global coverage implementation (#8926)
* [AAP] Collect DataContract JSON response body schemas (#8706)

## Changes

### Tracer
* [Tracer] Distinguish trace buffer drop reasons (#8931)
* [Tracer] Update the TagsList infrastructure to store `int` properties on ITags implementations (#8941)
* [OTLP] Exclude non-top-level, non-measured spans from OTLP trace metrics (#8947)
* [Tracer] Update the TagsList infrastructure to allow a secondary OtelName (#8971)
* [FFE] FFE APM feature-flag span enrichment (#8795)
* [Tracer] Distinguish full and locked trace buffers (#8980)
* [Tracer] Add support for Ocelot 25.x.x (#8984)
* [OTLP Logs] Fix ArgumentOutOfRangeException serializing large log batches (pooled buffers) (#8862)
* [Tracer] Add support for MySql.Data 26.x.x (#8985)

### CI Visibility
* [CI Visibility] Bound global coverage memory (#8926)
* [CI Visibility] Add Buildkite pipeline display name tag (#8956)
* [CI Visibility] Support MSTest 4.3.3 (#8979)

### ASM
* [AAP] Collect DataContract JSON response body schemas (#8706)
* [AAP] Handle duplicate keys in ASM `DecodeMap` (#8951)
* [AAP] Cap recursion depth in ObjectExtractor's list/dictionary paths (#8958)
* [AAP] Migrate libddwaf to 2.0.1 (#8959)
* [AppSec] Don't hold on to a recycled HttpContext (#8989)
* [IAST] Add Class field to vulnerability Location and repurpose Path to source file (#8930)

### Continuous Profiler
* [Profiler] Add Reader/Writer Spinning mutex (#8904)
* [Profiler] Cleanup generic method frame encoding and namespaceless types (#8961)

### Fixes
* fix(otlp): Emit a StatusCode.Error on OTLP spans when DD Span.Error field is set (#8954)
* Fix broken IAST instrumentation of MySql.Data and Oracle (#8987)

### Miscellaneous
* Bump DatadogTestCollector and DatadogTestLogger to 0.0.55 (#8949)
* ci: update one-pipeline to 1.1.0 (#8909)
* feat(otel): Update HTTP span error handling when OTel Semantics mode Is enabled (#8940)
* Exclude zero-version assemblies from dependency collection (#8965)
* Bump the statsd default packet size (#8967)
* Bump libdatadog to 2.1.0 (v38.0.0) (#8968)

### Build / Test
* Reduce verbosity of execution benchmark results comment (#8868)
* [Test Package Versions Bump] Updating package versions (#8876)
* [Tracing] Fix Hangfire baggage accumulation (#8900)
* [CI] Speed up GitLab Windows build with parallel C++ compilation (#8925)
* Mark Debugger MethodProbeTest_NamedPipes as Flaky (#8929)
* [Smoke Tests] Collect crash dumps from Windows containers (#8937)
* Attempt to delete Kinesis stream before running tests (#8939)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8942)
* Clean external warnings native (#8948)
* [Tracer] Avoid Microsoft.Data.SqlClient transport flakes (#8950)
* Make sure we pin the `dd-apm-test-agent` smoke test image (#8952)
* [Test Package Versions Bump] Updating package versions (#8955)
* Try to fix unit tests touching `[TracerRestorer]` (#8957)
* Pre-install and initialize vcpkg in Windows GitLab (#8962)
* Make bots sign their commits (#8963)
* [Tracer] Fix Cosmos VNext query test flakiness (#8969)
* Bump the gh-actions-packages group across 3 directories with 11 updates (#8977)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8978)
* Fix support for building StackExchange Redis sample in latest package version (#8982)
* [Test Package Versions Bump] Updating package versions (#8996)

### Data Streams Monitoring
* Fix dsm throughput tests (#8981)


[Changes since 3.50.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.50.0...v3.51.0)

## [Release 3.50.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.50.0)

## Summary

- [Tracing] Add support for Serilog 4.4.0
- [Test Optimization] Add support for MSTest 4.3.0
- [ASM] Handle billing issues for standonly mode
- [Dynamic Instrumentation] Redact sensitive values in expression dumps

## Changes

### Tracer
* [OTLP] Removing the path with OtelTracesSpanMetricsEnabled (#8921)
* Add support for Serilog 4.4.0 (#8917)

### CI Visibility
* fix(mstest): support ExecuteTestAsync in 4.3 (#8934)

### ASM
* [ASM] Set _dd.apm.enabled:0 on all spans (#8923)
* [IAST] Exclude FSharp.* assemblies from dataflow (#8905)
* [AppSec] Report agentic onboarding marker in configuration telemetry (RFC-1113) (#8920)

### Continuous Profiler
* [Profiler] Fix possible namepipe-related issues (#8821)

### Debugger
* [Debugger] Redact sensitive values in expression dumps (#8879)

### Build / Test
* Move TestOptimizationFeatureTests to TracerInstanceTestCollection (#8880)
* [Debugger] Deflake instanceof assembly lookup tests (#8885)
* chore(benchmarks): migrate benchmarking base image to :newest tag (#8924)
* Mark CheckProfilesSentThroughNamedPipe Flaky (#8932)
* Forward BP_EXTERNAL_S3_URL through benchmark CI triggers (#8882)
* make sure parent env variables are not polluting the test env (#8883)
* Attempt to fix more flake in System.Data.SqlClient (#8899)
* Forward BP_EXTERNAL_S3_URL explicitly on benchmark triggers (#8908)
* clean env variables in the correct place (#8918)
* [Tests] Skip MySQL and Npgsql tests on database timeouts (#8922)
* Exclude EndServerAsyncAdd from WCF legacy snapshots (#8927)
* Fix Azure Service Bus sample restore (#8933)


[Changes since 3.49.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.49.0...v3.50.0)

## [Release 3.49.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.49.0)

## Summary

* [OTLP] Add trace metrics via OTLP span metrics export (#8826)
* Implement span-derived primary tags (AKA Additional tags) on Client-Side-Stats computation (#8766)
* Implement support for `DD_TAGS` in Client-Side stats (#8823)
* Add EventBridge DSM producer injection (#8639)

## Changes

### Tracer
* Refactor GraphQL error response building and add pre-emptive truncation (#8647)
* Implement span-derived primary tags (AKA Additional tags) on Client-Side-Stats computation (#8766)
* Minor and performance updates for client-side-stats (#8822)
* Implement support for `DD_TAGS` in Client-Side stats (#8823)
* Apply cardinality limits to Client-Side stats implementation (#8824)
* [OTLP] Add trace metrics via OTLP span metrics export (#8826)
* Optimise OTEL metrics collection to reduce allocations (#8834)
* Update `TruncateUTF8` to never split a code point and improve perf (#8836)
* [Debugger] Log over-length identifier redaction at Warning instead of Error (#8853)
* Attempt to prevent crash on module unload (#8854)

### ASM
* [AAP] Add response headers even if no appsec event is present (#8784)
* [Appsec] Add comments and refs to help out codex reviews when libddwaf is involved (#8831)
* [BUG] Fix query obfuscation culture invariant (#8850)

### Continuous Profiler
* [Profiler] Fix live objects age (#8842)
* Avoid excessive BuggyBits exceptions in endpoint tests (#8881)

### Debugger
* [Debugger] Define debugger safety guidance (#8817)
* [Debugger] Prevent expression member access from invoking getters (#8878)

### Fixes
* Remove config_norm_rules.json tests (#8844)

### Miscellaneous
*  Add dd-autoinstrumentation CLI with LLM-native structured output (#8313)
* [Tests] Add Azure Functions Trigger tests for messaging SDKs (#8698)
* Bump libdatadog to 2.0.0 (~v36.0.0) (#8827)
* Add bounded cardinality limits for OTEL metrics collection (#8846)
* update AAS setup guide (#8848)

### Data Streams Monitoring
* Add EventBridge DSM producer injection (#8639)

### Build / Test
* [Test] Handle dotnet/runtime#127957 BadImageFormatException fingerprint (#8729)
* [CI] Add commit-only fallback when resolving serverless/single-step Azure build artifacts (#8782)
* Flag new major versions of NuGets we don't support (#8800)
* [Test Package Versions Bump] Updating package versions (#8837)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8838)
* Remove legacy create_draft_release workflow (#8839)
* Bump the gh-actions-packages group across 2 directories with 6 updates (#8851)
* Update CI VMs to use latest images (#8852)
* Remove unused kafka services from docker-compose.ym (#8855)
* [Test Package Versions Bump] Updating package versions (#8857)
* Move webhook url to protected environment (#8863)
* [Test Package Versions Bump] Updating package versions (#8864)
* Update `CODEOWNERS` to remove IDM from DSM and expand DSM ownership (#8870)
* Fix ADO.NET dropped trace test flakes (#8871)
* Make transaction early-flush writer test deterministic (#8872)
* [Tests] Handle UTF-16 output from ProcDump v12.01 (#8890)


[Changes since 3.48.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.48.0...v3.49.0)

## [Release 3.48.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.48.0)

## Summary

* [Tracing] Add support for IBMMQ 10.x.x
* [Client side stats] Fix incorrect statistic generation introduced in 3.43.0

## Changes

### Tracer
* Add support for IBM MQ 10.x.x (#8835)
* Fix ObjectDisposedException race in DataStreamsWriter disposal (#8758)

### CI Visibility
* [CI Visibility] Avoid oversized coverage IPC messages (#8832)

### Debugger
* [Debugger] Guard static member capture (#8814)
* [Debugger] Avoid resolving call tokens in exception replay IL scan (#8815)

### Fixes
* Remove sampling-based weighting in Client Side Stats (#8828)

### Build / Test
* Update to use dd-sts instead of long-lived credentials (#8809)
* [Test Package Versions Bump] Updating package versions (#8810)
* Fix GitHub Actions bugs and update documentation (#8812)
* [CI] Add net10.0 to AWS Lambda test runtimes (#8819)

[Changes since 3.47.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.47.0...v3.48.0)

## [Release 3.47.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.47.0)

## Summary

- Add support for HotChocolate v16.x (#8802)
- Add support for StackExchange.Redis v3.x (#8808)
- Add support for Amazon.Lambda.RuntimeSupport v2.x (#8797)
## Changes

### Tracer
* [DBM] Skip telemetry for DBM errors (#8679)
* Trim experimental features flags (#8789)
* Add support for `HotChocolate` v16.x (#8802)
* Add support for StackExchange.Redis 3.x (#8808)

### CI Visibility
* [CI Visibility] Implement ITR code coverage backfill (#8626)

### Continuous Profiler
* [Profiler] Generate reference chain (#8225)
* [Profiler] Add support for SMB/CIFS (#8769)
* Fix flake in profiling demo app (#8793)
* [Profiler] Try fixing flakiness (#8813)

### Debugger
* [Debugger] Bound root filter capture expressions (#8780)
* [Debugger] Resolve instanceof types at runtime (#8785)
* [Debugger] Avoid instantiating state machine attributes (#8816)

### Serverless
* feat: add support for latest Amazon.Lambda.RuntimeSupport package (#8797)

### Build / Test
* Use libdatadog for dotnet (#8186)
* [Test Package Versions Bump] Updating package versions (#8786)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8788)
* Add `StartDependencies.Profiler` to docker-compose.yml (#8792)
* [TESTS] Fix monitoring home calculation fallback for tests (#8798)
* Update DatadogTestLogger package versions to 0.0.54 (#8799)
* Fix `RunInstrumentationGenerator` (#8801)
* Fix local MSBuild issue with `CompileSamples` (#8807)

### Miscellaneous
* [Config] Register all native configuration variables (3/3) (#8733)


[Changes since 3.46.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.46.0...v3.47.0)

## [Release 3.46.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.46.0)

## Summary

* [Profiler] Improve native unwinding performance and memory consumption on ARM64
* [Dynamic Instrumentation] Various performance improvements and bug fixes
* [Tracing] Fix OTLP traces being submitted to the wrong endpoint when an APM UDS socket is set
* Performance improvements and bug fixes.

## Changes

### Tracer
* Set `TokenImpersonationLevel.Anonymous` in `NamedPipeClient` (#8676)
* Remove libdatadog-based trace exporter (#8703)
* Use `TaskScheduler.Default` when calling `Task.Factory.StartNew` (#8779)

### Continuous Profiler
* [Profiler] Try fixing crashes in etw events based profiler (#8673)
* [crashtracker] Libdatadog provides OS info (#8678)
* [Profiler] Improve native unwinding performance on arm64 (#8689)
* [Profiler] Fix coding issue (#8721)
* [Profiler] Investigating `timer_create` failure on arm64/alpine (#8744)
* [Profiler] fix flacky tests (#8745)
* [Profiler] Measure LibrariesInfoCache performance (#8757)
* Flaky test fixing (#8760)
* [Profiler] Improve memory consumption `LibrariesInfoCache` (#8777)

### CI Visibility
* [CI Visibility] Fix Meta value length. (#8749)

### Debugger
* [Debugger] Add memory pressure monitoring telemetry for Dynamic Instrumentation (observe-only) (#7834)
* [Dynamic Instrumentation] Rate limit condition evaluation error snapshots (#8725)
* [Dynamic Instrumentation] Omit capture data for condition evaluation errors (#8728)
* [Debugger] Fix probe file test waits (#8740)
* [Debugger] Improve no capture reason in collection serializer (#8746)
* [Debugger] Fix safe ToString handling for debugger collections (#8747)
* [Debugger] Improve debugger collection serialization (#8753)
* [Debugger] Avoid noisy async state machine metadata warnings (#8761)
* [Debugger] Redact dictionary values by sensitive keys (#8768)
* [Debugger] Minor Dynamic Instrumentation cleanups (#8770)
* [Debugger] Avoid evaluating expressionless snapshot probes (#8771)
* [Debugger] Avoid spurious timeout on empty collection serialization (#8741)

### Fixes
* fix(otel): Submit OTLP traces to correct endpoint when APM UDS socket is set (#8668)
* [Native] Make GetTypeInfo Iterative to Prevent Native Stack Exhaustion (#8708)
* fix(dsm): use TaskScheduler.Default for ProcessQueueLoop to avoid deadlock (#8767)

### Build / Test
* Update vendored OpenTelemetry.Exporter.OpenTelemetryProtocol (#8655)
* Handle dotnet/runtime#127957 in integration tests (#8665)
* Update more things to use artifacts output (#8680)
* Update launchSettings.json files: monitoring-home path (#8681)
* [Test Package Versions Bump] Updating package versions (#8715)
* [CI] Point serverless-tools trigger at `main` to fix monitoring-home path (#8726)
* Bump the gh-actions-packages group across 2 directories with 6 updates (#8734)
* Capture smoke tests container after error (#8748)
* No Clean before GeneratePackageVersions (#8752)
* [CI] Retry docker pull of ddapm-test-agent image on transient failure (#8755)
* [Test Package Versions Bump] Updating package versions (#8764)
* [Test Package Versions Bump] Updating package versions (#8772)
* Remove debugging blocks leaking environment variables in tests (#8781)
* [Tests] Stabilize memory pressure monitor race tests (#8751)

### Miscellaneous
* [Crashtracker] Do not redact frames in crashtracker (#8675)
* [crashtracker] Remove Telemetry check (#8677)
* Update `DirectSubmissionLogSink` tests to be less flaky (#8714)
* Update `OtlpSubmissionLogSink` tests to be less flaky (#8718)
* [Config] Add scope field to all existing registry entries (1/3) (#8731)
* [Config] Add scope field infrastructure to configuration registry (2/3) (#8732)
* fix link to file in autoinstrumentation doc (#8738)
* Exclude InMemoryAssembly from dependency collection (#8759)
* [Stats] Fix partial_version exclusion: use >= 0 instead of > 0 (#8776)


[Changes since 3.45.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.45.0...v3.46.0)

## [Release 3.45.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.45.0)

## Summary

* [Tracing] Add experimental http/protobuf support for OTLP traces export (#8645)
* [AppSec] APPSEC-65483 Collect Datadog security-testing headers on entry spans (#8682)
* [Code Origin] DEBUG-4174 - Make Code Origin on by default (#8272)

## Changes

### Tracer
* [Tracing] Add experimental http/protobuf support for OTLP traces export (#8645)
* Handle invalid timestamps in Kafka consume integration (#8653)
* [Tracer] Tolerate clock skew when reparenting Activities to active Span (#8674)
* [Opentelemetry] Prevent OTLP array attribute stack overflow on cyclic/deep arrays (#8707)

### CI Visibility
* [CI Visibility] propagate tests skipping enabled tag (#8582)
* Fix race condition in IpcTests (#8657)
* [CI Visibility] Fix coverage resolver assembly file locks (#8666)

### ASM
* Fix ASM accessing `HttpRequest.Headers` on .NET Framework without guarding (#8611)
* Fix WAF Encoder child miscount bug (#8617)
* Refactor remote config for ASM to fix missing config (#8630)
* Fix off-by-one error in ASM Encoder (#8637)
* [AppSec] APPSEC-65483 Collect Datadog security-testing headers on entry spans (#8682)

### Continuous Profiler
* [Profiler] Fix flacky tests possibly due to network errors (#8574)
* Load native loader in profiler via absolute path on Windows (#8646)
* [Profiler] Add Flaky attribute (#8648)
* [Profiler] Stop unwinding when unsafe (#8671)
* [Profiler] Add more context to timer_create call failure (#8686)

### Debugger
* [SymDB] Increase SymDB upload batch default to 1MB (#8193)
* [Code Origin] DEBUG-4174 - Make Code Origin on by default (#8272)
* [Debugger] Add global rate limiter (#8480)
* [Dynamic Instrumentation] DEBUG-5101 line probe two segment fallback (#8543)
* [Debugger] Report retryable line probe resolution errors (#8603)
* fix(debugger): apply redaction to dictionary iterator key/value (#8641)
* [Debugger] Preserve EMITTING diagnostics across probe change (#8654)
* [SymDB] Stream SymDB payload (#8691)

### Serverless
* [Serverless] Bump Datadog.Serverless.Compat to 1.6.0 (#8660)
* Prevent invalid JSON in AWS Lambda payloads (#8662)
* [Serverless] Bump Datadog.Serverless.Compat to 1.7.0 (#8692)

### Build / Test
* Refactor `DiscoveryService` polling loop to allow less-flaky testing (#8601)
* Introduce `Datadog.Trace.Build.g.sln` to reduce size of artifacts copied between stages (#8610)
* Tag gitlab include refs as migration touchpoints (#8624)
* Fix kafka flakiness (#8629)
* Use `ArtifactsOutput` in more places in the tracer build (#8636)
* Serialize RuntimeIdTests and HttpHeaderHelperTests to remove telemetry header flake (#8638)
* [Test Package Versions Bump] Updating package versions (#8649)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8650)
* Add some more owners to the nullability file (#8656)
* [Code Origin] Fix smoke test path mismatches on macOS and Windows IIS (#8659)
* [Test Package Versions Bump] Updating package versions (#8661)
* Allocate 2 CPUs per microbenchmark item (#8663)
* Exclude OpenTelemetry.Api from baseline files in PR comment (#8664)
* [Test Package Versions Bump] Updating package versions (#8683)
* [Build] Retry git clone in exploration tests setup (#8685)
* Increase integration_tests_linux Test job timeout to 90 minutes (#8699)
* [Test Package Versions Bump] Updating package versions (#8700)
* use https to download authanywhere binary (#8704)

### Miscellaneous
* Ensure we wrap the process path in quotes before running it (#8613)
* chore(ci) update one-pipeline (#8687)
* Tweak `BatchingSink` to remove flake (#8696)
* [DBM] Add dynamic_service propagation mode (#8701)

### Data Streams Monitoring
* [DSM] Guard against future timestamps when extracting pathway context (#8672)


[Changes since 3.44.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.44.0...v3.45.0)

## [Release 3.44.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.44.0)

## Summary

* [Continuous Profiler] Add experimental support for Linux ARM64
* [AAP] Fix body analysis on downstream requests causing stream-closed issues
* [Serverless] Add support for running multiple Azure Functions in the same Windows hosting plan
* [Data Streams Monitoring] Add produce-side checkpoints for Azure Service Bus
* [FFE] Update minimum required version of OpenFeature for Datadog.FeatureFlags.OpenFeature
* [Dynamic Instrumentation] Many fixes and performance improvements

## Changes

### Tracer
* Fix metrics for baggage extract (#8561)
* Skip sending errors to instrumentation telemetry for performance counter initialization (#8598)
* Add handling of `OutOfMemoryException` to runtime metrics polyfill (#8609)
* Switch `Activity` handling to use `WeakReference<T>` (#8549)
* Add a fixed cutoff for the activity handler reconcilliation loop for OTel (#8576)

### CI Visibility
* Add Jenkins custom parent ID bypass (#8608)

### ASM
* Fix IAST strings deferred enumerable (#8556)
* [AAP] Trace tagging rules (#8581)


### Continuous Profiler
* [Profiler] Add support for ARM64 (#8338)
* [Profiler] Ensure valid json format for information json (#8578)
* [Profiler] Add guard-rails when creating a profile (#8579)

### Debugger
* [SymDB] Defer SymDB startup work (#8548)
* Reapply "[SymDB] DEBUG-5086 SymDB upload enable when DI is disabled" (#8565)
* [Dynamic Instrumentation] Skip arg/local when byref-like check fails (#8566)
* [Debugger] Harden SnapshotPruner fallback handling (#8567)
* [Debugger] Treat Nullable<T> as safe for snapshot ToString (#8568)
* [Debugger] Handle open generic types in probe expressions (#8569)
* [Debugger] Reuse singleton no-op symbol uploader (#8570)
* [Debugger Tests] Surface sample exit diagnostics during /stop cleanup (#8571)
* [Debugger] Fix flaky DI probe file test (#8575)
* [Debugger] Fix ConcurrentAdaptiveCache.GetOrAdd race that returned stale value (#8584)
* Remove allocation and delay in startup due to JSON parsing in Symbol uploader (#8589)
* Debugger: add upload metadata fields to SymDB upload event message (#8590)
* [Debugger] Reduce noisy Info logs to debug in native code (#8618)
* [Debugger] Fix Timer leaks and missing rate updates in probe rate limiter (#8619)
* [Debugger] DEBUG-4260 Add capture expression to log probe (#8621)
* fix(debugger): redact nullable wrappers of configured types (#8642)
* [Dynamic Instrumentation] Fix Equals/GetHashCode contract on Dynamic Instrumentation configuration models (#8615)
* [Code Origin] Reduce endpoint detector allocations (#8588)
* [Code Origin] Improve ASP.NET Core code origin endpoint detection (#8595)
* [Code Origin] Optimize per-assembly PDB cache (#8631)
* [Code Origin] Treat Microsoft.Azure.Functions.Worker.Extensions.Http.AspNetCore as 3rd party (#8628)
* [Code Origin] Skip exit-span hook in Tracer.StartSpan (#8635)

### Serverless
* Add Multi-Azure Function Unique Named Pipe Configuration (#8164)
* [Azure Functions] Update Datadog.Serverless.Compat version to 1.4.0 (#8563)
* [Serverless] Bump Datadog.Serverless.Compat to 1.5.0 (#8602)

### Miscellaneous
* [Feature Flags] Add flag evaluation metrics via OpenFeature hook (#8367)
* [Runtime Metrics] Support for OTLP Runtime Metrics (#8457)

### Data Streams Monitoring
* [DSM] Fix missing produce-side checkpoints for Azure Service Bus (#8433)

### Build / Test
* Improve agents.md (#8554)
* Fix azure-functions skill YAML frontmatter parsing (#8583)
* AGENTS.md cleanup, round 2 (#8596)
* [SINT-5051] Update CI identities client version and Windows code signer to latest release (#8474)
* Allow building the Gitlab docker image in Gitlab (#8507)
* Ensure we always run all smoke tests on Docker tag bump PRs (#8514)
* Reduce warnings in test-applications samples (#8519)
* Add smoke tests for Ubuntu 26.04 (Resolute Racoon) (#8522)
* Decrease warnings part 3 (#8546)
* [SERVERLESS CI] use serverless-tools tags (#8551)
* Bump the gh-actions-packages group across 1 directory with 2 updates (#8552)
* [Test Package Versions Bump] Updating package versions (#8553)
* Retry microbenchmarks on non-compliant CPUs (#8558)
* Enable OpenTelemetry microbenchmarks (#8559)
* Don't run benchmark trigger on tag pushes (#8560)
* [Test Package Versions Bump] Updating package versions (#8564)
* [Libdatadog] Bump libdatadog + add SKILL.md to do it (#8580)
* [Test Package Versions Bump] Updating package versions (#8593)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8594)
* [ASM Test] Add IIS CI coverage for WebApi null-action ASM test (#8597)
* Decrease warnings part 4 (#8599)
* chore(ci) update one-pipeline (#8600)
* Exclude OpenTelemetry.Api from benchmark PR comments (#8606)
* Use latest benchmark tooling image for macrobenchmark AMI build (#8625)
* [SINT-5051] Upgrade CI Identities GitLab Job Client version to v0.6.3 (#8627)
* [ASM Test] Mark WebApi null-action test as end-to-end (#8604)

[Changes since 3.43.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.43.0...v3.44.0)

## [Release 3.43.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.43.0)

## Summary

* Implement Client-Side Stats (CSS) 1.2.0 (#8420)
* [Azure Functions] Fix span parenting in ASP.NET Core integration (#7628)
* Performance improvements and bug fixes.

## Changes

### Tracer
* Bump Fody from 6.8.1 to 6.9.3 (#7764)
* Implement Client-Side Stats (CSS) 1.2.0 (#8420)
* Extract `ContainsSpanId` to `SpanCollection` (#8435)
* Fix processing pipeline for client-side-stats (#8436)
* Improve peer-tag calculation fast-path performance (#8445)
* Fix .NET Framework startup deadlock from configBuilder sync-over-async (#8498)
* Fix race condition in Client Side Stats enablement (#8509)
* Apply .cctor deadlock defense on .NET Core (follow-up to #8498) (#8517)
* Apply baggage limits on extract (#8555)

### Continuous Profiler
* fix(profiler): five native profiler bug fixes (#8533)

### Debugger
* [Dynamic Instrumentation] DEBUG-4089 Support file-based debugger probes (#7833)
* [SymDB] DEBUG-5086 SymDB upload enable when DI is disabled (#8510)
* [Dynamic instrumentation] DEBUG-3374 support `@key` and `@value` in EL hash iteration (#8511)
* [Dynamic Instrumentation] DEBUG-2387 Sample evaluation error snapshots (#8515)
* [Dynamic instrumentation] DEBUG-3321 Fix malformed local var sig parsing in PDB reader (#8532)
* [Dynamic Instrumentation] DEBUG-5104 support case-insensitive line probe source paths (#8542)
* [SymDB] DEBUG-5382 Add injectable line ranges to method scopes (#8544)
* Revert "[SymDB] DEBUG-5086 SymDB upload enable when DI is disabled" (#8550)

### Serverless
* [Azure Functions] Fix span parenting in ASP.NET Core integration (#7628)

### Fixes
* Fix broken parenting when Ocelot API Gateway is used (#8128)
* Fix OTLP HTTP/protobuf export failures and improve OTLP integration test reliability (#8449)
* Stop vendoring resx for vendored microsoft code (#8461)
* Fix warnings native (#8534)
* Do not send DD_GIT_COMMIT_SHA error to telemetry (#8537)
* Normalize CosmosDB resource URI IDs to reduce resource cardinality (#8541)

### Build / Test
* Extract Datadog.AutoInstrumentation.Generator.Core shared library (#8312)
* Update vendored System.Collections.Immutable (#8391)
* Docker run retry (#8447)
* Use the built-in System.Reflection.Metadata types for .NET Core (#8454)
* Update vendored System.Reflection.Metadata (#8455)
* Update vendored System.Memory (#8459)
* Update vendored System.Runtime.CompilerServices.Unsafe (#8469)
* Move vendored `ReadOnlySpan<T>`, `Span<T>` et. al. to System namespace (#8476)
* Cleanup and fix the GeneratePackageVersions (#8478)
* [Test Package Versions Bump] Updating package versions (#8481)
* fix(microbenchmarks): restore CI Visibility reporting to Datadog (#8483)
* Skip `SubmitsOtlpLogs` and `SubmitsOtlpMetrics` (#8488)
* Add .NET service names to macrobenchmarks (#8490)
* Remove unused references to System.ServiceModelHttp (#8496)
* Update System.Text.Json to latest in source generators project (#8497)
* [Test Package Versions Bump] Updating package versions (#8502)
* Run the docker-compose version tagging update manually instead of using Dependabot (#8506)
* Try fix flake in OTLP logs tests (#8508)
* fix(ci): avoid branch-name command injection in image dispatch (#8513)
* Bump softprops/action-gh-release from 2.6.1 to 2.6.2 in the gh-actions-packages group across 1 directory (#8516)
* List the versions that changed in package-version-bump PRs (#8518)
* [Test Package Versions Bump] Updating package versions (#8520)
* [Smoke Test Docker Image Bump] Updating docker image tags (#8521)
* Bump check-azure-pipeline benchmark job timeout from 1h to 2h (#8523)
* Add `Environment.Version` to the banned API list (#8524)
* chore(ci) update one-pipeline (#8527)
* Update `UpdateVendors` tool to allow vendoring non-C# code (#8529)
* Update vendored `spdlog` library to 1.17.0 (latest) (#8530)
* unify the target to build integration tests across platforms (#8535)
* [Test Package Versions Bump] Updating package versions (#8540)
* Manually bump macrobenchmark SLOs and disable notifications (#8545)

### Data Streams Monitoring
* [DSM] Expose TrackTransaction as a public manual API (#8440)
* DSM overhead optimizations (#8450)

### Miscellaneous
* Take advantage of the `Span<T>` namespace changes (#8477)
* Update `TagListGenerator` to always use`ReadOnlySpan<byte>` properties (#8486)
* Convert `Encoding.Utf8.GetBytes` calls to static constants using UTF8 string literals (#8487)
* Remove agent check in client-side-stats (#8503)
* Remove dependabot for instrumentations (#8504)


[Changes since 3.42.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.42.0...v3.43.0)

## [Release 3.42.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.42.0)

## Summary

* [CI Visibility] Add support for MSTest.Framework 4.2.1
* [DSM] Add support for transaction tracking
* [AAP] Add downstream request RASP analysis

## Changes

### CI Visibility
* [SDTEST-2993] Switch to paginated endpoint for retrieving known tests (#8380)
* fix(mstest): add 4.2.1 adapter signatures (#8475)

### ASM
* [AAP] API10 downstream request analysis (#8232)

### Continuous Profiler
* [Profiler]  Bump to libunwind 1.8.3 (#8387)
* [Profiler] Prevent profiler from interrupted thread while executing  handler `SIGSEGV` handler (#8465)
* [Profiler] Fix bug in ManagedCodeCache (#8467)
* [Profiler] Fix UB in DebugInfoStore::Get(): re-acquire iterator after map insertion (#8468)

### Debugger
* [Dynamic Instrumentation] clarify unbound line probe diagnostics (#8415)
* [Dynamic Instrumentation] Improve line probe source path resolution (#8422)

### Fixes
* fix user & host parsing in SQL connection string (#8431)
* Set resource name after exception in OnEndRequest method (#8439)
* Fix excessive allocation in vendored `SharedArrayPool` (#8442)
* Fix ServiceStack not calling EndRequest method (#8466)

### Data Streams Monitoring
* [DSM] Initial transaction tracking implementation (#7949)

### Build / Test
* Update microbenchmark design to reduce flakiness (#8300)
* Harden Linux Docker retries in CI (#8358)
* [Test Package Versions Bump] Updating package versions (#8414)
* Add managed-by:bp-infra tag and skip PR comments on master on benchmarking jobs (#8416)
* Enable performance quality gates on microbenchmarks and macrobenchmarks (#8424)
* Parametrize gitlab org (#8426)
* Update base image used in download stages (#8437)
* [Test Package Versions Bump] Updating package versions (#8441)
* [Coding Agents] Add HTTP REST API fallbacks for AzDO build analysis (#8448)
* Make microbenchmark post-processing steps non-fatal (#8452)
* Fix benchmark reporting (#8453)
* Move microbench AMI provision file into this repo, stop cloning benchmarking-platform (#8458)
* add new set of benchmarks (#8464)

### Miscellaneous
* Add static `char` helpers like `IsAsciiHexDigit` (#8417)
* Fix EH clause sort to handle try-in-handler nesting (#8428)
* Add srv_src field to client stats payload (#8339)
* Add `IpAddressObfuscationUtil` for use with client-side-stats (#8418)


[Changes since 3.41.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.41.0...v3.42.0)

## [Release 3.41.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.41.0)

## Summary

*  Switch Process tags on by default (#8296)
* [Tracing] Add support for `DiagnosticSource` (and Quartz) in .NET Framework (#7687)
* [Tracing] Add experimental support for exporting traces as OTLP (.NET 6+) (#8211)
* [Tracing] Update mapping from Datadog to OTLP spans (#8385)
* [DBM] Add container tags hash to queries (if enabled) (#8061)

## Changes

### Tracer
* Fix `CA1872` - Prefer `Convert.ToHexString` over `BitConverter.ToString` (#8333)
* [Tracing] Add experimental support for exporting traces as OTLP (.NET 6+) (#8211)
* [Tracing] Update mapping from Datadog to OTLP spans (#8385)
* Revert YARP exclusion (#8407)

### Serverless
* [Serverless] Cache serverless platform detection results (#8231)
* Add smoke tests for Datadog.AzureFunctions NuGet package (#8336)

### Fixes
* Fix the integration name for several IAST Sqlite bytecode instrumentations (#8361)
* Set `DD_TRACE_OTEL_ENABLED=true` by default for all integration tests (#8370)
* Fix multiple termination signals on .NET 10+ (#8374)
* Move `TracerSettings` helper methods to `TestHelpers` project (#8375)
* Add potential fix for duck typing derived types (#8410)

### Miscellaneous
* [Tracing] add support for `DiagnosticSource` (and Quartz) in .NET Framework (#7687)
* Skip some errors from being sent to telemetry (#8003)
* [DBM] Add container tags hash to queries (if enabled) (#8061)
* bump libdatadog version to v30 (#8282)
* Add _dd.p.ksr propagated tag for Knuth sampling rate (#8287)
* switch process tags on by default (#8296)
* Fix InvalidCastException in DefaultModelBindingContext (#8334)
* Enable `CA1851` - Avoid multiple enumeration of collections (#8341)
* Use `SpanCharSplitter` for parsing source link URLs (#8349)
* feat: Stable Session ID headers for telemetry (#8352)
* Specify AGENTS.md to not edit generated files (#8359)
* Fix exception in Kafka on .NET Framework (#8366)
* Fix swapped SpanKinds and missing tags in IbmMqHelper (#8369)
* Configure `GeneratePackageVersions` to support a "cooldown" on dependencies (#8371)
* Add OTEL_RESOURCE_ATTRIBUTES to claude settings (#8378)
* chore(ci) update one-pipeline (#8403)

### Build / Test
* Increase endpoint telemetry wait timeout (#8294)
* Enable `CA1859` - Use concrete types when possible (#8335)
* chore(ci) update one-pipeline (#8351)
* Fix dd_dotnet.ArtifactTests.CreatedumpTests.DisableTelemetry flakiness (#8354)
* Fix `dd-octo-sts` trust policy for create-draft-release workflow (#8356)
* chore: disable automated dependency updater config [incident-51602] (#8364)
* Stabilize test-agent readiness in smoke tests (#8368)
* chore: re-enable dependabot with 2-day cooldown (#8377)
* Bump the gh-actions-packages group across 3 directories with 10 updates (#8381)
* Add hardcoded limits for OCI and libinjection packages (#8382)
* [Tests] Use `[EnvironmentRestorer]` to prevent env var leaks in tests (#8388)
* Pin floating pre-release versions of SQLitePCLRaw.* dependencies in samples (#8390)
* Delete the static analysis workflow (#8393)
* Bump the gh-actions-packages group across 2 directories with 5 updates (#8404)
* scrub process tags from debugger snapshots (#8406)
* [CI Tools] Add prerequisite validation to AzureDevOps helper scripts (#8409)
* maybe fix macos smoketests (#8413)


[Changes since 3.40.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.40.0...v3.41.0)

## [Release 3.40.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.40.0)

## Summary

* [Runtime Metrics] Enables Runtime Metrics by Default for .NET 6+ (#8267)
* [Tracing] Add interoperability between the Datadog Baggage API and the OpenTelemetry Baggage API (#7921)
* Add support for Microsoft.Data.SqlClient 7.x.x (#8346)

## Changes

### Tracer
* Refactor log directory resolution into smaller methods, add tests (#7255)
* Adjust Log levels in OltpExporter (#8133)
* [Metrics] Fixing sync-over-async patterns in DogStatsD Client Fork (#8265)
* Add _dd.svc_src meta tag to track service name source (#8274)
* Add process tags to service discovery (#8295)
* Add "manual" service source (#8302)
* ServiceNameSource for inferred proxy (#8309)

### CI Visibility
* [CI Visibility] honor EFD retry mode over ATR (#8288)

### Continuous Profiler
* [Profiler] Add unit tests for ManagedCodeCache (#8307)

### Debugger
* [Dynamic Instrumentation] DEBUG-5317 fix snapshot stackoverflow in collection (#8310)
* [Dynamic Instrumentation] Add detailed diagnostics for line probe resolution (#8316)

### Fixes
* More remote config performance improvements (#8241)
* WCF cleanup and trace context extraction (#8263)

### Data Streams Monitoring
* Support adding kafka_cluster_id for Confluent.Kafka (#7702)
* [DSM] Include container tags hash in node hash calculation (#8163)

### Miscellaneous
* [Tracing] Add interoperability between the Datadog Baggage API and the OpenTelemetry Baggage API (#7921)
* [Process Tags] Explicit whether the service name is the default one (#8106)
* Add an `IArrayPool<char>` implementation for vendored Newtonsoft.JSON (#8228)
* Use `IArrayPool` in more places for JSON (#8236)
* Remote configuration tests and performance improvements (#8237)
* Reduce payload size sent by agent in remote config (#8238)
* [Agent Skill] Rename to `analyze-azdo-build`, add retry support, and more (#8247)
* [Metrics] Send Diagnostics GC Pause Time as Counter instead of Timer (#8266)
* [Runtime Metrics] Enables Runtime Metrics by Default for .NET 6+ (#8267)
* Rename telemetry `GetData` methods to `GetIncrementalData` (#8269)
* Remove unnecessary use of duck typing in HTTP integrations (#8275)
* Exclude Otel for MongoDb 3.7 (#8279)
* Detect whether an app has been trimmed (#8281)
* [Agent Docs] Clean up `AGENTS.md`: fix stale reference, consolidate structure (#8290)
* Add some documentation on running system-tests (#8298)
* Update local smoke testing docs (#8311)
* [Tracer] Add Component Tag to Quartz Instrumentation (#8315)
* [AI Agents] Remove plugin settings from shared Claude Code config (#8343)
* Add support for Microsoft.Data.SqlClient 7.x.x (#8346)
* Attempt to fix macOS runner native build (#8348)

### Build / Test
* (CI) Migrating benchmark-serverless CI job to short-lived tokens (#8219)
* Update Wix to 5.x.x (#8268)
* Allow generating a snapshot of the MSI contents (#8270)
* Move running of smoke tests to Nuke (#8271)
* Enable performance analyzers for Datadog.Trace (#8276)
* [Test Package Versions Bump] Updating package versions (#8278)
* Retry ChromeDriver startup in Selenium tests (#8284)
* Fix Datadog.Trace.Annotations dependency version in Datadog.AzureFunctions nuspec (#8285)
* Ban SetVersion/SetVersionPrefix/SetVersionSuffix in Nuke Build (#8289)
* Only allow creating hotfix branches from a tag (#8297)
* Bump test dependencies and add test.final_status to benchmark exporter (#8301)
* Update `FeatureFlagsEvaluator` and Debugger `ToUUID` to not violate `CA1850` (#8303)
* [Test Package Versions Bump] Updating package versions (#8306)
* Relax concurrent TagsList stress test (#8317)
* Replace our custom GitHub App Token with `dd-octo-sts` (#8318)
* Fix `GeneratePackageVersions` so that it correctly respects `IncludePackages` and `ExcludePackages` (#8340)


[Changes since 3.39.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.39.0...v3.40.0)

## [Release 3.39.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.39.0)

## Summary

- [Serverless] Create and reparent span for Azure API Management (#7806)
- [CI Visibility] Support NUnit v4.5.0
- [Profiler] Support Windows pdb format (#8096)
- [Profiler] Measure memory consumption (#8134)

## Changes

### Tracer
* Termination signals fix (#8168)
* [Code Origin] DEBUG-5199 Reduce per-span allocations and locks (#8197)
* Add `Base64DecodingStream` (#8226)

### CI Visibility
* Add support for latest NUnit (#8246)

### ASM
* [ASM] Ruggerize waf GetKnownAddresses call to try to stop it crashing (#8239)

### Continuous Profiler
* [Profiler] Support Windows pdb format (#8096)
* [Profiler] Measure memory consumption (#8134)

### Serverless
* [tracing] Create and reparent span for Azure API Management (#7806)

### Miscellaneous
* [Claude][Azure Functions] Add dev/test workflow skill and scripts (#8173)
* [Claude] Improve `troubleshoot-ci-build` skill with scripts and heuristics (#8181)
* [crashtracker] Improve crashtracker message (#8182)
* [Config registry] Add release step for v2 (#8200)
* [Config registry] Only one yaml for all (#8206)
* Implement `app-extended-heartbeat` telemetry event (#8227)
* Attempt to prevent crash when enumerating integration_definitions (#8230)
* Re-write /analyze-error Claude skill (#8240)
* Add support for ducktyping private fields and properties  from a base type (#8248)
* Add more Claude Code files to `.gitignore` (#8249)

### Build / Test
* Disable Ryuk images (#8208)
* [CI] Upload system-tests results to Test Optimization (#8214)
* [Test Package Versions Bump] Updating package versions (#8233)
* Ensure we publish all nuget packages during release (#8234)
* Add additional TFMs to benchmarks project (#8243)
* Ensure docker ready (#8245)
* Bump the gh-actions-packages group across 3 directories with 3 updates (#8251)


[Changes since 3.38.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.38.0...v3.39.0)

## [Release 3.38.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.38.0)

## Summary

- [Test Optimization] Add `test.final_status` tag
- [Profiler] Improve thread names and IDs
- [Dynamic Instrumentation] Remove the 100-probe limit
- [Feature Flags] Update Datadog.FeatureFlags.OpenFeature .NET Framework minimum version to 4.6.2, to match OpenFeature
- [Tracing] Performance improvements

## Changes

### Tracer
* Refactoring and improvements to `HttpHeaderHelpers` (#8153)
* Improve performance of `AspNetCoreResourceNameHelper.SimplifyRouteTemplate` (#8170)
* Improve performance of `AspNetCoreResourceNameHelper.SimplifyRoutePattern` (#8180)
* Catch FileNotFoundException when accessing assemblies (#8185)
* [Logging] Add tag and span information to warning log (#8191)
* Fix broken build in Rider (#8195)
* Remove allocations for operation name/service name versioning code (#8196)
* Improve performance for `UriHelpers.CleanUri` (#8199)
* Remove the `RedisObfuscationUtil.Obfuscate()` method as it's never used (#8202)
* Reduce allocations in `HttpRequestUtils.GetUrl()` (#8203)
* Minor aspnetcore perf improvements (#8210)

### CI Visibility
* [Test Optimization] Add `test.final_status` tag (#8091)
* NUnit: emit test.final_status on terminal executions (#8216)

### Continuous Profiler
* [Profiler] cleanup thread names and IDs (#8169)
* [Profiler] Fix bug in managed code cache (#8177)

### Debugger
* [Dynamic Instrumentation] DEBUG-4689 Remove the 100-probe limit for Dynamic Instrumentation (#7848)
* [SymDB] Fixed SymDB multipart event.json (#8194)

### Serverless
* [Azure Functions] Improve local NuGet build script (#8174)
* [Azure Functions] Improve local NuGet build script, follow-up (#8188)

### Fixes
* Use built-in .NET runtime types instead of vendored types when possible (#6726)
* Add `#nullable enable` to UriHelpers (#8166)

### Miscellaneous
* [Tracing] Instrument static methods defined in non-generic value types (#7920)
* Make `ValueStringBuilder` available in `.NET Core 3.1` (#8167)
* Add Claude skill for CI build troubleshooting (#8172)
* [docs for ai] Add configuration reference docs to `AGENTS.md` (#8201)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#8176)
* Fix dd-octo-sts policy used in SLO checks (#8179)
* [Config Registry] feat: migrate supported-configurations to V2 format (#8183)
* Add artifacts for SLO checks to enable notifications (#8184)
* chore(ci) update one-pipeline (#8187)
* [Build] Support glob patterns in CI build pipeline exclude paths (#8190)
* Fix incorrect use of namespace breaking the build (#8192)
* [Test Package Versions Bump] Updating package versions (#8204)
* Assign area:builds to version bump PRs (#8205)
* Add retry for IIS ASM tests (#8207)
* Update `nuget.org` publishing to use trusted publishing (#8209)
* Skip NUnitTests.SubmitTraces (#8212)
* Enable Datadog Claude Marketplace plugins (#8218)


[Changes since 3.37.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.37.0...v3.38.0)

## [Release 3.37.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.37.0)

## Summary
Performance improvements and minor fixes.

## Changes

### Tracer
* Skip telemetry for span sampling rules (#8161)

### CI Visibility
* [Test Optimization] perf: logging/timing helpers (#8070)
* [Test Optimization] ci: add run id + config keys (#8071)
* [Test Optimization] ci: git caching + env improvements (#8072)
* [Test Optimization] ci: client caching + feature tweaks (#8073)
* [Test Optimization] Improve GitHub Actions `@ci.job.url` format (#8098)

### ASM
* [ASM] Added missing `appsec.waf.request` telemetry metric tags (#8113)
* [ASM] Custom data classification (#8155)
* [ASM] Remove unused telemetry tag from waf.request metric (#8160)

### Continuous Profiler
* [Profiler] Add managed code cache (#7956)
* Do not mark empty frame crashes as complete (#8119)
* [Profiler] Disable a test on x86 with Managed Code Cache (#8147)

### Debugger
* [SymDB] DEBUG-4512 Sanitize hoisted 'this' name in symbol upload (#8100)

### Serverless
* Refactor Azure Functions instrumentation before #7628 (#8079)
* [Azure Functions] Update Datadog.Serverless.Compat version to 1.2.0 (#8108)

### Fixes
* Fix `ProcessTags.GetLastPathSegment` for some edge cases, add  tests (#8103)
* Quick fix: write process tags as array instead of string in DSM payloads (#8114)
* Fix TypeLoadException exception error (#8157)
* Fix flaky test metrics tag values (#8099)

### Miscellaneous
* Read container tags hash from agent (#7893)
* [Config Registry] 7/8 Integration names to keys  (#7937)
* chore(ci) update one-pipeline (#8088)
* Filter more dynamic assemblies (#8120)
* Add a few nitpicks in `agents.md` (#8125)
* chore(ci) update one-pipeline (#8130)
* Update `/analyze-error` and `AGENTS.md` (#8152)
* Convert Claude commands to skills format (#8158)

### Build / Test
* Add non-blocking SLO check jobs (#7976)
* [Test Package Versions Bump] Updating package versions (#8032)
* reorder `CODEOWNERS` so debugger lines override serverless (#8102)
* Check for labels in PRs. (#8107)
* Fix compilation issues under VS 2022 (#8111)
* Fetch Windows macrobenchmark artifacts from S3 (#8112)
* [Test Package Versions Bump] Updating package versions (#8116)
* Increase timeout DiscoveryService Tests (#8118)
* [Test Package Versions Bump] Updating package versions (#8121)
* Bump the gh-actions-packages group across 2 directories with 7 updates (#8122)
* Add a `review-pr` command (#8126)
* [CI] Add CultureInvariant to a test that was failing locally (#8127)
* [FFE] Ruggerize integration tests Remote Config retrieval (#8129)
* [Tests] Remove empty metastruct info from snapshots (#8150)

[Changes since 3.36.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.36.0...v3.37.0)

## [Release 3.36.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.36.0)

## Summary

* [Tracer] Add Cosmos DB CRUD instrumentation (#7837)
* [Profiler] Fix crash when calling GetAppDomainInfo (#8076)
* Performance improvements and minor fixes.

## Changes

### Tracer
* [Tracer] Add Cosmos DB CRUD instrumentation (#7837)
* [Config Registry] 6/8 Forbid use of System.Environment methods and adapt everywhere (#7932)
* LifetimeManager .NET10 fix (#7969)
* [SymDB] DEBUG-4881 Fix type name in TypeProvider (#7990)
* Various optimizations for Activity handling (#8040)
* Reduce allocation in `ExposureApi` by serializing to stream (#8051)
* Fix ASP.NET Core Diagnostic Observer's incorrect Activity copying (#8054)
* Add a new single-span diagnostic observer for ASP.NET Core (#7964)
* Don't do `DynamicMethod` based allocation-free enumeration on .NET 10 (#8058)
* Replace remaining usages of `Environment.Version` (#8069)

### ASM
* [ASM] Fix RC configs apply order (#8066)
* [Iast] Fix GetModuleInfo freezes (#7947)

### Continuous Profiler
* [Profiler] Provide more settings in Runtime Info (#7933)
* [Profiler] Update benchmarks definitions (#7970)
* [Profiler] Fix crash when calling GetAppDomainInfo (#8076)

### Debugger
* Add process tags to runtime metrics & dynamic instrumentation metric probes (#7871)
* [Dynamic Instrumentation] Add NullByRefArgAndLocal test (#7987)
* [Dynamic Instrumentation] DEBUG-4142 Subscribe to settings change in the debugger manager (#8048)
* [Symbol Database] DEBUG-5045 DEBUG-5046 Fix trailing bytes in symbol uploader and performance improvements (#8097)
* [SymDB] DEBUG-4760 Fix "Not enough space for all closure methods" (#8101)
* [Dynamic Instrumentation] DEBUG-4871 Added a managed guard in LogLocal and LogArg to detect null byrefs (#7986)
* [Dynamic Instrumentation] DEBUG-4786 Explicitly track open nodes (#7988)
* [Dynamic Instrumentation] DEBUG-4877 Stabilize snapshot serializer (#7989)
* [EL] DEBUG-4878 Fix null equality in expression language (#7991)
* [EL] DEBUG-4884 Fix null expression when type is struct (#7993)
* [EL] DEBUG-4879 Support multiple expression compilations (#7994)
* [Dynamic Instrumentation] DEBUG-5018 Send logs to debugger intake (#8092)

### Serverless
* [Azure Functions] Update `Datadog.Serverless.Compat` version (#8085)
* [SVLS-7360] Fix Exception Replay in Lambda (#8043)

### Fixes
* Remove unused properties from `MockTelemetryAgent` (#8020)

### Feature Flags
* [FFE] Change fee integration tests codeowner (#8075)
* [FFE] Fix asserts being ignored in release builds (#8093)
* [FFE] Cache the condition regexes (#8087)
* [FFE] Add feature-flagging-and-experimentation-sdk as code owners for FFE code (#8095)
* [FFE] Feature Flags SDK (#7896)
* [FFE] Fix exposures url (#8074)
* [FFE] OpenFeature 2.x shim package (#8077)
* [FFE] Added support for Value evaluation type in OpenFeature (#8086)
* [Feature Flags] Fix ISO 8601 date parsing to support variable precision (#8094)

### Miscellaneous
* Create a more optimized `AspNetCoreResourceNameHelper` (#7966)
* Don't poll discovery service if we've received an update from the agent recently (#7979)
* Switch to allocation-free enumeration of `Activity` objects (#8041)
* Improve `OpenTelemetryTags` population to reduce allocation and work (#8042)
* chore(ci) update one-pipeline (#8053)

### Build / Test
* Add benchmarks for single-span diagnostic observer for ASP.NET Core (#7965)
* Automatic retry ASM integration tests under failure (#8011)
* [SINT-4550] Use CI Identities in Windows CI Jobs (#8033)
* Fix build by splitting `FleetInstaller` integration tests into their own test project (#8044)
* Add missing permissions to release process (#8046)
* Try disable the pull-request-freshness feature (#8049)
* AzureServiceBusAPMTests flakiness fix. (#8050)
* Fix benchmark projects (#8056)
* Collect logs in arm64 macrobenchmark tests (#8057)
* fix(tests): make sure we include the codeowners tag on all tests (#8060)
* Update CODEOWNERS for feature flagging work (#8063)
* [Build] Clean up `SuppressTfmSupportBuildWarnings` usage (#8078)
* Fix Batching sink tests flakiness. (#8081)
* Fix Benchmark tests (#8082)
* fix benchmark code (#8104)

### Data Streams Monitoring
* [IBM MQ] Fix queue naming by removing URI prefix (#8080)


[Changes since 3.35.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.35.0...v3.36.0)

## [Release 3.35.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.35.0)

## Summary

* [Continuous Profiler] Fix a potential deadlock when running on Alpine
* [Direct Log Submission] Fix handling of Serilog custom properties
* [OpenTelemetry] Various performance improvements for Activity integration
* [Runtime Metrics] Add experimental `System.Diagnostics.Metrics`-based runtime metrics listener

## Changes

### Tracer
* Small perf tweaks for `AspNetCoreDiagnosticObserver` (#7963)
* Stop recreating `SpanEventsManager` (#7978)
* Fix nullable annotations on `Activity` duck types (#8038)
* Avoid allocating a closure for `ActivityMappingById.GetOrAdd` (#8039)
* Introduce `ActivityKey` to remove string concatenation (#8037)

### Continuous Profiler
* Add process tags to profiles (#7715)
* [Profiler] Fix alpine deadlock 2 (#8021)

### Debugger
* [Dynamic Instrumentation] Fix DebuggerUploader adaptive flush interval (#7831)
* [Dynamic Instrumentation] DEBUG-4758 Fix type mismatch with @duration expression (#7844)
* [EL] DEBUG-4880 Align probe expression compilation with runtime types (#7992)
* [Dynamic Instrumentation] Disable AppDomain related log flooding on .NET Framework (#8025)
* [SymDB] Do not send telemetry on transient http error (#7832)

### Fixes
* Fix `DuckTypeFieldIsReadonlyException` in RabbitMQ v7+ auto-instrumentation (#8006)
* Fix Serilog direct log submission failing when writing unknown custom properties (#8010)

### Miscellaneous
* Fix invalid telemetry when using manual config in code with dictionaries (#8022)
* Add helper methods to `IApiWebRequest` for serializing JSON directly to a `Stream` (#8019)
* Refacto: Make ContainerMetadata an instance class (#7898)
* Stop storing tracer setting telemetry forever (#7914)
* Add /analyze-crash and /analyze-error Claude commands (#7961)
* Add a `ValueStringBuilder` for .NET 6 (#7962)
* Add Windows Command Line Best Practices to AGENTS.md (#7980)
* Use `IApiRequest.PostAsJson<T>` where possible (#8017)
* Create `System.Diagnostics.Metrics`-based runtime metrics listener (#8027)
* Support custom `LogEventPropertyValue` values in direct log submission (#8034)

### Build / Test
* Update one-pipeline version and fix automation (#7941)
* Fix broken release scripts (#7953)
* Improve CI resilency against connectivity errors (#7974)
* Fix OnSupportedFrameworkInSsi_CallsForwarderWithExpectedTelemetry flakiness (#7981)
* Reorganize serverless `CODEOWNERS` by cloud provider teams (#7985)
* [Test Package Versions Bump] Updating package versions (#7995)
* Add arm64 smoke tests for macOS (#7997)
* Flaky tests: Debugger (#8000)
* Flaky tests: Tracer (#8001)
* [Test Package Versions Bump] Updating package versions (#8008)
* Ensure we run the BenchmarksOpenTelemetryApi benchmarks on master (#8012)
* Fix race condition in IpcTests (#8013)
* Retry DownloadLibDatadog (#8014)
* Bump the gh-actions-packages group across 2 directories with 3 updates (#8026)
* Allow filtering when running profiler tests (#8029)
* Update `Activity` benchmarks for stability (#8036)


[Changes since 3.34.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.34.0...v3.35.0)

## [Release 3.34.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.34.0)

## Summary

- [Tracing] Fix missing traces when using .NET Core 2.1 (#7955)
- [Tracing] Don't inject into EventBridge when injection is disabled (#7919)
- [Tracing] Bug fix for missing traces with some HotChocolate and Grpc integrations

## Changes

### Tracer
* Don't use global statics where possible (#7939)
* Don't use `System.Runtime.CompilerServices.Unsafe` in .NET Core 2.1 (#7955)

### Continuous Profiler
* [profiler] Refactor linux unwinder and remove unused one (#7917)

### Fixes
* Fix `System.InvalidCastException` in Grpc during Header Removal (#7975)
* Fix HotChocolate duck typing error (#7930)
* Restore null scope check to stop EventBridge injection (#7919)
* fix(DSM): Fix race condition on DataStreamsWriter disposal (#7968)

### Miscellaneous
* [Profiler/Tracer] Bump to libdatadog v24.0.2 (#7560)
* bump libdatadog version to v25 (#7971)
* Downgrade DSM flush shutdown log from Error to Warning (#7984)
* fix bug where process tags were never initialized for telemetry (#7954)

### Build / Test
* Add some documentation on updating Windows GitLab image for CI (#7782)
* [Test Package Versions Bump] Updating package versions (#7942)
* Update microbenchmarks to enable standard BP PR comments (#7952)
* Pre-cache reference assemblies as package references in analyzers tests (#7959)
* Add PR-level performance quality gates (#7967)
* [Github] Add permission for the apm-sdks-benchmarks repo (#7972)
* Fix sealed analyzer, and fix regressions (#7973)
* Bump memory limit slightly (#7977)
* [Test Package Versions Bump] Updating package versions (#7983)


[Changes since 3.33.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.33.0...v3.34.0)

## [Release 3.33.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.33.0)

## Summary

* Hangfire Auto Instrumentation (#6904)
* Add support for npgsql 10 (#7855)
* Add support for RedisServiceStack v10 (#7903)
* [Test Optimization] - Add support for BenchmarkDotNet 0.15.x (#7909)
* [Debugger-Test Optimization] Add agent-less support to ER (#7859)
* Implement Serverless Service Representation (SSR) in AWS Lambda (#7850)
* Add Defender processes to exclusion list (#7925)
* Fixing DSM flush logic & CPU usage (#7827)

## Changes

### Tracer
* [Dynamic Instrumentation] Fixed race condition with ProbeStatusPoller dispose (#6409)
* Create `SettingsManager` for managing mutable settings and ExporterSettings (#7695)
* Remove properties from `TracerSettings` which can change at runtime (#7723)
* Stop using `Tracer.Instance` if we don't need to (#7744)
* Fixing DSM flush logic & CPU usage (#7827)
* Restructure `RuntimeMetricsWriter` for .NET Framework to fix `StackOverflowException` (#7830)
* Update documentation to account for `MutableSettings` (#7867)
* Nit: cache is ready state for profiler in ProfilerStatus (#7873)
* Reduce allocations in `TraceContext` (#7874)
* Small perf improvement for some `TagList` implementations (#7887)
* Add support for RedisServiceStack v10 (#7903)
* Add Defender processes to exclusion list (#7925)
* Add testing for Microsoft.Data.Sqlite v10 (#7936)
* Set `DataPipelineEnabled=0` by default (#7943)

### CI Visibility
* [Test Optimization] Add `branch` parameter to test management API request (#7891)
* [Test Optimization] - Add support for BenchmarkDotNet 0.15.x (#7909)

### ASM
* [AAP] Update waf and add support for security_response_id (#7807)
* [AAP] Rugerize waf encoder disposal (#7863)

### Continuous Profiler
* [Profiler] Generate heap snapshot (#7681)
* [Profiler] Update liveheap handle limit (#7872)

### Debugger
* [Debugger-Test Optimization] Add agent-less support to ER (#7859)

### Serverless
* Implement Serverless Service Representation (SSR) in AWS Lambda (#7850)
* [AWS Lambda] Cleanup from PR#7835 (#7858)

### Fixes
* Fix `DatadogLoggingScope` sometimes injecting incorrect values for `ILogger` logs injection (#7880)

### Miscellaneous
* [tracing] hangfire autoinstrumentation (#6904)
* [ConfigRegistry] 4/6 Aliases handling and analyzers to prevent using any string key (#7689)
* [ConfigRegistry] 3/5 Generate ConfigurationKeys with source generator (#7698)
* Handle changes to `MutableSettings` and `ExporterSettings` without rebuilding (#7724)
* Add process tags to remote config (#7840)
* Simplify dataflow synchronization (#7853)
* Add support for npgsql 10 (#7855)
* Mark all classes as `sealed` or `static` (#7879)
* Fix serialization allocation in .NET Framework and < .NET Core 3.1 (#7884)
* [IAST] Use recursive_mutex instead of CS and mutex (#7890)
* [Config Registry] 5/7 Replace manual ConfigurationKeys by generated ones in the whole solution (#7931)
* [Config Registry] Fix source generators: downgrade System.text.json version (#7944)

### Build / Test
* Fix benchmark flakiness (#7790)
* [Test Package Versions Bump] Updating package versions (#7824)
* Set benchmarking jobs as interruptible when outside master (#7841)
* Add standard output and error when a test fails and does not display it (#7847)
* Avoid SQL connection flakines in integration tests (#7854)
* Bump the version of `Microsoft.CodeAnalysis.CSharp` and others used in our internal analyzers (#7860)
* Fail the gitlab job if we fail to upload the artifacts (#7861)
* [Azure Functions] Fix Azure Functions NuGet script for Linux and macOS (#7864)
* Add more cleanup to benchmarks (#7865)
* Benchmark improvements (#7868)
* Add benchmark for two scopes (#7869)
* Fix download artifacts link in logs. Improve logging. (#7870)
* Increase retries in Stack Exchange Submit traces test (#7875)
* Update .gitlab/one-pipeline.locked.yaml (#7876)
* Add SYS_PTRACE capabilities for core dumps (#7877)
* Add "Types should be sealed" analyzer (#7878)
* Stop testing .NET 8 on PRs (#7881)
* Fix (and extend) `AgentWriter` benchmark (#7882)
* Bump the gh-actions-packages group across 4 directories with 8 updates (#7888)
* Try to fix dependabot (#7895)
* [Test Package Versions Bump] Updating package versions (#7902)
* Add missing assembly for <.NET Core 3.1 (#7904)
* Only pull docker images if we need to (#7910)
* Encode changes to vendored code added in #7884 (#7913)
* Add data-streams-monitoring to CODEOWNERS file (#7915)
* Try to fix dependabot again (#7918)
* Bump the gh-actions-packages group across 3 directories with 5 updates (#7923)
* Generate GH tokens with dd-octo-sts for Windows macrobenchmarks (#7927)
* Fix release GitHub Actions (#7935)
* Fix usages of `new Tracer()` which are never cleaned up (#7938)
* add `CLAUDE.local.md` to `.gitignore` (#7945)


[Changes since 3.32.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.32.1...v3.33.0)

## [Release 3.32.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.32.0)

## Summary

- [Tracer] Fix orphaned spans in WCF traces
- [AWS Lambda] Add request-id as header to Lambda start/end invocation

## Changes

### Tracer
* Add process tags to client-side stats (#7791)

### CI Visibility
* Avoid allocating and preparing CI Visibility stuff in startup hot path (#7821)

### Debugger
* Add process tags to dynamic instrumentation snapshots (#7839)

### Serverless
* Respect baggage in Azure messaging integrations (#7818)
* [AWS Lambda] Add request-id as header to Lambda start/end invocation (#7835)
* Add `#nullable enable` and fix `NullReferenceException` in DynamoDB (#7849)

### Fixes
* Fix orphaned spans in WCF traces (#7842)

### Data Streams Monitoring
* Add process tags to DSM (#7775)

### Miscellaneous
* Add process tags to telemetry (#7780)
* [Docs] fix CLI commands to download logs from AAS apps (#7802)

### Build / Test
* Fix microbenchmark artifacts (#7816)
* Add testing for latest Microsoft.Extensions.Telemetry version (#7817)
* Fix broken CI when running tests against a specific sample (#7819)
* Publish native symbols in all DCs (#7828)
* Update .gitlab/one-pipeline.locked.yaml (#7836)
* Add support for VS 2026 to Nuke detection (#7843)


[Changes since 3.31.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.31.0...v3.32.0)

## [Release 3.31.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.31.0)

## Summary

* Add support for .NET 10
* Add support for `MongoDB.Driver` v3.5+

## Changes

### Tracer
* Use RuntimeHelpers.GetHashCode in IndexObject (#7678)
* Removing V1 tags class from AWS integrations (#7746)
* Add support for `MongoDB.Driver` v3.5+ (#7808)
* Compress telemetry payload (#7645)

### Continuous Profiler
* [Crashtracker] Add module path to frames (#7642)

### Serverless
* [Docs] Add Azure Functions architecture docs and PowerShell debugging tools (#7639)

### Fixes
* Fix null character termination in CString abstraction. (#7785)
* Add fix for persistent `Process.Start` version-conflict issue (#7789)
* Protect against null LoggingEvent and Properties in log4net (#7735)
* Fix `InvalidOperationException` in Baggage handling in Azure Functions (#7810)

### Build / Test
* Add support for .NET 10 GA (#7804)
* Improve execution benchmark comment post (#7570)
* Split `create_draft_release` worfklow into hotfix / normal (#7601)
* Limit Dependabot to 1 open PR for our integration bumps (#7675)
* [Test Package Versions Bump] Updating package versions (#7740)
* Bump the gh-actions-packages group across 3 directories with 5 updates (#7748)
* [ASM] Fix Asm benchmark and stop-reinitializing tracer (#7750)
* Improve aerospike sample to avoid timeouts (#7751)
* [Test Package Versions Bump] Updating package versions (#7757)
* Bump softprops/action-gh-release from 2.3.3 to 2.4.1 in the gh-actions-packages group across 1 directory (#7758)
* Fix (more) EventHubs flaky batch tests (#7768)
* Increase debugger serialize timeout for unit tests (#7769)
* Use `ScopedTracer` in tests (#7770)
* Fix RedirectInput test flakyness (#7771)
* Replace macos-13 with macos-14 in CI (#7778)
* Add partial trust/legacy CAS detection to dd-trace and dd-dotnet (#7779)
* Avoid exceptions in ProcessBasicChecksTests (#7781)
* Tweak CI variables (#7784)
* [Test Package Versions Bump] Updating package versions (#7794)
* Fix GRPC flaky tests. (#7800)
* [Test Package Versions Bump] Updating package versions (#7812)
* Cosmos DB partial integration testing (#7752)
* Dispose `ManualResetEventSlim` instances in tests (#7797)

### Miscellaneous
* Add `DD_AGENT_FEATURE_POLLING_ENABLED` setting (#7616)
* Add helper `DictionaryExtensions.SequenceEqual` (#7722)
* Improve exception redaction to handle Aggregate Exceptions better (#7754)
* [Docs] Small developer docs clean-up (#7799)
* [Logs] Fix OTLP Logs timestamp during serialization (#7814)
* Remove more `[PublicApi]` usages and unused code (#7786)
* Remove unused `PublicApiUsage` members (#7787)
* Skip sending unactionable performance counters log to telemetry (#7753)
* Repurpose `PublicApiAnalyzer` as `InternalForTestingAnalyzer`  (#7788)

[Changes since 3.30.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.30.0...v3.31.0)

## [Release 3.30.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.30.0)

## Summary

- [Tracer] Add support for Azure Event Hubs
- [Test Optimization] Add support for MSTest 4.x.x
- [OpenTelemetry] OTLP Logs API Support
- [Continuous Profiler] Performance improvements

## Changes

### Tracer
* [Tracer] Add Azure Event Hubs instrumentation  (#7620)
* [OTEL] OTLP Logs API Support (#7680)
* [Tracer] Add new process tags (#7651)
* small follow up on process tags (#7743)
* Removing Forgiven Nulls (#7745)
* Add fix for whitespace in exporter settings and metrics URL (#7747)
* Fix ad-hoc use of `TracerSettings` to use `MutableSettings` where appropriate (#7543)
* Fix calls to `IsIntegrationEnabled()`,  `IsErrorStatusCode()`, and `GetIntegrationAnalyticsSampleRate()` (#7544)
* Enforce that you can't update exporter settings to point to UDS on Windows (#7721)

### CI Visibility
* [Test Optimization] MsTest support updates (#7663)

### Continuous Profiler
* [Profiler] Perf improvements + cleanup (#7696)
* [crashtracker] Fix native and managed callstacks merge (#7703)
* [Profiler] Don't take tracer stable config notification when kill switch detected (#7705)

### Fixes
* Protect against `claimsPrincipal` being `null` (#7719)

### Build / Test
* [Config Registry] 1/5 Add gitlab step and json configuration file and yaml for doc (#7548)
* managed loader: refactor for testability, add unit tests (#7594)
* Update to .NET RC2 (#7659)
* [Test Package Versions Bump] Updating package versions (#7673)
* Run dsm-throughput macrobenchmarks on master push & schedule (#7686)
* Update `.gitignore` to ignore local Claude Code settings (#7691)
* Comment out new test agent on Windows (#7692)
* [Test Package Versions Bump] Updating package versions (#7693)
* Remove CodeQL workflow (#7701)
* [Test Package Versions Bump] Updating package versions (#7712)
* Update Linux VMs (#7718)
* [Test Package Versions Bump] Updating package versions (#7726)
* Split integration tests in groups (#7733)
* [Tracer] Fix EventHubs flaky batch test (#7734)

### Miscellaneous
* [onboarding] make `DD_DOTNET_TRACER_HOME` optional in managed loader (#7568)
* Revert "make `DD_DOTNET_TRACER_HOME` optional in managed loader (#7568)" (#7704)
* [Config registry] 2/5 Reorganize keys, split config keys and platform keys (#7688)
* [Docs] Improve docs on troubleshooting CI failures  (#7707)
* Add VBCSCompiler to exclude list (#7694)

[Changes since 3.29.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.29.0...v3.30.0)

## [Release 3.29.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.29.0)

## Summary

- [OTEL] Metrics API Support - Metrics Reader & OTLP Exporter (#7514)
- [Azure Functions] Add aas.site.kind tag to agentless logs (https://github.com/DataDog/dd-trace-dotnet/pull/7623)
- [Azure Functions] Skip instrumenting orchestrator functions (#7640)
- Various other fixes and improvements

## Changes

### Tracer
* Rebuild `MutableSettings` on dynamic config changes (#7525)
* Move `DefaultServiceName` to `MutableSettings` (#7530)
* Simplify `PerTraceSettings.GetServiceName()` (#7532)
* [PDB] Handle exception during opening a pdb file (#7573)

### CI Visibility
* [TestOptimization] Catch IOException on the Git folder discovery (#7658)

### Continuous Profiler
* [crashtracker/profiler] Notify profiler the application is crashing (#7657)

### Debugger
* [Dynamic Instrumentation] DEBUG-3695 Return correct RC apply details (#6890)
* [Dynamic Instrumentation] Skip some debugger tests on .NET 8 or greater (#7631)
* Minor fix in DynamicConfigurationManager update process (#7664)
* [Dynamic Instrumentation] DEBUG 3794 Stabilize snapshot enumerable serializing (#6910)
* [Dynamic Instrumentation] DEBUG-3959 Guard against undefined value expression (#7008)
* [Debugger Default-On] DEBUG-4341 Forward snapshots to debugger intake (#7388)
* [Dynamic Instrumentation] Ensure DI metric probe does not send automatic telemetry (#7621)
* [Dynamic Instrumentation] Remove reference types value property from snapshot (#7635)

### Serverless
* [Azure Functions] Add `aas.site.kind` tag to agentless logs (#7623)
*  [Azure Functions] Skip instrumenting orchestrator functions (#7640)

### Miscellaneous
* [OTEL] Metrics API Support - Metrics Reader & OTLP Exporter (#7514)
* [internal docs] Add CI troubleshooting documentation (#7634)
* [OTEL] Moves OTelMetrics Under OpenTelemetry.Metrics (#7638)
* Minor refactor and added tests for `DynamicConfigurationManager` (#7652)
* [OTEL] Vendoring OtlpGrpcExportClient And Enabling OTLP Metrics gRPC Tests (#7666)
* [Code Origin] Add debug logs to code origin for entry span (#7612)
* [Code Origin] Performance: Add Assembly Filter Caching for Code Origin (#7667)
* Small OpenTelemetry Metrics fixes and optimizations (#7632)

### Build / Test
* Optimize `AGENTS.md` with contextual load guidance (#7625)
* Bump timeit to v0.4.6 (#7647)
* Improve and simplify the microbenchmarks CI setup (#7613)
* Capture Exception when sending metrics (#7614)
* [Test Package Versions Bump] Updating package versions (#7617)
* Fix profiler_execution_benchmarks flakiness (#7622)
* Fix the code freeze action (#7626)
* Revert "[SINT-4157] sanitise ultimate-pipeline.yml" (#7627)
* Increase Docker run step resiliency for Profiler integration tests (#7629)
* [SINT-4157] sanitise ultimate-pipeline.yml (#7630)
* [Azure Functions] Add `Build-AzureFunctionsNuget.ps1` helper script for local developement (#7633)
* Update `CODEOWNERS` for consistent ownership of managed loader files (#7643)
* [Test Package Versions Bump] Updating package versions (#7644)
* Clone the prod dd-trace-dotnet microbenchmark branch for microbenchmarks (#7646)
* Fix CleanObjFiles job (#7648)
* [Test Package Versions Bump] Updating package versions (#7655)
* [OTEL] Switches OTLP Tests To dd-apm-test-agent Instead of MockTracerAgent (#7656)
* Fix nuget installer smoke tests (#7619)


[Changes since 3.28.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.28.0...v3.29.0)

## [Release 3.28.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.28.0)

## Summary

* [Tracer] Add Azure Service Bus instrumentation (#7413)
* [Tracer] add OTEL quartz autoinstrumentation (#7192)
* [Tracer] Add Azure Service Bus batching support  (#7553)
* [Test Optimization] Failed Test Replay (#7102)
* [AAP] Enable by default API Security Endpoints collection when appsec enabled (#7569)
* [Tracer] Fix for sending duplicate logs when using Agentless Logging in Azure Function host (#7383)
* [Code Origin] Disable code origin for exit spans (#7610)
* Revert "Revert "[Profiler] Make `timer_create`-based CPU profiler default (#7322)"" (#7578)

## Changes

### Tracer
* No longer forgive `spans.Array` from being `null` (#6878)
* Update Datadog.Sketches vendored code (#7299)
* [Debugger Default-On] DEBUG-3322 Debugger in-product enablement (#7366)
* Extract `MutableSettings` from `TracerSettings` (#7522)
* Protect against UriFormatException (#7550)
* Update the `ProfilerSettings` enablement to ignore SSI (#7557)
* [DI-EL] Add debug log in case evaluation result is null and it shouldn't be null (#7558)
* [SymbDB] Ignore canceled exception (#7572)
* [ER]- Fix ER system tests (#7576)

### CI Visibility
* [Test Optimization] Failed Test Replay (#7102)
* fix(ci): recycle stale ServicePoint connections (#7593)

### ASM
* [AAP] Enable by default API Security Endpoints collection when appsec enabled (#7569)

### Continuous Profiler
* [Profiler] Leverage new .NET 10 allocation sampling (#6930)
* [Profiler] Support Stable Config (#7287)
* Update profiler availability helper to assume Windows always sets the env var (#7555)
* [Profiler] Add Index to samples and build index vector for libdatadog (#7559)
* Revert "Revert "[Profiler] Make `timer_create`-based CPU profiler default (#7322)"" (#7578)

### Debugger
* [Debugger Default-On] DEBUG-4406 Support multi-config merging with priorities (#7536)
* [Debugger Default-On] Add debuger dynamic configurations keys (#7595)
* [Dynamic Instrumentation] Skip dynamic config test net8 (#7608)
* [Code Origin] Disable code origin for exit spans (#7610)

### Serverless
* [Azure Functions] Add Nuke targets to build local nuget for testing (#7537)

### Fixes
* Set "component" tag for ASP.NET (#6010)
* Fix for sending duplicate logs when using Agentless Logging in Azure Function host (#7383)
* Remove duplicate "public" APIs and `Internal` prefix/suffixes (#7546)
* Fix log directory location for managed code in Windows nano server (#7561)

### Miscellaneous
* Fallback to `OperationName` instead of `string.Empty` for ElasticSearch `ResourceName` (#5610)
* [tracing] add OTEL quartz autoinstrumentation (#7192)
* [Tracer] Add Azure Service Bus instrumentation (#7413)
* Add a code fix provider for invalid DuckType null checks (#7448)
* [OTEL] Metrics API Support - Collection Implementation (#7511)
* [Tracer] Add Azure Service Bus batching support  (#7553)
* [crashtracking] Change Crashtracking filtering default value (#7598)
* add `CLAUDE.md`, updates to `AGENTS.md` (#7602)
* Add performance, testing, logging, Azure Functions, and glossary to `AGENTS.md` (#7609)

### Build / Test
* Replace `code-freeze/action.yml` with `pr-status-updater/action.yml` (#6702)
* Build and run tests against .NET 10 RC 1 (#7499)
* [Test Package Versions Bump] Updating package versions (#7515)
* Remove the guards around M.D.SqlClient V4 in tests (#7541)
* Skip failing TraceAnnotationsTests in .NET 6.0 (#7551)
* Skip failing TraceAnnotationsTests in .NET 6.0 (#7552)
* Fix flakiness in the `TraceAnnotation` tests (#7554)
* Update CODEOWNERS (rename apm-sdk-api to apm-sdk-capabilities) (#7563)
* Fix smoke tests for nuget tool (#7564)
* Output MSBuild errors when publishing (#7566)
* Improve and simplify the microbenchmarks CI setup (#7571)
* [SINT-2273] update workflow steps (#7579)
* [SINT-4157] sanitise ultimate-pipeline.yml (#7582)
* Escape all paths in DownloadLibDatadog (#7583)
* exclude api keys from sample app logs (#7592)
* [SINT-4157] improve workflow (#7599)
* Bump the gh-actions-packages group across 2 directories with 5 updates (#7600)
* Mark FlakyRetriesWithExceptionReplay as flaky (#7603)
* Increase the Gitlab Build timeout (#7604)
* Update .gitlab/one-pipeline.locked.yaml (#7605)
* Revert "Improve and simplify the microbenchmarks CI setup" (#7606)


[Changes since 3.27.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.27.0...v3.28.0)

## [Release 3.27.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.27.0)

## Summary

Various bug fixes and optimizations. Includes fix for Runtime Metrics that could be missing and more accurate telemetry reporting.

## Changes

### Tracer
* Remove unused dynamic settings (#7487)
* Fix incorrect usages of TracerManager PerTraceSettings (#7488)
* Add additional compiler flags to allow `required` (#7501)
* Fix .NET 10 RC1 bugs (#7506)
* fix(telemetry): correct heartbeat interval calculation (#7507)
* Fix `ManualInstrumentationConfigSource` and introduce base type (#7508)
* Allow optimized creating of composite configuration source (#7509)
* Move partial flush settings from `ExporterSettings` to `TracerSettings` (#7516)
* fix: change Language value from '.NET' to 'dotnet' in trace headers (#7523)
* Hide problematic public APIs using `[EditorBrowsable]` (#7531)
* Add a Continuous Profiler availability check (#7534)

### ASM
* [AAP] Update waf version to v1.28.0 (#7494)
* [AAP] Update waf to v1.28.1 (#7524)
* [AAP] Test endpoint collection with APM tracing disabled (#7535)

### Debugger
* [Dynamic Instrumentation] Added native hot standby mode to support Remote Enablement and Stable Config (#7441)
* [Dynamic Instrumentation] Avoid async instrumentation if the type `AsyncMethodDebuggerInvokerV2` does not exist (#7513)

### Serverless
* [Azure Functions] bump `Datadog.Serverless.Compat` nuget package reference (#7497)

### Fixes
* More cleanup in native loader code (#7475)
* Fix dependabot again by allowing private feed access (#7480)
* [Tracer] Updating Statsd in RuntimeEventListener (#7512)

### Miscellaneous
* [OTEL] Metrics API Support - Configurations & Telemetry (#7420)
  * This feature is incomplete and still in development
* Simplify Windows benchmarks credential setup (#7498)
* Allow passing fallback values to `IntegrationSettingsCollection` (#7510)
* Add AGENTS.md file (#7539)

### Build / Test
* Timeout error installer_smoke_tests (#7468)
* Attempt to improve Kafka timeout flake in tests (#7474)
* Try fixing ASAN job crashes (#7476)
* Update Windows macrobenchmark tooling (#7481)
* Update Windows microbenchmark tooling (#7482)
* [Hands-off config] add integration test (#7483)
* [Test Package Versions Bump] Updating package versions (#7484)
* Check for errors when signing (#7490)
* Sign artifacts using 0.3.5 of the `dd wcs` tool (#7492)
* Decrease Nuke restore verbosity job (#7493)
* Decrease log level when uncompressing files in Nuke (#7496)
* Fix macos build (#7503)
* Mark kafkatests as flaky (#7505)
* Upload execution benchmark log files and cleanup (#7521)
* chore(CI): add ForceDebugRun variable for debug control system tests (#7528)
* Ensure `execution_benchmarks` download the profiler (#7529)
* Capture timeout exceptions in IAST tests (#7533)
* Fix the `verify_app_trimming_changes_are_persisted` job (#7542)


[Changes since 3.26.3](https://github.com/DataDog/dd-trace-dotnet/compare/v3.26.3...v3.27.0)

## [Release 3.26.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.26.0)

## Summary

Various bug fixes and optimizations.

## Changes

### Tracer
* Update build and testing to use .NET 10 preview 7 (#7170)
* chore: add logging for data pipeline status in TracerSettings (#7436)
* Use P/Invoke to call  `lstat` instead of shelling out to `stat` to retrieve the inode (#7453)
* [Native] Convert Rejitters vector to a fixed array (#7460)
* [Phase 1] chore(configuration): enable DataPipelineEnabled on AAS + Windows (#7464)

### ASM
* [AAP] Add Forwarded header as IP source (#7438)
* [AAP] Add "100.65.0.0/10" as a private IP range (#7461)
* [IAST] Fix GRPC IAST tests (#7485)
* [IAST] Delay dataflow creation (#7440, #7451, #7465)

### Continuous Profiler
* [Profiler] Make sure we generate a build-id using SHA-1 (#7449)
* [Profiler] Try fixing TSAN job (#7452)

### Serverless
* [Azure Functions] Restore files moved by in-process Azure Functions SDK (#7419)

### Fixes
* Support `final="true"` in NLog Logging rules for direct log submission (#7445)
* Extract the Managed DevOps pools names to variables (#7447)
* Update language used in native log messages (#7467)
* Remove `Samples.TraceAnnotations.VersionMismatch.NewerNuget` (#7469)
* Remove `Samples.CIVisibilityVersionMismatch` (#7471)
* Add parameter names to MongoDb `IBsonSerializerProxy.Serialize()` method (#7443)
* Fix GRPC instrumentation for BuildHttpErrorResponse. Enable integration tests. (#7457)

### Build / Test
* Use mock agent in exploration tests (#7431)
* [Test Package Versions Bump] Updating package versions (#7435)
* Use the global.json file to specify the .NET SDK version in GitHub Actions (#7442)
* Update Managed DevOps pools images (#7446)
* Remove smoke test image that won't work (#7450)
* [Test Package Versions Bump] Updating package versions (#7455)
* Bump the gh-actions-packages group across 2 directories with 2 updates (#7456)
* [Test Package Versions Bump] Updating package versions (#7458)
* Split dependabot files into separate projects (#7459)
* Bump actions/setup-dotnet from 4.3.1 to 5.0.0 in the gh-actions-packages group across 1 directory (#7463)
* Try to fix dependabot (#7466)
* Improve logging for `InstrumentationTests` and update dynamic code scenario (#7472)
* Fix typo in dependabot yaml (#7477)
* Fix dependabot again (#7478)

### Miscellaneous
* Consolidate bailout checks into native loader (#7462)
* [Native] Safer rejitter iterations (#7473)

[Changes since 3.25.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.25.0...v3.26.0)

## [Release 3.25.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.25.0)

## Summary

- Various bug fixes and optimisations

## Changes

### Tracer
* Implement "enahanced telemetry reporting" (#7360)
* Don't call `ToUpperInvariant` if we don't need to (#7393)
* Handle TypeLoadException when retrieving HostingEnvironment (#7417)
* Add missing `GetDictionary()` method to `ConfigurationBuilder` (#7421)
* More `ConfigurationBuilder` refactoring to avoid incorrect usages (#7422)
* [Tracer] fix: Re-use runtime metrics writer resources to limit memory growth (#7434)

### Continuous Profiler
* [Profiler] Make `timer_create`-based CPU profiler default (#7322)
* Revert "[Profiler] Make `timer_create`-based CPU profiler default (#7322)" (#7427)

### Debugger
* Disable debugger initialization if it's not enabled initially (#7398)

### Serverless
* [Azure Functions] Remove all Serverless Mini-Agent (SMA) code (#7389)

### ASM
* [IAST] Fix NRE in Native IAST ModuleInfo->GetFullName() (#7404)

### Fixes
* fix: Clean up small C# and C++ build warnings (#7363)
* chore: update malformed telemetry name (#7402)
* Get process start info variables safely (#7423)
* Fix null reference exception in proxy spans (#7428)

### Build / Test
* [CI] Creates PR Label Based Docker Image (#7337)
* [Test Package Versions Bump] Updating package versions (#7315)
* Include the target framework in our `InstrumentationTests` (#7347)
* Ignore rejit timeout errors in smoke tests and report a metric (#7370)
* fix: Make OTLP metrics snapshot testing more stable (#7374)
* Add final job for blocking merges of PRs (#7376)
* Fix debug symbol upload in release job (#7377)
* Fix Windows SSI release (#7379)
* Fix null ref type warning in Nuke (#7382)
* Fix creation of label-based artifacts for system tests (#7385)
* Filter our exit span from Azure Functions tests (#7391)
* Fix variable generation for `linux-arm64` unit tests (#7394)
* Add more alpine checks for native library (#7395)
* [Test Package Versions Bump] Updating package versions (#7396)
* Fix ASM WAF unit tests (#7397)
* [SINT-3848] 🔒 Pin GitHub Actions to specific SHA versions for enhanced security (#7400)
* Improve PR labelling and release note generation (#7401)
* [Native] Add native string unit tests (#7407)
* Add `Os`, `OsVersion`, and `Tfm` to CI flaky-smoke-test metrics (#7409)
* Scrape native tracer stats from logs in smoke tests and track in Datadog (#7410)
* Update `tracer_home_smoke_tests` stage to use MS hosted windows images (#7412)
* Enable runtime metrics for macrobenchmarks (#7414)
* Try to fix dynamic instrumentation tests (#7415)
* Make the `Instrumentation.cs` file owned by everyone (#7416)
* Try to fix more flake in fleet installer IIS tests (#7418)
* Bump the gh-actions-packages group across 1 directory with 5 updates (#7429)
* [Test Package Versions Bump] Updating package versions (#7430)

### Miscellaneous
* Fix minor warnings and issues and improvements (#7390)
* refactor(libdatadog): namespaces and file organization, error code and typo (#7405)
* Don't write debug logs to console for hands off config (#7392)
* chore(trace-exporter): disable data pipeline when SSI is enabled (#7386)
* [Service Disc] Change type layout to make it x86 safe (#7387)
* [HandsOff Config] Read sources from libdatadog (#7282)
* Refactor telemetry in `ConfigurationBuilder` (#7354)
* [Native] Added DBG macro that checks for IsDebugEnabled before logging a debug trace (#7406)
* refactor(libdatadog): error handling and trace exporter response management (#7411)

[Changes since 3.24.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.24.1...v3.25.0)

## [Release 3.24.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.24.0)

## Summary

- [Tracer] Logs injection for connecting logs with traces is enabled by default. To disable, set `DD_LOGS_INJECTION=0`
- [Tracer] Add support for latest S3 and MSTest packages
- [AAP] Add resource name to the collected endpoints
- [DSM] Flush DSM stats on Lambda Stop

## Changes

### Tracer
* Refactor the profiling configuration reading (#7303)
* Minor `IConfigurationSource` clean up (#7327)
* chore: clean up baggage span tags implementation (#7335)
* Update default value of DD_LOGS_INJECTION to true (#7336)
* Fix broken S3 integration (#7368)

### CI Visibility
* [Test Optimization] Support for MSTest v3.10 (#7343)

### ASM
* [AAP] Add resource name to the collected endpoints (#7317)
* [AAP] Add latest supported waf capabilities to RC (#7332)
* [AAP] Added WAF metrics. Reorganized other metrics to match RFC (#7356)
* [AAP] Update WAF ruleset to v1.15.0 (#7331)

### Debugger
* [Dynamic Instrumentation] DEBUG-3514 Refactor debugger code (#7304)
* Removes exception throwing during shutdown of dynamic instrumentation (#7375)

### Serverless
* DSMS-90: Flush DSM stats on Lambda Stop (#7054)

### Data Streams Monitoring
* Do not inject DSM legacy headers by default in "default enabled" mode (#7351)

### Build / Test
* Update xunit to latest, fix analyzer warnings, and update analyzer tests (#7280)
* Send Warm-up request in iisexpress integration tests (#7321)
* Update CODEOWNERS with SDK capabilities team as owners (#7328)
* Pre pull aerospike image (#7333)
* Remove CMake warning: jobserver unavailable: using -j1. Add `+' to parent make rule. (#7334)
* Fix typo in `create_draft_release` (#7338)
* Fix the signing of the fleet installer exe (#7341)
* Elaborate on Run failed description (#7344)
* Work around flake in the Couchbase 3 integration tests (#7357)
* Try to fix flake by using unique keys in StackExchange sample tests (#7359)
* Mark the OTLP metrics test as `[Flaky]` (#7369)
* Fix more flake in the IIS fleet smoke tests (#7372)
* Don't test Aerospike.Client 8.1.0 on .NET 6 or 7 (#7349)

### Miscellaneous
* Cache response in order to avoid unnecessary deserializations (#7320)
* Add Stats on EnqueueRequestRejitForLoadedModules (#7340)
* Include `telemetry_forwarder.exe` in the Windows SSI OCI images (#7342)
* Update the configuration key for controlling managed activation (#7350)

* Update libdatadog to 20.0.0 (#7358)


[Changes since 3.23.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.23.0...v3.24.0)

## [Release 3.23.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.23.0)

## Summary

- [Tracer] Baggage tags are automatically added as span tags
- [Tracer] Fix resource-based sampling for ASP.NET Core
- [Test Optimization] Various fixes for commit info and codeowners
- [Test Optimization] Fix crash with Allure.Xunit
- [IAST] Fix potential crash on `ReadOnlySpan<>` `string.Concat()` methods

## Changes

### Tracer
* feat(baggage): adding baggage to span tags (#7020)
* Swap disposal ordering of inferred span (#7293)
* Add `[MethodImpl(MethodImplOptions.NoInlining]` to all our instrumented APIs in Datadog.Trace.Manual (#7302)
* Refactor `TraceSampler` to separate building from evaluation (#7311)
* Avoid generating resource name that will be thrown away if it's not required (#7312)
* Fix resource-based sampling for ASP.NET Core (#7316)

### CI Visibility
* [Test Optimization] Retrieve head commit info (#7285)
* [Test Optimization] Add codeowners and test source file tag at suite level (#7295)
* [Test Optimization] Fix base branch SHA usage (#7300)
* [Test Optimization] Avoid crashing on Allure.Xunit usage (#7305)

### ASM
* [AAP] Update WAF to v1.27.0 (#7330)

### Continuous Profiler
* [Profiler] Use ringbuffer with timer create (#7066)

### Fixes
* [IAST] Remove troublesome string.Concat overloads with ReadOnlySpan<char> (#7318)

### Miscellaneous
* Set default timeout for Trace Exporter to 15s. (#7252)
* [OTEL] OTLP Metrics Exporter POC (#7138)
* [Test Package Versions Bump] Updating package versions (#7279)
* [Profiler] Add vcpkg setup for build (#7292)
* Ensure file_opened_ is getting updated when rotating (#7296)
* Bump rejit timeout to 200ms (#7301)

### Build / Test
* Filter connection header in flaky tests (#7290)
* Remove global state to try to fix flake (#7291)
* Improve repeatability & precision of throughput tests on Linux & ARM (#7268)
* More fixes for do-not-merge (#7274)
* Update the Windows test agent to latest (#7275)
* Fix potential deadlocks in `IisFixture` process code (#7281)
* [Profiler] Fix and bump timeitsharp (#7294)
* Fix debug symbol upload in release (#7297)
* Additional test that requires HTTP FP connection header scrubbing (#7306)
* Bump timeitsharp to v0.4.5 (#7308)
* Avoid using GITHUB_TOKEN for pr creation (#7310)
* Fix octo sts trust policy subject (#7313)
* Write `DD_LOGGER_` logs to a separate un-checked location (#7323)
* Add note about MergeQueue (`/merge`) to PR template (#7329)


[Changes since 3.22.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.22.0...v3.23.0)

## [Release 3.22.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.22.0)

## Summary

- [Azure Functions] Support for Azure Functions is GA
- [Azure Functions] Optimized support for Azure Functions with the `Datadog.AzureFunctions` NuGet package
- [TestOptimization] Add support for `pr.number` and additional CI variables
- [TestOptimization] Add support for `xunit.v3` version 3.x.x
- [Data Streams Monitoring] Initial support for the default experience

## Changes

### Tracer
* Integrations: Disable AWS Kinesis injection when the integration is disabled (#7239)
* Refactor `SpanContextInjector` and `SpanContextExtractor` and improve tests (#7258)

### CI Visibility
* [TestOptimization] Update the CI Environment Values parser (#7242)
* Add support for `xunit.v3` v3 (#7245)
* [Test Optimization] Add pr.number tag to Github provider (#7262)

### ASM
* [AAP] Update WAF to V1.26 (#7216)

### Continuous Profiler
* [Profiler] Add ringbuffer (#7025)

### Debugger
* Reduce log level for `ConcurrentAdaptiveCache` capacity (#7213)

### Serverless
* [Serverless] Remove "preview" version suffix from `Datadog.AzureFunctions` (#7229)
* [Azure Functions] Bump `Datadog.Serverless.Compat` package reference version (#7238)
* [Azure Functions] Fixes, refactoring, and clean-up (#7256)
* [Azure Functions] Ignore additional URLs in outgoing HTTP client requests (#7271)
* [Azure Functions] Fix operation name (#7272)
* [Serverless] add serverless teams as co-owners on additional files (#7273)
* [Serverless] GA nuget package `Datadog.AzureFunctions` (#7283)

### Miscellaneous
* Add documentation on how to perform a major version update (#7152)
* [IAST] Added compatibility for stable config (#7164)
* Only enable Schema extraction when DSM explicitly enabled (#7175)
* remove redundant dependency check for dynamic assemblies (#7222)
* Bump libdatadog from 19.0.1 to 19.1.0. (#7232)
* feat: add injection metadata fields to telemetry forwarder (#7237)
* DSM default state reversal (#7244)
* chore: add malformed baggage header telemetry (#7254)
* Fix SSI injection telemetry (#7288)
* Increase rejit timeout from 100ms to 150ms (#7289)
* Add agent response handling to native interop (#7201)
* Prevent and remove double-disposal in `DiscoveryService` and `RemoteConfigurationManager` (#7240)
* Use `TrySetResult` instead of `SetResult` (#7265)

### Build / Test
* Activate runtime metrics by default on CI (#7017)
* Alternative approach to fixing flaky DSM Kafka tests (#7211)
* [Test Package Versions Bump] Updating package versions (#7215)
* Add `[Flaky]` attribute to `EnumerateAssemblyReferencesTest` (#7219)
* Use `ScopedTracer` in more places (#7220)
* Bump timeitsharp to 0.4.1 (#7221)
* Disable legacy Gitlab exec in order to fix jobs failing with green status (#7223)
* Add snapshot tests to document the symbols we depend on in alpine and native loader (#7224)
* Stop building the native loader twice on macos (#7225)
* Bump timeitsharp to 0.4.2 (#7226)
* Only download samples for the framework that we're testing (#7227)
* Check for errors in the libdatadog log files (#7231)
* ci: update one pipeline reference (#7233)
* Update smoke tests for `debian:trixie` (#7234)
* Fix the log check error (#7235)
* Bump timeitsharp to v0.4.3 (#7236)
* Add xunit.runner.json to Datadog.Trace.IntegrationTests (#7241)
* [Test Package Versions Bump] Updating package versions (#7243)
* [Tracer/Profiler] Publish .NET Windows Native symbols (#7246)
* Fix smoke tests (#7247)
* Fix execution benchmarks (#7248)
* Fix fleet smoke tests... again (#7250)
* Add retry for build of unit tests on arm64 (#7259)
* Refactor the debug symbols folder setup (#7263)
* Mark some debugger tests flaky (#7264)
* Add a `do-not-merge action` to block merging (#7266)
* Fix the do-not-merge action (#7267)
* Revert "[Serverless] Remove "preview" version suffix from `Datadog.AzureFunctions` (#7229)" (#7278)


[Changes since 3.21.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.21.0...v3.22.0)

## [Release 3.21.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.21.0)

## Summary

- [Tracing] Add support for NLog 6.x.x
- [Test Optimization] Improve the CodeOwners parser
- [Data stream Monitoring] Various fixes for Kinesis, SQS, SNS, and RabbitMQ integrations
- [Serverless] Add preview support for [Datadog.AzureFunctions](https://www.nuget.org/packages/Datadog.AzureFunctions/3.21.0-preview#readme-body-tab) NuGet package

## Changes

### Tracer
* Add support for NLog 6.0 (#7131)
* Show correct `agent_uri` path in startup log for named pipes (#7199)
* Try removing exceptions from the shutdown path (#7200)
* Use non-BOM version of `Encoding.UTF8` in Libdatadog interop code (#7204)
* feat(libdatadog-logger): integrate libdatadog logging (#7075)

### CI Visibility
* [Test Optimization] Improve the CodeOwners parser (#7155)

### ASM
* [AAP] Report ASM RC status to Telemetry Config (#7141)
* [AAP] Send WAF config errors to Telemetry Logs (#7142)

### Continuous Profiler
* Don't load the profiler on arm64 (#7169)
* [Profiler] Remove ssi telemetry (#7176)
* [Profiler] Protect against thread abort (#7187)

### Debugger
* [Exception Replay] Groundwork to support Test Optimization (#7085)
* [Dynamic Instrumentaiton] Marking instrumentation as failure if IsReEntryField is absent (#7188)
* [Dynamic Instrumentation] Reducing noisy log lines (#7198)

### Serverless
* Add new `Datadog.AzureFunctions` nuget package (#7111)
* [Serverless] Update nuget package reference (#7203)
* Add support for writing managed logs to the console (stdout) (#7160)

### Fixes
* fix: Handle both SQS StringValue and SNS BinaryValue in context extraction (#7205)

### Build / Test
* [Profiler] Fix flacky tests (#7161)
* Adding Throughput Test for Kafka & DSM (#7133)
* ServiceBus.Minimal.Rebus SQL connection error (#7146)
* [Test Optimization] Remove impacted tests backend tests (#7151)
* [Test Package Versions Bump] Updating package versions (#7156)
* Fix test InitializesTracerWhenTracingIsDisabled Flakiness (#7163)
* Bump the gh-actions-packages group across 2 directories with 3 updates (#7166)
* Add retry to smoke crash tracking tests (#7172)
* Remove all-green jobs (#7173)
* Fix github token usage (#7174)
* Try to fix flaky IIS fleet-installer tests (#7177)
* Explicitly disable debug mode as required (#7178)
* Send Skip code in MinimalRebus DDBB error (#7179)
* Fix release process by removing check for SSI artifacts (#7180)
* Add workaround for messed up execution_benchmark results (#7181)
* Make sure we can override the `DD_PROFILING_ENABLED` value in smoke tests (#7184)
* Remove duplication in system-tests (#7185)
* [Test Package Versions Bump] Updating package versions (#7186)
* Try to fix flaky tests that use `FileSystemWatcher` (#7189)
* Fix potential flake in crash-tracking tests for chiseled containers (#7190)
* Revert "Fix test InitializesTracerWhenTracingIsDisabled Flakiness (#7163) (#7191)
* Fix more flake in the Fleet-installer IIS snapshot smoke tests (#7196)
* Retry building unit tests (#7207)
* Reinstate `[Flaky]` attribute (#7208)
* Skip SqlServer tests if they flake due to a connection issue (#7210)

### Miscellaneous
* Deduce StreamName from StreamARN for Kinesis when StreamName not provided (#7134)
* Lower Case DSM RabbitMQ has_routing_key (#7137)
* Ignore compiled `cshtml` DLLs from telemetry (#7212)
* [fleet installer] Remove the global instrumentation commands (#7182)


[Changes since 3.20.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.20.1...v3.21.0)

## [Release 3.20.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.20.0)

## Summary

- Fix AWS S3 DeleteBucket integration (#7118)
- Fix protobuf instrumentation error on versions < 3.13 (before Aug 14 2020) (#7108)
- [Tracer] Capturing GraphQL Errors With SpanEvents (#6899)
- Avoid using AsyncManualResetEvent in DSM stats processing (#7027)
- Add fix for race condition in `InitResult` (#7121)

## Changes

### Tracer
* Avoid using AsyncManualResetEvent in DSM stats processing (#7027)
* Fix AWS S3 DeleteBucket integration (#7118)
* Update service discovery check (#7122)
* Improve CharSlice allocations (#7127)
* Disable data pipeline if libdatadog is not available (#7128)
* use manual instead of unknown (#7143)
* Check for incorrect values in Manual assembly (#7144)
* Don't write native loader logs when bailing out in Windows SSI (#7147)

### ASM
* [AAP][ApiSec] Add response body parse switch in API Security (#7095)
* Add fix for race condition in `InitResult` (#7121)

### Fixes
* [AAP] Reduce waf config diagnostics log levels (#7094)
* Fix log4net tests to account for new process span to check for Android (#7104)
* Fix protobuf instrumentation error on versions < 3.13 (before Aug 14 2020) (#7108)
* Create a `StringUtil` helper for correct nullable annotations on `string.IsNullOrEmpty` (#7119)
* Silently ignore empty user ids. (#7150)

### Miscellaneous
* [Tracer] Capturing GraphQL Errors With SpanEvents (#6899)
* [Test Optimization] Remove impacted tests backend implementation (#6901)
* Fix null reference exception (#7077)
* [Test Package Versions Bump] Updating package versions (#7090)
* Update libdatadog to v19.0.0 (#7105)
* Add global tracing command to FleetInstaller.exe (#7110)
* Avoid `dlclose` on glibc 2.34-2.36 (#7125)
* [Test Package Versions Bump] Updating package versions (#7126)
* Update .gitlab/one-pipeline.locked.yaml (#7129)
* Update libdatadog to v19.0.1 (#7139)
* [Docs] Fix Readme BuildAndRunOsxIntegrationTests sample (#7148)

### Build / Test
* Grpc legacy flaky test (#7096)
* Do not save system-tests/agent image (#7106)
* Minor updates for libdatadog data pipeline changes (#7115)
* Try update `ProcessHelper` to fix flakiness (#7116)
* Add `-ApiVersion` Nuke parameter for specific NuGet version testing (#7117)
* Remove flaky datapipeline tests (#7124)
* Wait for config sent in Metastruct tests (#7130)
* Replace "manual" retries with buit-in flaky retry (#7132)
* Update one pipeline reference (#7135)
* Add bailout scenario to execution time tests (#7136)
* Move trimming file into buildTransitive (#7140)
* Replacing Thread.Sleep usage in async methods (#7145)
* Fix missing sync to async changes (#7157)


[Changes since 3.19.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.19.0...v3.20.0)

## [Release 3.19.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.19.0)

## Summary

- Fix recursive visibility error in duck typing (#7087)
- Fix NullReferenceException in Rabbit. (#7083)
- Fix exception when closing a `Span` with null `ServiceName` (#6748)
- [Test Optimization] Improve git commands (#7050)
- [Profiler] Enable GC CPU consumption and thread lifetime features (#7045)
- [Dynamic Instrumentation] DEBUG-4063 Add WCF support for dynamic span tags (#7097)- 

## Changes

### Tracer
* [Tracer] Add sampling tags during serialization (#5360)
* [tracer] fix exception when closing a `Span` with null `ServiceName` (#6748)
* chore(telemetry): track whether tracing was enabled via ssi (#6938)
* Fix `ErrorSkipTelemetry` by changing primary file logger to sub-logger config (#7049)
* chore: disable data pipeline by default (#7055)
* fix(trace-exporter): add error handling when releasing handles in ErrorHandle, TraceExporter, and TraceExporterConfiguration (#7061)
* Fix recursive visibility error in duck typing (#7087)
* [Dynamic Instrumentation] DEBUG-4063 Add WCF support for dynamic span tags (#7097)

### CI Visibility
* [Test Optimization] Improve git commands (#7050)

### ASM
* Fix IAST DDBB flaky unit tests (#6958)
* [AAP] Update waf version to v1.25.1 (#7079)

### Continuous Profiler
* [Profiler] Add DD_PROFILING_HTTP_ENABLED env var configuration (#6993)
* [Profiler] Enable GC CPU consumption and thread lifetime features (#7045)

### Debugger
* [Dynamic Instrumentation] DEBUG-3961 Enable SymDB by default (#7012)

### Fixes
* Update list of processes excluded from instrumentation (#6599)
* fix(trace-exporter): use universal osx binaries for libdatadog (#7058)

### Miscellaneous
* feat(trace-exporter): setup boilerplate for data-pipeline integration (#6314)
* [Test Package Versions Bump] Updating package versions (#6988)
* [Tracer] Service discovery integration (#7014)
* Delete empty commontags interface (#7060)
* Set `DD_TRACING_ENABLED=tracing` for IIS based SSI (#7068)
* [Test Optimization] Add support for MSTest 3.9.x (#7070)
* Don't fail the IIS instrumentation installation if IIS is not available (#7071)
* Refactoring to support DSM default state (#7082)
* Fix NullReferenceException in Rabbit. (#7083)
* Fix error in DefaultModelBindingContext (#7086)
* Fix Exception in AspNetMvcIntegration (#7092)

### Build / Test
* Check for nested Aggregate exceptions in CouchBase tests (#7029)
* Reduce the number of places we explicitly set the version in projects (#7031)
* Bump the gh-actions-packages group across 2 directories with 3 updates (#7036)
* Mark some instrumentation tests flaky (#7038)
* Add retries to build stages (#7039)
* Add flaky attribute to AssemblyResolveMscorlibResourcesInfiniteRecursionCrashSmokeTest.NoExceptions (#7040)
* Do not run Datadog Static Analyzer on PR from dependabot (#7041)
* Fix bug in `dd-dotnet`'s `ExporterSettings` (#7044)
* Add explicit docker pull to system tests stage (#7046)
* Update all Green job to the latest version (#7048)
* Fix noop pipeline (#7052)
* Print the generated snapshot in case of failures (#7056)
* Retry cloning branches. (#7057)
* Add `--version` and `available-commands` to FleetInstaller.exe (#7063)
* Fix system tests (#7064)
* test(trace-exporter): enable UDS transport test for .NET Core 3.1 or greater (#7073)
* Allow unsigned commits from specific workflows (#7074)
* Fix the system-tests parametric tests (#7076)
* Replace fine-grained token usage with app token (#7091)
* Mark Span ID generation tests as flaky (#7098)
* Bump one pipeline version (#7100)


[Changes since 3.18.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.18.0...v3.19.0)

## [Release 3.18.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.18.0)

## Summary

* Add support for async Oracle DB commands
* Add support for Microsoft.Extensions.Telemetry v9.5.0
* Various bug fixes

## Changes

### Tracer
* Differentiate between error states in logs (#7030)

### ASM
* [AAP] Update waf value obfuscation default regex value (#7004)
* [AAP] Update waf to v1.25.0 (#7005)

### Fixes
* Ensure that there is an ActiveScope for AWS SDK Http integration (#7013)
* Fix Microsoft.Extensions.Telemetry logging integration for 9.5.0 (#6989)
* Fix a `NullReferenceException` in AWS SDK `RuntimePipelineInvokeAsyncIntegration` (#7019)
* fix: enable retries on failure due to script error (#7022)
* Fix support for async Oracle DB commands (#7034)
* [Code Origin] DEBUG-3935 Fix type handle mismatch when resolving attribute type (#6994)

### Miscellaneous
* Add `net8.0` and `net9.0` to trimming nuspec (#6983)
* Add `ILogger.ErrorSkipTelemetry()` to exclude certain logs from telemetry (#7028)

### Build / Test
* Update Microsoft.Azure.Functions.Worker.Sdk to 2.0.3 (#6996)
* Pre-install the .NET SDK in Windows CI runners (#7001)
* Fix timeout exception (#7007)
* Add timeouts and retries to `LiveDebuggerTests` when debugger is disabled (#7010)
* Allow specifying `SampleName` filter and comprehensive version testing (#7015)
* Revert "Benchmarks: Update microbenchmarks to customize BenchmarkDotNet command line arguments" (#7016)
* Update Microsoft.Azure.Functions.Worker.Sdk to 2.0.4 (#7018)
* Replace DownloadPipelineArtifact by a pipeline step (#7021)
* Skip flaky debugger tests on x86 (#7023)
* Streamline release process by not explicitly creating a tag in `create_draft_release.yml` (#7024)
* Mark a couple of tests as flaky (#7026)


[Changes since 3.17.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.17.0...v3.18.0)

## [Release 3.17.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.17.0)

## Summary

* [Tracer] Add support for AWS SDK v4.0
* [Tracer] Fix resource-based sampling for ASP.NET spans in IIS
* [Tracer] Automatically disable Kafka header injection for unsupported brokers
* [Test Optimization] Fixes for Impacted Tests and Attempt To Fix
* [ASM/IAST] Improve sampling behaviour for vulnerability detection and schema extraction

## Changes

### Tracer
* Add support for AWS SDK v4.0 (#6929)
* [Tracer] Fix resource-based sampling for `ASP.NET` spans in IIS (#6936)
* Fix: change `cmd.component` to `component` for process spans (#6969)

### CI Visibility
* [Test Optimization] Add missing provider's environment variables. (#6956)
* [Test Optimization] Attempt to fix from v2 to v4 (#6963)
* [dd-trace] Improved GAC commands (#6995)
* Fix exit code from `GacUninstallCommand` when the assembly is not in the GAC (#7003)

### ASM
* [ASM] Disabled sampling in API Sec schema extractor in Standalone mode (#6957)
* [IAST] New sampling mechanism (#6971)

### Continuous Profiler
* [Profiler] Provide exact minor.build version information for .NET Framework applications (#6974)
* [Profiler] Refactor sample transformation (#6975)

### Dynamic Instrumentation
* [Dynamic Instrumentation] DEBUG-3796 Fix rate limiting for probes that don't have limit (#6921)

### Fixes
* Protect against null ref in W3CTraceContextPropagator.cs (#6991)
* Add tests for manual injection/extraction and guard invalid implementations (#6998)
* Disable Kafka header injection when brokers return unknown error (#6945)

### Build / Test
* Fix Debugger Windows integration tests not running (#6754)
* Remove throughput tests (#6790)
* Speed up Serilog, Grpc, and RabbitMq tests (#6894)
* Remove Benchmark stages (#6895)
* Remove `isBenchmarksOnlyBuild` from the pipeline (#6897)
* Remove `package_linux` as a dependency of `integration_tests_linux` (#6911)
* Avoid SystemDataSqlClientTests flaky tests (#6912)
* Delete pipeline monitor (#6913)
* Bump the gh-actions-packages group across 3 directories with 10 updates (#6915)
* Remove deprecated field in `datadog-static-analyzer-github-action` (#6916)
* [Test Package Versions Bump] Updating package versions (#6917)
* Update test projects and samples to target .NET Framework 4.8 (#6922)
* Fayssal/update bp infra (#6924)
* Include ASM integration tests only when ASM files or critical files have changed (#6927)
* Use DataDog/ensure-ci-success instead of wechuli/allcheckspassed (#6931)
* Make various tweaks to pipeline (#6932)
* Set CI variables to increase performance (#6933)
* rewrite GenerateSpanDocumentation using roslyn to parse the files (#6937)
* Update Windows Gitlab Runner AMI to v2 fleet (#6940)
* Bump the gh-actions-packages group across 3 directories with 6 updates (#6944)
* arm64 coredump debugging using docker (#6946)
* Fix arm64 SQL server not found flaky tests (#6948)
* Use a curled version of the dotnet-install script (#6949)
* Update Microsoft.Azure.Functions.Worker.Sdk to 2.0.2 (#6950)
* [Test Package Versions Bump] Updating package versions (#6953)
* use 2 hours for "all green" check (#6954)
* Explicitly end crashtracking job that hangs (#6955)
* Update Windows to hosted managed DevOps pool (#6960)
* Update Linux x64 to hosted managed DevOps pool (#6966)
* Auto-delete hotfix branches (#6970)
* Improve batching of system tests (#6976)
* Try to work around crash tracking errors (#6977)
* Switch remaining scale sets to the managed devops pools (#6978)
* Fix typo in universal build definition (#6979)
* Benchmarks: Disable Benchmarks.OpenTelemetry.Api from running in the `RunBenchmarks` Nuke build target (#6980)
* Avoid gitlab jobs failing due to timeouts or interruptions (#6981)
* Fix a couple of bugs on the instrumentation generator (#6985)
* Benchmarks: Update microbenchmarks to customize BenchmarkDotNet command line arguments (#6990)
* Remove scheduled SSI run (#6999)
* Skip LineProbeUnboundProbeBecomesBoundTest because is too flaky (#7000)
* Use custom test framework in the debugger integration tests (#7002)
* Add new benchmark projects to microbenchmark OpenTelemetry Tracing APIs (#6968)

### Miscellaneous
* Product mask support for DSM (#6961)
* [DBM] Do not log a debug message when setting `context_info` (#6967)
* chore: update libdatadog to version 18.0.0 and hash values (#6941)
* Revert "Revert Load the tracer/profiler after guardrails checks" (#6959)
* Revert 'Reapply "Revert Load the tracer/profiler after guardrails checks" (#6959)' (#6986)
* Add debug output to crashtracking (#6973)
* Allow disabling remote config management explicitly (#6942)

[Changes since 3.16.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.16.0...v3.17.0)

## [Release 3.16.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.16.0)

## Summary

- [IAST] Add support for .NET 9 `ReadOnlySpan<T>` overloads for `string`  manipulation
- [IAST] Change cookie filter default value to avoid flooding
- [Continuous Profiler] Add WaitHandle wait duration profiling
- [Continuous Profiler] Fix possible shut down crash scenarios
- [Exception Replay] Added support for top-most failing local root span

## Changes

### Tracer
* [Tracer] update sampling formula (#6866)

### ASM
* [ASM] Removed unneeded rewrite PInvoke call for ASM (#6914)
* [IAST] Add support for Dotnet 9 ReadOnlySpan String overloads (#6846)
* [IAST] Change cookie filter default value (#6889)
* [IAST] Iast Aspects logs refactor (#6888)

### Continuous Profiler
* [Profiler] Implement WaitHandle wait duration profiling (#6426)
* [Profiler] Bump libdatadog to v17.0.0 (#6805)
* [Profiler] Fix timer_create bug (#6811)
* [Profiler] Fix short lived threads scenario (#6864)
* [Profiler] Fix missing http profiler in profiler_list tag (#6865)
* [Profiler] Remove logs in buggybits if needed (#6898)
* [Profiler] Fix IpcServer for .NET Framework (#6903)
* [Tracer] Fix possible crash in ContextTracker on shutdown (#6893)

### Debugger
* [Exception Replay] Added support for top-most failing local root span + Communicating failure to capture errors (#6859)

### Fixes
* Remove not required samples (#6862)

### Miscellaneous
* Add readme for MacOS development (#6018)
* Add documentation around Xunit.Combinatorial (#6880)
* [Dynamic Instrumentation] DEBUG-3492 Remove duration from non method snapshots (#6735)
* Revert "[Dynamic Instrumentation] DEBUG-3492 Remove duration from non… (#6902)

### Build / Test
* Bump Microsoft.Azure.Functions.Worker.Extensions.Http from 3.2.0 to 3.3.0 in /tracer/test/test-applications/azure-functions/Samples.AzureFunctions.V4Isolated (#6605)
* Add `Xunit.Combinatorial` for Combinatorial/Pairwise testing (#6847)
* Add traits to exclude tests that will not run anyway (#6858)
* Fix build warnings in debugger and ASM samples (#6867)
* [Test Package Versions Bump] Updating package versions (#6874)
* Expand ownership of Version Bump related files (#6877)
* Add "all-green" job to enfore green CI policy (#6879)
* [CI] Use public symbol org API KEY (#6881)
* Update to use `9.0.203` of the .NET SDK (#6883)
* Don't run throughput tests on PRs (#6884)
* Dump the docker compose logs to try to see what's going on (#6886)
* Adds a "flaky" attribute, that we can use to automatically retry flaky tests (#6891)
* Fix Couchbase flaky tests (#6892)
* Use code owners in build variable generation (#6896)
* [Test Package Versions Bump] Updating package versions (#6900)
* Try to fix flake in building runner tool (#6905)
* Use mirrored, latest, image in GitLab build (#6906)
* Update Serverless teams in `CODEOWNERS` (#6918)


[Changes since 3.15.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.15.0...v3.16.0)

## [Release 3.15.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.15.0)

## Summary

- Add an inferred span to represent AWS API Gateway (https://github.com/DataDog/dd-trace-dotnet/pull/6624)
- Add V2 of the Event Tracking SDK for ASM (https://github.com/DataDog/dd-trace-dotnet/pull/6760)
- Add support for Datadog SpanEvents (https://github.com/DataDog/dd-trace-dotnet/pull/6769)
- Add support for DynamoDB Span Pointers for Update Item and Delete Item (https://github.com/DataDog/dd-trace-dotnet/pull/6775)
- Collect detected endpoints in Kestrel for API Security (https://github.com/DataDog/dd-trace-dotnet/pull/6733)
- Add `code.origin` for entry spans in Dynamic Instrumentation
- Restore Google.Protobuf instrumentation (https://github.com/DataDog/dd-trace-dotnet/pull/6826)
- Fix edge case with loading instrumentations (https://github.com/DataDog/dd-trace-dotnet/pull/6815)
- Disable instrumentations when an integration throws a `MissingMethodException` (https://github.com/DataDog/dd-trace-dotnet/pull/6807)

## Changes


[Changes since 3.14.3](https://github.com/DataDog/dd-trace-dotnet/compare/v3.14.3...v3.15.0)

## [Release 3.14.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.14.0)

## Summary

* [Database Monitoring] Propagate context for some stored procedures

## Changes

### Misc
* [Database Monitoring] Propagate context for some stored procedures (#6799)

### Build / Test
* [R&D Week Profiling] Add tests for sync over async scenarios (#6763)
* Download and Copy libdatadog binaries for Data-Pipeline integration (#6777)


[Changes since 3.13.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.13.0...v3.14.0)

## [Release 3.13.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.13.0)

## Summary

- Fix RabbitMQ V7+ headers being overwritten (thanks @johang88)!
- Update the default value of `DD_TRACE_128_BIT_TRACEID_LOGGING_ENABLED` to `true`
- Fix `Microsoft.Extensions.Telemetry` logging integration in `9.3.0`
- [Test Optimization] Flaky Test Management feature 
- Temporarily remove instrumentation for Protobuf Schema tagging

## Changes

### Tracer
* [Tracing] Update the default value of DD_TRACE_128_BIT_TRACEID_LOGGING_ENABLED to true  (#6751)
* [Tracer] Fix Rabbitmq7 header injection overwrites user supplied basic properties [from external PR #6730] (#6753)
* Fix Microsoft.Extensions.Telemetry logging integration in 9.3.0 (#6773)
* Refactor RabbitMQ test sample (#6778)
* Clarify doc comment for DD_TRACE_128_BIT_TRACEID_LOGGING_ENABLED (#6791)
* fix: container ID prefix in metadata and related tests (#6793)

### CI Visibility
* [Test Optimization] Flaky Test Management feature (#6740)
* [Test Optimization] Add missing `test_session` metric (#6776)

### ASM
* [ASM] Fix IAST Grpc DotNet flaky test (#6772)

### Continuous Profiler
* [Profiler] Change profiler to use the libdatadog dynamic library instead (#6301)

### Debugger
* Skip the failing debugger tests (#6755)

### Serverless
* Add AWS Lamda testing for .NET 9 (#6779)

### Fixes
* [BUG]: RabbitMQ Basic Properties overwritten to default values (#6723)
* Fix: Rabbitmq7 header injection overwrites user supplied basic properties (#6730)
* Remove instrumentation for Protobuf Schema tagging (#6792)

### Build / Test
* Fix dependabot configuration for gh-actions-packages group (#6696)
* [IAST] LDAP flakiness fix (#6706)
* [fleet installer] Add some integration tests (#6714)
* [Test Package Versions Bump] Updating package versions (#6732)
* [CI] Stop running windows throughput tests (#6752)
* Remove profiler throughput tests and bump timeouts (#6757)
* feat: add dev container for consistent development environment (#6761)
* [Benchmarks] Migrate linux throughput tests (#6765)
* ssi tests onepipeline (#6767)
* Remove graphql scenarios from CI system tests (#6768)
* Pin github actions to sha (#6774)
* Disable the merge queue (#6780)
* Update dependabot to scan composite actions (#6784)

### Miscellaneous
* [fleet installer] Try to fix Gac Installer issue when older versions are already installed (#6715)
* add kafka topic to messaging.destination.name tag (#6758)
* [fleet installer] Split the `install` command in two (#6766)
* [fleet installer] Update logging for fleet installer (#6782)


[Changes since 3.12.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.12.0...v3.13.0)

## [Release 3.12.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.12.0)

## Summary

* Fix `NoWarn` overriding in Datadog.Trace and Datadog.Trace.Trimming NuGet packages
* [Tracer] Add support for S3 tracing using span links
* [Test Optimization] Add support to xUnit v3 2.x.x
* [ASM] Add support for standalone billing 
* [ASM] Add support for email injection detection in MimeKit and SimpleEmail
* [Continuous Profiler] Enable ETW support by default for .NET Framework

## Changes

### Tracer
* Adding datadog.json filepath to tracer startup logs  (#6307)
* [tracing] add null checks when iterating headers in propagators (#6460)
* S3 Span Pointers (#6655)
* don't propagate baggage when http client integration is disabled (#6692)
* Fix: Ensure baggage properties are not interpreted as baggage values (#6693)
* HTTP over streams: use vendored `Utf8Parser.TryParse()` (#6720)
* [Tracing] Add configuration key DD_TRACE_EXPERIMENTAL_FEATURES_ENABLED (#6727)
* [Tracing] Update DD_TAGS behavior through a feature flag to better align with Datadog Agent tags parsing logic (#6728)
* Ignore entire `baggage` header if malformed (#6743)


### CI Visibility
* [Test Optimization] - Code refactor (#6709)
* [Test Optimization] Add missing impacted test code in runner (#6722)
* [Test Optimization] Add known tests feature (#6725)
* [Test Optimization] Add support to xUnit v3 2.0.0 (#6738)

### ASM
* [ASM] Standalone billing V2 migration (#6663)
* [ASM] Dont store additive context in httpcontext (#6609)
* [ASM] Email injection: MimeKit and SimpleEmail (#6614)
* [ASM] Add new RASP telemetry tags (#6685)
* [ASM][ATO]Add business logic event address to the waf (#6701)
* [ASM] Add new WAF events success telemetry tags. (#6707)
* [ASM] WAF error span tags (#6729)
* [ASM][ATO] Fix : remove ISession for trimming file, and ducktype (#6737)

### Continuous Profiler
* [Profiler] Properly initialize appDomainId (#6630)
* [Profiler] Add Export project in Demo for datadog-ci tests (#6708)
* [Profiler] Enable ETW support by default for .NET Framework (#6724)
* [Profiler] Add logs for the different profilers configuration (#6739)
* [Profiler] Add tag GC CPU samples (#6746)

### Dynamic Instrumentation
* [Dynamic Instrumentation] DEBUG-3572 Check for valid gzip content (#6687)

### Serverless
* Send sampling priority to lambda extension (#6719)

### Data Streams Monitoring
* [Data Streams Monitoring] Perf optimization for protobuf instrumentation (#6694)
* [Data Streams Monitoring] use full name for protobuf schema.name tag (#6721)

### Miscellaneous
* [Crashtracking] Fix crashtracking in single-file apps (#6677)

* Add `DD_INSTRUMENTATION_INSTALL_TYPE` variables for known install methods (#6695)
* [Fleet installer] Add additional pre-verification check for IIS variables (#6697)
* [Fleet installer] Don't fail uninstall if the GAC lib has additional references (#6698)
* [fleet installer] Add additional logging for app pool modifications (#6700)
* [fleet installer] Update (and fix) return code (#6712)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#6703)
* Add fixes for release process (#6704)
* [Test Package Versions Bump] Updating package versions (#6711)
* Fix "auto bump test package versions" workflow  (#6713)
* Add notification channel for build pipeline (#6717)
* Fix HttpListener.GetContext leak in tests (#6750)


[Changes since 3.11.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.11.1...v3.12.0)

## [Release 3.11.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.11.0)

## Summary

- [Tracer] Add support for HotChocolate v15.x.x
- [Tracer] Add trimming support to Datadog.Trace, instead of requireing Datadog.Trace.Trimming
- [Tracer] Add support 128-bit trace ids in logs injection 
- [Tracer] Add ability to disable `ActivitySource`s from being listened to 
- [Test Optimization] Add support for MSTest v3.8.x
- [Serverless] Add support for AWS SDK Step Functions
- [Continuous Profiler] Include CPU samples in profile
- [ASM] Always collect session ID
- [Data streams management] Add profobuf schema as OpenAPI json as tags

## Changes

### Tracer
* [Tracer] support 128-bit trace ids in logs injection (#5363)
* Add ability to disable `ActivitySource`s from being listened to (#5795)
* [Dynamic Instrumentation] DEBUG-3132 Add Memoization Cache for Redaction Logic (#6292)
* Fix W3CTraceContextPropagator for non-standard array types (#6654)
* Remove unused method (#6659)
* Fix `DisabledIntegrationNames` not correctly disabling the integration (#6664)
* Pack trimming file in Datadog.Trace NuGet, and add trimming smoke tests for the NuGet packages (#6678)
* only enable protobuf instrumentation when DSM is enabled (#6691)
* Add support for HotChocolate v15.x.x (#6648)

### CI Visibility
* [Test Optimization] Support for MSTest v3.8.x (#6686)

### ASM
* [ASM][ATO] Collect session id at all times (#6623)

### Continuous Profiler
* [Profiler/Crashtracker] Bump libdatadog 16.0.3 (#6589)
* [Profiler] Add number of CPU samples to the profile (#6646)
* [Profiler] Fix Profiler execution benchmark tests (#6652)

### Serverless
* [SVLS-5559] Inject trace context into AWS Step Functions input attribute (#6171)
* fix: dispose HttpWebResponses to avoid leaking FDs (#6661)

### Build / Test
* [CI] Sending CI Vis Data to HQ (#6621)
* Build the FleetInstaller executable and include in Windows OCI image (#6644)
* Add smoke tests for fleet installer (#6645)
* Tack on apm-idm-dotnet reviewers to auto-bump PRs (#6665)
* Make sure we upload hotfix artifacts to Azure (#6667)
* Restrict dependabot github actions to patch version bumps (#6669)
* [Test Package Versions Bump] Updating package versions (#6670)
* Reduce flake in Fleet installer tests (#6671)
* Minor refactor in `ThreadAbortCodeFixProvider` (#6673)
* speed up external CI artifact fetching (#6674)
* Try to catch memory dump for instrumentation telemetry tests (#6675)
* Add workflows for scheduled code freeze and AAS deployment (#6681)
* Add NuGet API verification check (#6690)
* Remove `MemberNotNull` to fix build (#6699)

### Miscellaneous
* Create an "installer" executable for use with the Datadog installer   (#6643)
* Reapply "Add Google Protobuf Instrumentation" (#6647)
* Update `CONTRIBUTING` with external PR policies (#6650)
* [Fleet Installer] Don't throw when deleting registry value if it's already deleted (#6672)
* [Fleet Installer] Don't block uninstall if IIS isn't available (#6676)
* Update Azure Functions doc (#6682)


[Changes since 3.10.2](https://github.com/DataDog/dd-trace-dotnet/compare/v3.10.2...v3.11.0)

## [Release 3.10.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.10.0)

## Summary

- [Tracing] Add S3 instrumentation and support for Microsoft.Data.SqlClient 6.x.x
- [Tracing] Add `DD_TRACE_PROPAGATION_BEHAVIOR_EXTRACT` to control trace continuation from incoming headers
- [CI Visibility] Add Xunit.v3 support
- [CI Visibility] Initial Impacted Tests support
- [ASM] Enable user id collection on authenticated requests
- [ASM] Fix blocking Redirect requests with invalid status code
- [Continuous Profiler] Implement outgoing HTTP requests profiling
- [Dynamic Instrumentation] Various bug fixes and improvements

## Changes

### Tracer
* [Tracing] Add s3 instrumentation (#6590)
* [Tracing] Add configuration to change the trace context propagation extract behavior (APMAPI-1009) (#6320)
* Remove Security and IAST statics in `AspNetCoreDiagnosticObserver` (#6564)
* cleaning pass on HotChocolate instrumentation (#6580)
* Add support for Microsoft.Data.SqlClient 6.x.x (#6638)
* Call `HttpRequest.BuildUrl` to avoid URL caching (#6361)
* Add Google Protobuf Instrumentation (#6166)
* Revert "Add Google Protobuf Instrumentation (#6166)" (#6642)

### CI Visibility
* [CI Visibility] Add Xunit.v3 support (#6573)
* [CI Visibility] Impacted Tests Reference Implementation (#6559)
* [CI Visibility] Fix detached head situation (#6594)
* [CI Visibility] Disable ImpactedTests flaky test (#6616)

### ASM
* [ASM][ATO] user id collection on authenticated request (#6431)
* [ASM] Fix set status error in .Net framework (#6587)
* Change the way we collect ip and header (#6591)
* [ASM] Fix errors exceptions on HttpContext get_Items (#6592)
* [ASM] [IAST] Enable email injection unit tests (#6595)
* [ASM] Fix NullReferenceException on HttpTransport get_StatusCode (#6602)
* [ASM][ATO] user id from sdk overwrite user login tags (#6603)
* [ASM] Avoid null context repetitive log messages (#6607)
* [ASM] Fix Blocking Redirect Invalid Status Code (#6619)
* [IAST] Security Controls (#6635)
* [IAST] Add IAST package exclusions (#6610)

### Continuous Profiler
* [Profiler] Implement outgoing HTTP requests profiling (#6280)
* [Profiler] Fix Windows 64 bit stack walking (#6583)
* [Profiler] Fix null check in GetMachineBootTime (#6628)

### Debugger
* [dynamic Instrumentation] DEBUG-2336 Add Concurrent Adaptive Cache (#6093)
* [Exception Replay] Fixed capturing issue of async methods with `await` in finally block + added missing snapshot attributes + better frame matching algorithm (#6549)
* [Dynamic Instrumentation] DEBUG-3298 Handle symbols without names (#6578)
* [Dynamic Instrumentation] DEBUG-3364 Add redaction excluded identifiers environment variable (#6581)

### Miscellaneous
* Downgrade two common errors to warnings (#6584)
* Track internal rewrites and discard NGEN images (#6588)
* Refactor the NGEN tracking fix to be more performant (#6598)
* change some log levels from `info` to `debug` (#6651)

### Build / Test
* [CI Visibility] Disable EarlyFlakeDetection test on alpine due to flakiness (#6542)
* LLM PR reviewer (#6381)
* Update dotnet-install scripts for impending change of .NET install domains (#6484)
* [IAST] Fix flaky Interpolated Strings tests (#6555)
* [Test Package Versions Bump] Updating package versions (#6558)
* Add testing for macos-15 (#6575)
* Debug what's going on with pipeline monitor (#6576)
* Update to .NET SDK 9.0.102 (#6585)
* Skip non-linux OCI package creation (#6586)
* regenerate solutions as part of building the managed tracer (#6608)
* Move the Nuke arguments into the gitlab file (#6611)
* Stop intalling all the .NET SDK versions in benchmark agents (#6612)
* Update framing of GitHub Issues for clarity (#6613)
* Work around some docker pull limits (#6617)
* Use the gitlab mirror to avoid pulling issues (#6618)
* Try fix pipeline monitor (#6620)
* Fix broken nullability checks on master (#6625)
* ci: pin github actions by hash and update via dependabot (#6626)
* Fix broken `DataStreamsMonitoringRabbitMQTests` (#6629)
* Fix typo in `Override version bump PR checks` action (#6632)
* [Test Package Versions Bump] Updating package versions (#6641)
* Add overriding of verify_files_without_nullability (#6649)


[Changes since 3.9.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.9.1...v3.10.0)

## [Release 3.9.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.9.0)

## Summary

* [Tracer] Add support for Azure Functions SDK v2 and ASP.NET Core Integration
* [Tracer] Add support for RabbitMQ v7
* [Tracer] Add support for OpenTelemetry's DefaultTextMapPropagator when used without the SDK
* [Tracer] Fix container tagging for Alpine containers
* [ASM] Various bug fixes and reliability improvements

## Changes

### Tracer
* Add support for Microsoft.Azure.Functions.Worker.Core v2 (#6472)
* Add support for RabbitMQ v7 (#6479)
* Add CallTarget support for `ValueTask` in .NET FX and < .NET Core 3.1 (#6480)
* Fix container tagging for Alpine containers (#6505)
* Move SpanContextPropagator to TracerManager (#6511)
* Fix Isolated Azure Functions performance when using `ASP.NET Core` Integration (#6567)
* [Tracing] Provide default implementation for OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator [AIDM-504] (#6544)

### CI Visibility
* [CI Visibility] Add missing telemetry metrics (#6443)
* Add additional tests for CI Visibility configuration behaviour (#6513)
* Wait for background task in ConfigureCiCommand (#6535)
* [CI Visibility] Improve Git commands execution (#6545)

### ASM
* [ASM] Fix WebApi blocking on Response (#6488)
* [ASM] Fix access violation exception when reading WAF addresses (#6510)
* [ASM] Context disposed related exceptions when calling the WAF (#6529)
* [ASM] Add a lock to handle WAF active addresses (#6566)
* [ASM] Catch HttpException when reading the request body in .net461 (#6459)
* [IAST] Lock vulnerabilities list access (#6531)
* [IAST] Added IAST instrumentation category to ado net Reader integrations (#6523)

### Continuous Profiler
* [Profiler] Make `timer_create`-based CPU profiler default (#6315)
* [Profiler] Cleanup repository (#6547)
* Revert "[Profiler] Make `timer_create`-based CPU profiler default" (#6579)

### Debugger
* Fix pinned locals parsing + bump dotnet version for protobuf and eShopOnWeb exploration tests (#6475)
* [Debugger] Don't redact config/address tokens (#6552)
* [Debugger] Don't redact env tokens from probe snapshots (#6553)
* [Dynamic Instrumentation] DEBUG-3223 SymDB compression fix (#6556)
* [Dynamic Instrumentation] Change the way we are using the gzip stream in SymDB (#6562)

### Serverless
* Run Azure Functions integration tests on .NET 8 and .NET 9 (#6517)
* [serverless] Upload serverless assets to Azure so we can release for a layer (#6561)

### Build / Test
* [ASM] Refactor AspNetCore5DatabaseTests (#6482)
* MVP for test containers (with aerospike) (#5031)
* Bump FluentAssertions and add analyzers (#5087)
* Randomize the order of tests (#5831)
* K8s new tests scenarios (#6451)
* Vendor in Microsoft.OpenApi (#6461)
* Minor fixes for build warnings in samples (#6491)
* Change `CopyToOutputDirectory="Always"` to  `CopyToOutputDirectory="PreserveNewest"` (#6493)
* Parallelise appsec system tests in CI (#6496)
* Disable continuous profiler in GenerateDumpIfDbgRequested (#6497)
* Build the test sample projects in a separate CI stage (#6498)
* [Test Package Versions Bump] Updating package versions (#6499)
* Consolidate all integration test targets into a single target (#6501)
* Ensure analyzer tests run against all TFMs (#6502)
* Expand number of files that require thorough testing (#6504)
* Reset CI Visibility after DuckTypingTests (#6509)
* Fix compilation of Samples.Security.AspNetCore5 (#6512)
* Fix race condition in TelemetryControllerSchedulerTests (#6514)
* [Test Package Versions Bump] Updating package versions (#6519)
* Actually include child processes when requested during a memory dump in tests (#6520)
* [Test Optimization] Collect more logs on EFD tests (#6522)
* Fix flakiness in Azure Functions (#6524)
* Redact `##vso` in CI (#6525)
* Enable dependabot for Azure Functions sample (#6527)
* Skip the flaky XUnit named pipes tests (#6528)
* [Test Package Versions Bump] Updating package versions (#6530)
* Disable the locked tracer in the runner integration tests (#6532)
* Bump Microsoft.Azure.Functions.Worker.Extensions.Http from 3.0.12 to 3.2.0 in /tracer/test/test-applications/azure-functions/Samples.AzureFunctions.V4Isolated (#6533)
* Bump Microsoft.Azure.Functions.Worker.Extensions.Timer from 4.0.1 to 4.3.1 in /tracer/test/test-applications/azure-functions/Samples.AzureFunctions.V4Isolated (#6534)
* Add a Github action that ensures you correctly persist any changes to the samples (#6536)
* Actually include child processes when requested during a memory dump in tests - part 2 :D  (#6537)
* Add missing build dependency (#6538)
* remove unused variable causing warnings (#6546)
* Disable profiling in smoke tests (#6548)
* Add wait strategy for aerospike (#6551)
* Don't run integration tests on `netcoreapp2.1` (#6560)
* Move the aspnetcore benchmark (#6563)
* Indentation: fix wrapping issues with rider (#6570)
* Drop testing for macos-12 (#6572)

### Miscellaneous
* Add support for more combinations of tags on telemetry metrics (#6429)
* [Tracing] Update telemetry metrics for OpenTelemetry integration (#6454)
* Stop using EventIdHash to compare messages in telemetry logs (#6526)
* Include extra tags in error logs (#6364)
* Log an error message when the profiler is loaded multiple times (#6503)
* [Crashtracking] Add more filtering on TypeLoadException (#6539)
* Don't log a warning for CORPROF_E_PROFILER_CANCEL_ACTIVATION (#6550)
* [Crashtracking] Tag reports with is_crash: true (#6568)


[Changes since 3.8.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.8.0...v3.9.0)

## [Release 3.8.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.8.0)

## Summary

- [ASM] Improved error handling and reporting
- [ASM/IAST] Fix a crash occurring when an attribute is decorated with itself
- [Dynamic Instrumentation] Fix errors in symbol upload and exception replay
- [AWS Lambda] Encode non-ascii error messages

## Changes

### Tracer
* [Tracing] Refactor internal Span Links API (#6341)
* Support relative path in `DD_DOTNET_TRACER_HOME` (#6434)
* Add support for `[DuckPropertyOrField]` (#6463)

### ASM
* [ASM] Log `FormatException` from `get_Uri` as debug (#6489)
* [ASM] Update Iast Log Warning to Error (#6492)
* [ASM] upgrade warning to error (#6421)
* [ASM] Fix IAST benchmark tests (#6462)
* [ASM] Error metric for unknown operator errors (#6465)
* [ASM] Introduce SecurityReporter for all reporting functions of SecurityCoordinator (#6481)
* [ASM] Normalise aspects exception logging (#6495)
* Fix build issues on aspects on net5.0 (#6500)

### Debugger
* [Dynamic Instrumentation] Hotfix SymDB and ER (#6468)

### Serverless
* [serverless] encode lambda error.msg and error.type (#6438)

### Fixes
* [IAST] Fix recursive custom attribute crash (#6470)

### Build / Test
* [IAST] Skip failing tests (#6455)
* repo: mandatory issue templates (AIDM-424) (#6456)
* K8s Lib Injection tests: run on a matrix (#6458)
* [Build] Fix version bump autogen files error (#6464)
* Fix the build and some versions (#6466)
* [IAST] skip dotnet 2.1 tests that can't work (#6467)
* Exclude common failure in smoke tests (#6469)
* allow running exploration tests on mac (#6474)
* [Test Package Versions Bump] Updating package versions (#6450)
* [Test Package Versions Bump] Updating package versions (#6478)
* [Test Package Versions Bump] Updating package versions (#6486)
* Parallelize unit tests (#6483)
* [IAST] Propagation tests reorg (#6487)
* fix UpdateVendoredCode on mac (#6490)

### Miscellaneous
* [Crashtracking] Add a setting to disable crashtracking filtering (#6452)


[Changes since 3.7.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.7.0...v3.8.0)

## [Release 3.7.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.7.0)

## Summary

* [IAST] Extend stored XXS to cover more databases
* [IAST] Support of DefaultInterpolatedStringHandler
* [Tracer] Add support for HotChocolate 14.x.x, GraphQL.NET 8.x.x, Aerospile.Client 8.x.x, MongoDB 3.0.0, and NpgSQL 9.x.x
* [Tracer] Fix runtime-metrics thread count
* [CI Visibility] Improve support for MSTest

## Changes

### Tracer
* Add Support for GraphQL HotChocolate v14 (#6248)
* Add support for Graph.NET v8 (#6423)
* Add support for `Aerospike.Client` v8 (#6424)
* Add support for mongodb v3 (#6354)
* Update npgsql to support 9.x.x (#6350)
* Filter out dead threads in runtime metrics (#6298)
* Fix bug in manual instrumentation (#6330)
* Bail out if we're in a no-dynamic-code scenario (#6362)
* Remove settings snapshot generator (#6370)
* Ducktype instance type check (#6373)
* Remove old generated public APIs (#6376)
* Add try catch on shutdown (#6378)
* Simplify duplication in `IConfigurationSource`  (#6386)
* Make more integration settings case insensitive (#6393)
* Update config-in-code manual instrumentation to use an `IConfigurationSource` (#6397)
* Remove the vendored arraypool eventsource (#6398)
* Make `DirectLogSubmissionSettings` properly immutable and remove `ImmutableDirectLogSubmissionSettings` (#6400)
* Make `IntegrationSettings` properly immutable and remove `ImmutableIntegrationSettings` (#6405)
* Make `ExporterSettings` properly immutable and remove `ImmutableExporterSettings` (#6408)
* Validate data before EnumNgenModuleMethodsInliningThisMethod call (#6410)
* Make `TracerSettings` properly immutable and remove `ImmutableTracerSettings` (#6415)
* [Tracer] Fix git metadata retrieval (#6444)
* [dd-dotnet] Catch error when failing to read env vars on IIS (#6430)

### CI Visibility
* [CI Visibility] Fix MSTest integrarion bug (#6336)
* [CI Visibility] Specify if the user is setting the DD_SERVICE (#6348)
* [CI Visibility] Adding nullability checks (#6374)
* [CI Visibility] Use same number of execution in EFD tests (#6416)
* [CI Visibility] Set `TracerSettings` using a configuration source instead of mutating (#6399)

### ASM
* [ASM] Native CallTarget definitions (#6252)
* [APM] Exclude windows only definitions from non windows dlls (#6270)
* [ASM] IAST events in span's `meta_struct` (#5803)
* [ASM][ATO] Collect request headers on login user events (failures and success) (#6225)
* [ASM] Update WAF v1.21.0 Ruleset 1.13.3 (#6287)
* [ASM] Restore IAST unit tests (#6294)
* [ASM][ATO] Adapt v3 new login tags and fix signup tags (#6302)
* [ASM] Extend locking to cover _disposed member variable (#6319)
* [ASM] RASP: Command injection vulnerability implementation (#6323)
* [ASM]Fix appsec waf benchmark for real  (#6329)
* [ASM] iast: Tainting of DefaultInterpolatedStringHandler (#6340)
* [ASM] Skip integration tests using Microsoft.Data.Sqlite on netcoreapp3.0 (#6342)
* [ASM] Skip `DefaultInterpolatedStringHandler` flaky tests (#6379)
* [ASM] Fix possible stackoverflow if nested routedictionary (#6382)
* [IAST] fix tainting values stored in the db (#6389)
* [ASM] Fix IAST weak random vulnerability error (#6432)
* [ASM] Update WAF version to 1.22.0 (#6440)
* [ASM] Fix database tests (netcoreapp3.0) (#6442)
* [IAST] Native CallSites Definitions (#6241)
* [IAST] Fix compilation of Samples.Security.AspNetCore2 (#6441)

### Continuous Profiler
* [Profiler] Use chrono types instead of integer type (#6288)
* [Profiler] Clean up profiler code (#6291)
* [Profiler] Force waiting for the `LibrariesInfoCache` service to be fully started (#6338)
* [Shared] Fix bug in logger (#6335)

### Debugger
* [Dynamic Instrumentation] DEBUG-2256 Do not create ProbeProcessor when LiveDebugger isn't fully initialized (#6092)
* [Dynamic Instrumentation] DEBUG-3223 Add compression support for SymDB (#6427)

### Data Streams Monitoring
* Data Streams Monitoring support in Kinesis (#6428)
* [DSM] Switch from `ManualResetEventSlim` to `AsyncManualResetEvent` (#6356)
* [DSM] Switch .NET tracer to injecting both base64 & binary headers (#6448)

### Miscellaneous
* [Crashtracking] Zero the stackframe upon creation (#6346)
* [Crashtracker] Fix missing GetThreadDescription symbol (#6357)
* [Crashtracker] Use blazesym API to retrieve buildid (#6347)
* [Crashtracking] Display a nicer error message when the glibc version is too old (#6402)
* [Crashtracking] Improve handling of unhandled exceptions on Windows (#6435)
* Trim whitespace in DBM_PROPAGATION_MODE (#6332)
* Change `ICorProfilerMethodEnum` to use the `COMPtr` (#6334)
* Exclude InetMgr.exe from instrumentation (#6355)
* Introduce a SignatureBuilder to build signatures of arbitrary size (#6383)
* Use the signature builder in more places (#6384)
* [APM] Made native definition lists temporary (#6417)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#6351)
* [Test Package Versions Bump] Updating package versions (#6372)
* [Test Package Versions Bump] Updating package versions (#6392)
* [Test Package Versions Bump] Updating package versions (#6420)
* [Test Package Versions Bump] Updating package versions (#6437)
* [Test Package Versions Bump] Updating package versions (#6279)
* add the filepath we check for datadog.json to the output of diagnostic tool (#6273)
* Stop hiding build files in github search (#6299)
* Fix typo in smoke test (#6300)
* Fix CMake warnings (#6309)
* Ignore multiple instances of the same version of the tracer (#6310)
* Fix the debug symbol publish step in release process (#6312)
* Enable RuntimeMetricsShutdownSmokeTest only for .NET 9+ (#6316)
* Use agent telemetry proxy instead of the standalone telemetry (#6324)
* Try to fix flake in ManualInstrumentation tests (#6333)
* Fix alpine .NET Core 3.1 telemetry failures (#6339)
* Update `dotnet test` tests to take memory dump on hang (#6343)
* Bump timeit to 0.3.2 (#6349)
* Try enabling debug in `EnumerateAssemblyReferencesTest` (#6352)
* Update CODEOWNERS for IAST owned file (#6358)
* Add testing for latest Microsoft.Data.Sqlite (#6369)
* Removing MetaStruct check from TestSessionTimeoutVulnerability (#6395)
* Adding Delay to CheckForSmoke to Prevent Flakes (#6396)
* Dump process and children processes when a test hangups (#6401)
* Removing MetaStruct Check from TestDirectoryListingLeak (#6404)
* Report failures to update GitHub as build errors in Azure Devops (#6407)
* Pin the lang version in the Nuke build project (#6411)
* Fix checking for changes to generated files (#6412)
* Fix name of target creating trimming file + desc (#6422)
* Fix codeql to work on newer version of Ubuntu (#6445)
* Fix the no-op pipeline (#6449)
* Remove `PublicApiTests.PublicApiHasNotChanged` for Datadog.Trace.dll (#6385)
* Removing Delay in Smoke Test Helper Method (#6403)
* [Profiler] Update tests to save output to xunit.txt files (#6160)
* Add more info when GenerateDumpIfDbgRequested fails (take 3) (#6325)
* Add more info when GenerateDumpIfDbgRequested fails (take 4) (#6344)
* [Profiler] Disable flaky check (#6367)
* [Profiler] Avoid ETW tests flackiness (#6368)
* [Profiler] Fix UBsan Job (#6380)
* [Profiler] Use Vcpkg download and install native dependencies (libdatadog) (#6388)
* [Profiler] Fix static analysis job (#6406)

[Changes since 3.6.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.6.1...v3.7.0)

## [Release 3.6.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.6.0)

## Summary

* Adds support for .NET 9
* Adds DSM support for AWS SNS
* Add support for baggage propagation
*  [CI Visibility] Add support for coverlet.msbuild coverage reporting
* [Dynamic Instrumentation] Collect code origin for exit spans
* [ASM] Fix shutdown bug
* [Continuous Profiler] Fix crash at shutdown

## Changes

### Tracer
* Baggage part 3/3: add public api to `Datadog.Trace.Manual` (#6190)
* Baggage part 2/3: propagation (#6158)
* Remove dependency on System.IO.Compression for .NET Framework build (#6192)
* Add default value to StringBuilderCache, and use in more places (#6232)
* Enable baggage propagator by default (#6258)
* Add support for `AllowWriteStreamBuffering=false` in `WebRequest` for .NET 9 (#6271)
* Add initial support for .NET 9 (#6265)
* Ensure that we never run any call target instrumentations in partial trust (#6290)

### CI Visibility
* [CI Visibility] Add more checks for the object pack files (#6256)
* [CI Visibility] GitInfoProvider refactor (#6259)
* [CI Visibility] Add support for coverlet.msbuild coverage reporting (#6284)
* [CI Visibility] Fix GitCommandParser test (#6289)
* [CI Visibility] Catch some gitinfo exceptions. (#6297)

### ASM
* [ASM] Avoid HttpRequestValidationException when reading body or namevalueCollection values (#6185)
* [ASM] Fix issue with waf disposing while it might concurrently be updating  (#6250)
* [ASM] Serialize ASM tags and metrics (#6272)
* [ASM] Fix benchmarks AppSecBodyBenchmarks: have a trace context to avoid null reference exceptions (#6274)
* [ASM] IAST: Add web form tests (#6276)
* [ASM] iast: Fix `Microsoft.Data.Sqlite` database tainting (#6295)
* [IAST] Minor cleanup in IAST aspects (#6293)
* [IAST] Updated CallSite IL Dump (#6240)

### Continuous Profiler
* [Profiler] CPU profiler: Check if the stackwalk lock was not already taken (#6198)
* [Profiler] Prevent `StackSamplerLoop` from crashing at shutdown (#6238)
* [Profiler] Add metrics for cpu and walltime profilers (#6267)
* [Profiler] Fix crash at shutdown with the `timer_create`-based CPU profiler (#6268)

### Debugger
* [Dynamic Instrumentation] DEBUG-2916 Stabilize the probe processor (#6077)
* [Dynamic Instrumentation] DEBUG-3088 Add object pool (#6105)
* [Dynamic Instrumentation] DEBUG-2913 Fix runtime reflection exceptions when getting field value (#6078)
* [Dynamic Instrumentation] DEBUG-2602 Collection expressions fixes (#6087)
* [Dynamic Instrumentation] DEBUG-3076 Code origin for exit spans (#6216)
* [Dynamic Instrumentation] DEBUG-3110 Fix how we access span in probe processor (#6242)

### Miscellaneous
* Add DSM support for AWS SNS (#6253)
* Downgrade error to warning (#6263)
* Improve docs for building on mac (APMSP-1425) (#6254)
* baggage propagator clean up (#6266)
* Add additional exclusions for dependency collection (#6282)

### Build / Test
* [IAST] Macos compilation warning fix (#6255)
* [refacto] Unify SNS and SQS instrumentation code (#6199)
* Add additional exclusions to for obsolete libraries (#6231)
* Fix typo in create_draft_release.yml (#6246)
* [Test Package Versions Bump] Updating package versions (#6249)
* Make snapshot tests compatible with running on Docker v2 (#6260)
* Fix R2R build for OSX-ARM64 (#6264)
* Small fixes for .NET 9 (#6277)
* Exclude Paket from exploration tests for now (#6283)
* Fix r2r manual instrumentation issue in .NET 9 x86 (#6286)
* Add more smoke testing for .NET 9 (#6296)

[Changes since 3.5.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.5.0...v3.6.0)

## [Release 3.5.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.5.0)

## Summary

- Add support for Ready2Run and NGen behaviour with manual instrumentation
- Fix for IIS apps using `CustomConfigurationBuilder` with multiple apps in a pool
- [DBM] Fix DBM bugs (pgssql query plan hints ignored, `DbDataSource` issues, missing `Transaction` scope)
- [ASM] Only run RASP file operations on read operations
- Fix Remote Configuration values should be 64-bit not 32-bit

## Changes

### Tracer
* Make DD_TRACE_<INTEGRATION>_ENABLED Case Insensitive  (#6175)
* Baggage part 1/3: change propagator signatures (#6157)

### CI Visibility
* [CI Visibility] Fix errors detected from error tracking. (#6222)

### ASM
* [ASM] remote configuration refactoring and simplifying updates (#6179)
* [ASM] Add rules version to all spans when ASM enabled (#6188)
* [ASM] Fix possible null reference exception in extracting headers (#6211)
* [ASM] Update ruleset to version 1.13.2 (#6218)
* [ASM] Restrict RASP Lfi operations to read operation only (#6221)

### Continuous Profiler
* [Profiler] Make LibrariesInfoCache standalone (#6019)
* [Profiler] Make sure we log only once for DebugInfoStore errors (#6187)
* [Profiler] Improve EtwEventsManager cleanup (#6189)
* [Profiler] Fix bugs in the `timer_create`-based CPU profiler (#6229)

### Fixes
* Add workaround for ASP.NET ConfigBuilder issue (#6147)
* Reject method NGEN image if there's a rejit request for that method. (#6184)
* Revert "Load the tracer/profiler after guardrails checks" (#6200)
* [DBM][fix] Do not prepend DBM injected comment when a pg plan hint is present (#6204)
* move all RC int values to long, to mirror RC backend (#6219)
* Fix `InvalidOperationException` in DBM propagation (#6233)

### Build / Test
* [ASM] Fix TestExternalWafHeaders snapshot netcore 2.1 (#6202)
* [Test Package Versions Bump] Updating package versions (#6150)
* Inject startup hook preferentially into static constructor when available (#6154)
* add new integrations system tests scenario (#6177)
* Fix typo in create_draft_release.yml (#6194)
* Fix using the wrong pool for smoke tests (#6196)
* Pin Azure Functions version used in CI to get the integration tests running (#6203)
* [Test Package Versions Bump] Updating package versions (#6206)
* Fix some build warnings in sample apps (#6207)
* Fix IIS LoaderOptimisation tests not testing anything (#6209)
* Update CosmosDb snapshots (#6213)
* Fix flake in Ngen `ManualInstrumentationTests` (#6214)
* Fixes Clion build on OSX (#6215)
* Run aspnetcore tests in other TFMs (#6217)
* Convert WebRequestTests to snapshot tests (#6223)
* Add smoke test for config builder instrumentation issue (#6224)
* Update version conflict test (#6226)
* [Test Package Versions Bump] Updating package versions (#6230)
* Add more info when GenerateDumpIfDbgRequested fails (take 2) (#6197)
* Add profiling scenario to onboarding tests (#6201)
* [Profiler] Remove non open source third party reference (#6163)
* [Dynamic Instrumentation] Fix line exploration tests (#6089)

### Miscellaneous
* [Crashtracking] Collect PDB info (#6176)
* Revert "[Crashtracking] Disable crashtracking on Windows by default" (#6220)
* [ASM] Add event rules version in telemetry (#6208)


[Changes since 3.4.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.4.1...v3.5.0)

## [Release 3.4.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.4.0)

## Summary

- [Tracing] Add ability to disable additional ADO.NET Command Types using `DD_TRACE_DISABLED_ADONET_COMMAND_TYPES`
- [Tracing] Add support for `3.x.x` of log4net 
- [CI Visibility] Automatic Test Retries
- [CI Visibility] Add support for session logical names
- [CI Visibility] Add extra tags for `vcpu_count` and in GitHub Action pull_requests runs
- [ASM] Enable API Security feature by default
- [ASM] Add support for attacker fingerprinting
- [ASM] Add support for suspicious attacker blocking
- [Continuous Profiler] Fix potential deadlock between watcher and sampler threads
- [Continuous Profiler] Improve performance for CPU profiler
- [Serverless] Add EventBridge and 128-bit trace ID support
- [DBM] Ensure context injection does not affect DBM injection

## Changes

### Tracer
* [Tracer] Set `_dd.base_service` tag whenever a span's service name is different than the default value (`DD_SERVICE`) (#5502)
* Add ability to disable additional `ADO.NET` Command Types (#6042)
* Add support for `3.*` of `log4net` (#6075)
* [APMAPI-473] Making `DD_HTTP_*_ERROR_STATUSES` Config Keys Consistent (#6095)
* Subscribe to AssemblyLoadContext.Default.Resolving (#6148)
* Fix return value on error in delegate instrumentation (#6153)
* Add support for the "new" dev.azure.com style URLs in SourceLink URL parsing logic (#6159)
* Include pID in managed logs filename (#6161)
* Ensure we don't throw a null reference exception in Manual instrumentation (#6169)

### CI Visibility
* [CI Visibility] Test session logical names (#6050)
* [CI Visibility] Add vcpu_count tag to tslv events (#6055)
* [CI Visibility] Automatic Test Retries (#6061)
* [CI Visibility] Avoid failing unfinished tests (#6063)
* [CI Visibility] Add support for MSTest 3.6.0 (#6080)
* [CI Visibility] Hide running command by default. (#6086)
* [CI Visibility] Fix code coverage enabled tag behavior (#6111)
* [CI Visibility] Add extra tags to GitHub Action pull_requests runs (#6141)
* [CI Visibility] Ensure commit messages are trimmed (#6170)

### ASM
* [ASM] Segregate asm and iast contexts functionality (#6118)
* [ASM] Delete unused snapshots (#5758)
* [ASM] Attacker fingerprint (#5982)
* [ASM] Fix exception when accessing ReportedExternalWafsRequestHeaders  (#6030)
* [ASM] Activate api sec by default (#6043)
* [ASM] Suspicious attacker blocking (#6057)
* [ASM] Fix bug RC empty key (#6058)
* [ASM] Fix one flakiness in rcm asm data integration tests and simplify some asm rcm code (#6119)
* [ASM] Update ruleset to version 1.13.1 and WAF to version 1.20.0 (#6129)
* [ASM] Update fingerprint rules (#6133)
* Refactoring and hardening of security coordinator  (#6143)
* [ASM] Send header values as string to the WAF (#6144)
* [ASM] Remove httpcontext from context store at the end of the request (#6151)
* [ASM] Rename snapshots for ASM ownership (#6155)
* [ASM] Send cookie values as single string to the WAF (#6164)
* [ASM] Update WAF version to 1.20.1 (#6174)

### Continuous Profiler
* [Profiler] Allow tests for .NET Framework (#5948)
* [Profiler] Bump to libdatadog 13 (#6031)
* Fix dlsym issue (#6048)
* [Profiler] Avoid too many syscall calls for timer-create-based CPU profiler (#6067)
* [Profiler][cleanup] Shorten libdatadog helper functions name (#6069)
* [Profiler] Download profiler debug symbols for integration tests (#6070)
* [Profiler] Add gen2 leak scenario (#6071)
* [Profiler] Bump libdatadog 13.1 (#6112)
* [Profiler] Code cleanup (#6114)
* [Profiler] Make sure Watcher thread is started before Sampler thread (#6134)

### Debugger
* [Dynamic Instrumentation] DEBUG-2249 Line and method probes exploration tests (#5914)

### Serverless
* Extract Upper64 bit trace ID from extension response (#6041)
* [serverless] trigger consolidated pipeline on tags (#6052)
* [serverless] Create EventBridge Instrumentation and Inject Trace Context (#6096)

### Fixes
* Add proper error checking around GetModuleMetadata (#5985)
* [IAST] Avoid lock in method ctor. (#6115)
* Fix subtle WCF bug (#6131)
* Reorganize code around DBM injection to make sure comments get injected even if setting context fails (#6167)

### Build / Test
* Run CallTargetNativeTests on Windows (#5754)
* Add SSI denylist and tests (#5928)
* [Test Package Versions Bump] Updating package versions (#5995)
* add aws credentials for system tests (#6040)
* Bump timeit to 0.1.21 (#6059)
* Move IDM up in CODEOWNERS (#6062)
* [TESTING] Fix missing snapshot (#6066)
* [CI] Push native debug symbols to Datadog Symbolication server (#6081)
* Disable debugger exploration tests (#6085)
* Fix GeneratePackageVersions (#6094)
* [Test Package Versions Bump] Updating package versions (#6098)
* Minor build fixes (#6099)
* Remove warning about non-serializable test data (#6102)
* Verify  version of glibc targeted in native tracer/profiler (#6104)
* chore: prefix system tests env vars (#6108)
* Add more info when GenerateDumpIfDbgRequested fails (#6113)
* "Fix" timeouts in SSI run (#6117)
* [Test Package Versions Bump] Updating package versions (#6123)
* Remove nuke JSON file (#6126)
* Handle Nuke .NET 9 preview issue (#6130)
* Build against macos-13 as macos-12 is going to be deprecated (#6138)
* Fix crashes on .NET Core 2.1 CI (#6139)
* Fix `.sln` project ordering (#6156)

### Miscellaneous
* Load the tracer/profiler after guardrails checks (#5968)
* [IAST] Change filtered cookie vuln hash (#6032)
* [IAST] Improve RestSharp SSRF detection (#6060)
* Ignore more processes (#6065)
* Add a outer startup hook catch block (#6068)
* [ASM][RCM] Read waf actions per file and remove per file (#6072)
* Add serverless examples (#6076)
* Allow forcing interface duck types to be classes, and update Datadog.Trace.Manual (#6082)
* Add `ddprs` to DBM injected comment + fix `dddbs` (#6084)
* [Crashtracking] Implement support for Windows (#6088)
* [IAST] Remove safe origin ranges (#6091)
* [IAST] Fix for VS Edit and Continue (#6097)
* [Crashtracking] Add registry key to installer (#6106)
* [Crashtracking] Remove exception types that are too broad (#6109)
* [IAST] Calculate method full name on demand always (#6127)
* Stop using current_path in the native loader (#6132)
* [Crashtracking] Disable crashtracking on Windows by default (#6152)


[Changes since 3.3.1](https://github.com/DataDog/dd-trace-dotnet/compare/v3.3.1...v3.4.0)

## [Release 3.3.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.3.0)

## Summary

- [ASM] Fix some minor bugs (#5943, #5955, #6017)
- [ASM] Improvements to stack trace reporting (#6011, #5997)
- [Dynamic Instrumentation] Add support for `typeof` expression
- [Continuous Profiler] Add support for heuristic-based activation (#5240, #6002, #6026)
- [DBM] Full propagation mode for SQL Server (#5859)

## Changes

### ASM
* [ASM] Avoid unhandled HttpRequestValidationExceptions (#5943)
* [ASM] Avoid reporting unknown matcher WAF errors (#5955)
* [ASM] RASP: add telemetry tag for shell injection (#5993)
* [ASM] Add new capabilities for RC (#6008)
* [ASM] Change stack trim proportion (#6011)
* [ASM]Fix InvalidOperationException in httpContext.Items (#6017)
* [ASM] Capabilities reporting against WAF versions. (#6028)
* [IAST] Add Stack trace to vuln location (#5997)
* [IAST] Fix system test weak_cipher system test (#6034)

### Continuous Profiler
* [Profiler] Support Single Step Instrumentation deployment and activation (#5240)
* [Profiler] Contention profiling: add blocking thread name (#5981)
* [Profiler] Fix duplicated lifecycle telemetry (#6002)
* [Tool] update continuous profiler diagnostics (#6014)
* [Profiler] Disable `timer_create`-based CPU profiler when required (#6015)
* [Profiler] Send ssi info with profiles (#6026)

### Debugger
* [Dynamic Instrumentation] DEBUG-2323 Add support for `typeof` expression in EL (#5539)

### Build / Test
* [Profiler] Disable SSI telemetry by default (#6020)
* Fix SSI tests for profiler integration tests (#6016)
* [Profiler/CI] Disable Profiler Windows ASAN job (#5987)
* Add explicit permissions to all workflows (#5728)
* [Test Package Versions Bump] Updating package versions (#5873)
* [build] Build tracer with ReadyToRun (#5962)
* Display the crash tests stdout live (#5964)
* Timeit bump and fixes (#5971)
* Add `linux-musl-arm64` standalone `dd-trace` to the v3 release artifacts (#5974)
* [CONTSEC-1501] Comment the action that uploads SARIF to Datadog (#5977)
* Include snapshot diff in snapshot body (#5988)
* Make sure we run all the TFMs on master builds (#5990)
* Minor CI fixes (#6000)
* Fix installer tests (#5994 => main) (#6004)
* Fix the trace pipeline stage (#6007)
* [Build] Update and fix linux debug symbols artifact (#6009)
* Fix bug in version bump task (#6022)
* [CI] Shorten too long snapshot file names (#6024)
* Fix gitlab build (#6025)
* [BUILD] Fix merge conflict (#6033)

### Miscellaneous
* DSM Full propagation mode for SQL Server (#5859)
* [Crashtracking] Fix the handling of COMPlus_DbgMiniDumpName (#5980)

[Changes since 3.2.0](https://github.com/DataDog/dd-trace-dotnet/compare/v3.2.0...v3.3.0)

## [Release 3.2.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.2.0)

## Summary

This is the first stable release of the next major version of the .NET APM SDK. 

The following are the high-level changes present in the 3.x.x release line compared to 2.x.x. These include breaking changes in public APIs, changes in artifacts, and changes to default settings. 

For the full list of changes, including exactly what changed and how you should handle them, please see the [MIGRATING](https://github.com/DataDog/dd-trace-dotnet/blob/master/docs/MIGRATING.md) document

### New Features
- **Support for alpine images on ARM64**. `alpine` images with version `3.18` and above, running on ARM64 images are now supported on .NET 6+.

### Breaking changes
- **Custom-only tracing (using the _Datadog.Trace_ NuGet package), _without_ any automatic tracing, is no longer supported**. Custom instrumentation with the  _Datadog.Trace_ NuGet where you have _also_ configured [automatic-instrumentation](https://docs.datadoghq.com/tracing/trace_collection/automatic_instrumentation/) is still supported as it was in v2.x.x.
- **The public API surface has changed** in the *Datadog.Trace* NuGet package. A number of previously obsolete APIs have been removed, and some other APIs have been marked obsolete. Most changes are related to how you create `TracerSettings`  and `Tracer` instances.
- **Changes to default settings**. The default values of some settings have changed, and others have been removed. See below for more details.
- **Changes in behavior**. The semantic requirements and meaning of some settings have changed, as have some of the tags added to traces.  See below for more details.
- **The 32-bit MSI installer will no longer be available**. The 64-bit MSI installer already includes support for tracing 32-bit processes, so you should use this installer instead. 
- **The client library will still be injected when `DD_TRACE_ENABLED=0`**. In v2.x.x, setting `DD_TRACE_ENABLED=0` would prevent the client library from being injected into the application completely. In v3.0.0+, the client library will still be injected, but tracing will be disabled.
- **Referencing the `Datadog.Trace.AspNet` module is no longer supported**. In v1.x.x and 2.x.x ASP.NET support allowed adding a reference to the `Datadog.Trace.AspNet` module in your web.config. This is no longer supported in v3.x.x.

### Deprecation notices
- **.NET Core 2.1 is marked EOL** in v3.0.0+ of the tracer. That means versions 2.0, 2.1, 2.2 and 3.0 of .NET Core are now EOL. These versions may still work with v3.0.0+, but they will no longer receive significant testing and you will receive limited support for issues arising with EOL versions.
- **Datadog.Trace.OpenTracing is now obsolete**. OpenTracing is considered deprecated, and so _Datadog.Trace.OpenTracing_ is considered deprecated. See the following details on future deprecation.
- **macOS 11 is no longer supported for CI Visibility** in v3.0.0+. Only macOS 12 and above are supported.

### Major version policy and future deprecation
- **Announcing a major version roadmap**. We intend to make yearly major releases, starting from v3.0.0 in 2024, and v4.0.0 in 2025. We will aim for minimal breaking changes, with the primary focus being on maintaining support for new versions of .NET and removal of EOL frameworks and operating systems.
- **Planned removal of support for .NET Core 2.x and .NET Core 3.0** in version v4.0.0+. We intend to completely remove support for .NET Core 2.x and .NET Core 3.0 in v4.0.0. .NET Framework 4.6.1+ will continue to be supported.
- **Planned removal of support for some linux distributions**. In version v4.0.0, we intend to drop support for CentOS 7, RHEL 7, and CentOS Stream 8.
- **Planned remove of support for App Analytics**. In version v4.0.0, we intend to drop support for App Analytics and associated settings.

For the full list of changes, including exactly what changed and how you should handle them, please see the [MIGRATING](https://github.com/DataDog/dd-trace-dotnet/blob/master/docs/MIGRATING.md) document

## Updates in this release

In addition to the changes described above, this release includes the following features:

* [Tracer] Skip inserting the startup hook into methods in the type `Costura.AssemblyLoader` (#5910)
* [Tracer] Fix bug in ADO.NET connection string extraction (#5949)
* [Exception Replay] Update configuration values (#5821)
* [IAST] Taint values coming from database (#5804)
* [IAST] Allow customized cookie filtering (#5804)
* [ASM] RASP shell injection vulnerability (#5871)
* [Profiler] Provide the thread id that blocked another thread (#5959)

## Changes

### Tracer
* [Tracer] Skip inserting the startup hook into methods in the type `Costura.AssemblyLoader` (#5910)
* Add support for alpine on arm64  (#5933)
* Fix incorrect instrumentation for `new TracerSettings(bool)` (#5949)
* Protect the connection string tags extractor from an invalid connection string (#5956)

### CI Visibility
* Don't include the Datadog.Trace.BenchmarkDotNet NuGet in the release artifacts (#5954)

### ASM
* [IAST] Taint values coming from database (#5804)
* [ASM] RASP shell injection vulnerability (#5871)
* [IAST] CallSite with generics support (#5913)
* [IAST] Move analyzers init to an explicit call (#5920)
* [IAST] Taint db minor fixes (#5926)
* [IAST] Support for specifying aspect min version (#5931)
* [IAST] Cookie filter implementation (#5947)

### Continuous Profiler
* [Profiler] Provide the thread id that blocked another thread (#5959)
* [Profiler] Improve .NET Framework profiling support (#5867)

### Debugger
* [Exception Replay] Update configuration and add test suite for ASP.NET Core (#5821)

### Serverless
* [Mini Agent][Private Beta Testing] Mini-agent for Azure Function Apps for non-consumption plans (#5792)
* [serverless] No-op AWS Lambda integration on missing API Key (#5900)
* Revert "[serverless] No-op AWS Lambda integration on missing API Key" (#5941)

### Build / Test
* [Profiler] Fix `LinuxDlIteratePhdrDeadlock` test (#5963)
* Output samples to a single top-level "artifacts" folder  (#5744)
* Try to head off future build issues (#5770)
* Fix bug in verification stage of release (#5894)
* Need to freeze/unfreeze all PRs (#5902)
* Replace fpm with nfpm (#5905)
* Ignore `StyleCop.Analyzers` in dependabot (#5906)
* Fix gitlab build (#5907)
* Remove prerelease flag from smoke tests (#5912)
* Enable ad-hoc memory dumps on Windows x86 (#5919)
* Stop testing .NET Core 2.1 on PRs (#5922)
* Try fix single step download builds (#5923)
* Remove obsolete lib-injection build artifacts (#5927)
* Remove dependency of download-single-step-artifacts on build (#5945)
* Ensure we clean log files before testing with Nuke (#5950)
* Log to a random file in telemetry forwarder tests (#5951)
* Remove the xml and pdb files from the linux packages (#5961)
* Fix debugger arm64 alpine tests (#5965)
* [IAST] Added missing netstd snapshot (#5966)

### Miscellaneous
* Normalize the environment variable names used by crashtracking (#5898)
* Pin `StyleCop.Analzyers` to latest pre-release (#5908)
* Fix signature size check in ModifyLocalSig (#5921)
* Use a native logger for critical failures in the loader (#5929)
* Fix ToString and ToWString on large strings (#5930)
* Prevent the native loader from being unloaded while sending telemetry (#5944)
* [Crashtracking] Keep mangled name in case of error (#5952)

[Changes since 2.58.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.58.0...v3.2.0)


## [Release 3.1.0-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v3.1.0-prerelease)

## Summary

This is the second pre-release of the next major version of the .NET APM SDK. 

- [ASM] Changes to the collection of usr.id for authenticated clients
- [ASM] IAST Email HTML Injection vulnerability
- [Dynamic Instrumentation] Support nullable types in templates and string lexicographic comparison
- [Dynamic Instrumentation] SymDb readiness for Open Beta, matching symbols based on signature
- [Exception Replay] Normalized exception hashing for more fine-grained aggregation

In addition, the following are the high-level changes present in the 3.x.x release line compared to 2.x.x. These include breaking changes in public APIs, changes in artifacts, and changes to default settings. 

For the full list of changes, including exactly what changed and how you should handle them, please see the [MIGRATING](https://github.com/DataDog/dd-trace-dotnet/blob/master/docs/MIGRATING.md) document

### Breaking changes
- **Custom-only tracing (using the _Datadog.Trace_ NuGet package), _without_ any automatic tracing, is no longer supported**. Custom instrumentation with the  _Datadog.Trace_ NuGet where you have _also_ configured [automatic-instrumentation](https://docs.datadoghq.com/tracing/trace_collection/automatic_instrumentation/) is still supported as it was in v2.x.x.
- **The public API surface has changed** in the *Datadog.Trace* NuGet package. A number of previously obsolete APIs have been removed, and some other APIs have been marked obsolete. Most changes are related to how you create `TracerSettings`  and `Tracer` instances.
- **Changes to default settings**. The default values of some settings have changed, and others have been removed. See below for more details.
- **Changes in behavior**. The semantic requirements and meaning of some settings have changed, as have some of the tags added to traces.  See below for more details.
- **The 32-bit MSI installer will no longer be available**. The 64-bit MSI installer already includes support for tracing 32-bit processes, so you should use this installer instead. 
- **The client library will still be injected when `DD_TRACE_ENABLED=0`**. In v2.x.x, setting `DD_TRACE_ENABLED=0` would prevent the client library from being injected into the application completely. In v3.0.0+, the client library will still be injected, but tracing will be disabled.
- **Referencing the `Datadog.Trace.AspNet` module is no longer supported**. In v1.x.x and 2.x.x ASP.NET support allowed adding a reference to the `Datadog.Trace.AspNet` module in your web.config. This is no longer supported in v3.x.x.

### Deprecation notices
- **.NET Core 2.1 is marked EOL** in v3.0.0+ of the tracer. That means versions 2.0, 2.1, 2.2 and 3.0 of .NET Core are now EOL. These versions may still work with v3.0.0+, but they will no longer receive significant testing and you will receive limited support for issues arising with EOL versions.
- **Datadog.Trace.OpenTracing is now obsolete**. OpenTracing is considered deprecated, and so _Datadog.Trace.OpenTracing_ is considered deprecated. See the following details on future deprecation.
- **macOS 11 is no longer supported for CI Visibility** in v3.0.0+. Only macOS 12 and above are supported.

### Major version policy and future deprecation
- **Announcing a major version roadmap**. We intend to make yearly major releases, starting from v3.0.0 in 2024, and v4.0.0 in 2025. We clearly will aim for minimal breaking changes, with the primary focus being on maintaining support for new versions of .NET and removal of EOL frameworks and operating systems.
- **Planned removal of support for .NET Core 2.x and .NET Core 3.0** in version v4.0.0+. We intend to completely remove support for .NET Core 2.x and .NET Core 3.0 in v4.0.0. .NET Framework 4.6.1+ will continue to be supported.
- **Planned removal of support for some linux distributions**. In version v4.0.0, we intend to drop support for CentOS 7, RHEL 7, and CentOS Stream 8.
- **Planned remove of support for App Analytics**. In version v4.0.0, we intend to drop support for App Analytics and associated settings.

For the full list of changes, including exactly what changed and how you should handle them, please see the [MIGRATING](https://github.com/DataDog/dd-trace-dotnet/blob/master/docs/MIGRATING.md) document


## Changes

### Tracer
* Fix `NullReferenceException` in ASP.NET Core when `RoutePattern.RawText` is `null` (#5880)
* Fix `NullReferenceException` in `HttpClientResponse.GetCharsetEncoding` (#5881)
* Disable keep-alive in HttpClientRequestFactory (#5810)
* Fix error checking for CallTargetBubbleUpException (#5836)
* Ensure top-level entry points are wrapped with try-catch (#5838)
* Add an `IsManualInstrumentationOnly` flag to Datadog.Trace.Manual (#5866)

### ASM
* [ASM] Changes to the collection of usr.id for authenticated clients (#5738)
* [ASM] IAST Email HTML Injection vulnerability (#5780)
* [ASM] Upgrade WAF to version 1.19.1 (#5820)
* [ASM] Add RASP timeout flag (#5827)
* [IAST] Safeguard Insert Before / After aspects with try/catch (#5839)
* [IAST] Safeguard Method Replace aspects with try/catch (#5841)
* [ASM] Detect enabled RASP rules (#5846)
* [ASM] Disable email Injection instrumented tests (#5875)
* [ASM] ensure struct is on the stack before passing to native code (#5882)
* [IAST] Broaden AspNet cookies filtering (#5830)
* [ASM] Refactor hardcoded secret analyzer (#5883)

### Continuous Profiler
* [Profiler] LibrariesInfoCache: fix reload bug (#5837)
* [Profiler] Add Callstack::CopyFrom method (#5842)
* [Profiler] Fix null named thread (#5851)

### Debugger
* [Dynamic Instrumentation] DEBUG-2489 Add default 3rd party detection includes\excludes (#5722)
* [Dynamic Instrumentation] DEBUG-2664 Remove `this` from static methods arguments upload (#5833)
* [Dynamic Instrumentation] DEBUG-2216 Getting value of field or property throws `NotSupportedException` (#5558)
* [Dynamic Instrumentation] DEBUG-2365 Support string lexicographic comparison (#5538)
* [Dynamic Instrumentation] DEBUG-2088 Support nullable types in templates (#5543)
* [Dynamic Instrumentation] DEBUG-2560 EL- Fix `IsEmpty` for string and collections (#5809)
* [Dynamic Instrumentation] DEBUG-2524 Fix EL numeric binary operations (#5815)
* [Dynamic Instrumentation] Improved instrumentation matching of symbols received through SymDb (#5829)
* [Exception Replay] Normalized exception hashing for more fine-grained aggregation (#5872)

### Build / Test
* [Samples] Update IIS sample Dockerfile (#5805)
* Update `config_norm_rules` with old DI config (#5816)
* Simplify determining whether it's a debug run or not (#5817)
* Use unified Gitlab pipeline for APM SDKs for SSI artifacts (#5818)
* [Test Package Versions Bump] Updating package versions (#5819)
* Fix builds on release/2.x (#5826 -> master) (#5828)
* Add a scheduled job that sets the SSI variables in all tests (#5832)
* Add Callsite aspects analyzer to check for "safe" patterns (#5835)
* Catch exceptions when trying to shutdown IIS (#5840)
* [Test Package Versions Bump] Updating package versions (#5845)
* [Dynamimc Instrumentation] Update debugger .slnf file (#5858)
* Skip the mass transit test to see if it solves flake issues (#5861)
* Add verification step to create_draft_release to check SSI one-pipeline succeeded (#5865)
* [build] change agent image source (#5874)
* Try fix smoke tests (#5889)
* * [Dynamic Instrumentation] Fix broken debugger integration test (#5869)

### Miscellaneous
* [IAST] Add a mark to the modified instructions in IL dumps (#5854)
* Update Datadog.Trace README to reference v3 migration guide (#5857)
* Config refactor - Add telemetry to otel config (#5717)
* Exclude an SSIS service from auto-tracing (#5813)
* [CrashTracking] Ensure crashtracking does not prevent coredump collection (#5852)

[Changes since 2.56.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.56.0...v3.1.0-prerelease)


## [Release 2.56.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.56.0)

## Summary

- [Tracing] Fix mapping of `http.status_code` OpenTelemetry tag
- [Tracing] Fix bug where runtime metrics turns a recoverable OOM into an unrecoverable crash
- [Dynamic Instrumentation] Improve exception replay capturing accuracy
- [Dynamic Instrumentation] Fix potential crash related to exception replay

## Changes

### Tracer
* Map `http.status_code` to meta dictionary (#5782)
* Record when we use v2 instrumentation with a v3 version of the manual tracer (#5791)
* Improve handling of OOM (#5797)

### Debugger
* [Exception Replay] Improved exceptions capturing accuracy + fixed a crash caused by mishandling of exception case probe statuses (#5798)

### Miscellaneous
* Tracer flare - Inspect the AGENT_CONFIG content to set the log level (#5802)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#5776)
* [Test Package Versions Bump] Updating package versions (#5796)
* Include a version.txt and index.txt in the uploaded Azure assets (#5794)
* Build OCI images for every branch (#5800)
* Package musl assets in linux glibc tar folder (#5801)


[Changes since 2.55.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.55.0...v2.56.0)


## [Release 2.55.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.55.0)

## Summary

- [Dynamic Instrumentation] Fixed rewriting issues stemmed from combination of multiple instrumentations
- [Tracing] dd support for MySql.Data 9.0.0
- [Tracing] Handle unknown service names for OpenTelemetry/Activities
- [ASM] Standalone Billing

## Changes

### Tracer
* Add support for MySql.Data 9.0 (#5786)
* Correctly set `activityKey` when we change the Trace ID (#5771)
* Change unknown_service to DefaultServiceName (#5671)

### ASM
* [ASM] Standalone Billing (#5565)
* [ASM] Standalone Billing (part 2: Propagation) (#5743)
* [ASM] Appsec events in meta struct (#5779)

### Continuous Profiler
* [Profiler] Support "auto" for profiler enablement (#5766)
* [Profiler] Fix bug when create thread lifetime event (#5769)

### Debugger
* [Dynamic Instrumentation] Fixed Instrumentation failures revealed by the Exploration Tests of Line & Method probes (#5784)
* [Dynamic Instrumentation] Fixed SymDB upload when PDB is absent (#5789)
* [Exception Replay] Mitigating an exception thrown while processing the methods participating in exception stack traces (#5783)

### Miscellaneous
* [SSI] Bail out on known-faulty .NET 6 version (#5761)

### Build / Test
* Integration test for Oracle (#5607)
* Skip flaky `ActivityTests` on macos (#5763)
* Fix macOS cmake warnings/errors (#5788)


[Changes since 2.54.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.54.0...v2.55.0)


## [Release 2.54.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.54.0)

## Summary

* [ASM] Exploit prevention: Support SQL Injection attacks
* [Profiler] Add `timer_create`-based CPU profiling on Linux
* Multiple fixes

## Changes

### Tracer
* [Tracer] Rejit refactor to support multiple products in the same method (#5533)
* [Tracer] Move definitions to native side (#5592)
* [Remote Configuration] Buffer the response and include in error (#5675)
* [Dynamic Instrumentation] DEBUG-2356 3rd party detection Include\exclude for SymDB (#5681)
* [TRACER] Ensure synchronization in MethodInfo lazy operations (#5698)
* Config refactor - distinguish between "not present" and "not valid" (#5713)
* Config refactor - support "converters" for other configuration types (#5714)
* Config refactor - fix struct/class `T` nullable ref issues, and allow "raw" access to `ConfigurationResult` (#5715)
* Config refactor - remove duplication and OTel-specific code from `ConfigurationBuilder` (#5716)
* [Tracing] fix precedence of remote vs local sampling rules (#5720)
* [Tracer] Extracting Last Parent Id If Conflicting SpanIds are Found with The W3C Headers (#5721)
* Fix flake in `SimpleActivitiesAndSpansTest` (#5735)
* [Dynamic Instrumentation] Fix SymDB config keys to match RFC (#5737)
* Do not reset `Activity.Id` for non-W3C formats (#5739)
* Fix `ContentEncoding` in `IApiResponse` (#5748)

### CI Visibility
* Update CI Visibility metrics to latest requirements (#5747)

### ASM
* [ASM] Exploit prevention: Support SQL Injection attacks (#5651)
* [ASM] Fix WAF timeout false positives (#5724)
* [ASM] Capture ObjectDisposedException (#5732)
* [ASM][IAST] Add support for CallSites in functions with by ref value type arguments (#5755)
* [ASM] Iast/Rasp vulnerability manager (#5764)
* [ASM] Fix - InvalidOperationException/ConcurrentOperationsNotSupported (#5765)

### Continuous Profiler
* [Profiler] Add `timer_create`-based CPU profiling on Linux (#5476)
* [Profiler] Add custom dl_iterate_phdr and use it in libunwind (#5660)
* [Profiler] Add heap size metrics (gen2, loh and poh) (#5669)
* [Profiler] Add global flag to prevent the profiler from stackwalking while the app is crashing (#5729)

### Debugger
* [Dynamic Instrumentation] Fixed instrumentation error (InvalidProgramException) related to EH clauses (#5774)

### Build / Test
* Update Windows hosted image to latest software (#5416)
* Build native test binaries in build jobs (#5614)
* Run smoke tests as though they're in SSI (#5673)
* Enforce not referencing Datadog.Trace directly in sample projects (#5683)
* [builds] fix `build_in_docker` scripts (#5688)
* [Tracing] [Samples] Update MicrosoftExtensionsExample.csproj to remove incompatible library (#5689)
* Update codeowners to make Directory.Build.props to make them universal (#5703)
* Build against `macos-12` instead of `macos-11` (#5707)
* Set CODEOWNERS of debugger configuration keys to the debugger team (#5709)
* Add basic smoke tests for macos (#5710)
* Update workflow file again (#5712)
* Try to fix the build by changing BuildId (#5718)
* Fix Gitlab build and codeCoverage bugs (#5723)
* Fix some macOS build issues (#5725)
* Better logs folder creation in chiseled smoke test (#5731)
* Add workflow monitor to all workflows (#5733)
* Minor github action changes (#5734)
* Revert "Add workflow monitor to all workflows (#5733)" (#5741)
* Make BuildTracerHome build the native profiler (#5750)
* Skip flaky tests on .NET Core 2.1 (#5753)
* Add attribute for skipping tests in CI without using `[Fact(Skip = "")]` (#5756)
* Re-order integrations folder in CODEOWNERS (#5762)
* Stop testing with a specific build in macos smoke tests (#5772)
* Filter out .NET Core 3.1 NuGet tests in prerelease versions (#5773)
* Switch system-tests to python 3.12 (#5777)

### Miscellaneous
* [Test Package Versions Bump] Updating package versions (#5639)
* Single-step guard rails: Use stdin instead of args to invoke telemetry (#5677)
* [Test Package Versions Bump] Updating package versions (#5699)
* [Test Package Versions Bump] Updating package versions (#5727)
* [Test Package Versions Bump] Updating package versions (#5752)
* Lock access to rejitters (#5757)
* Revert native changes that moved the definitions to the native side (#5768)


[Changes since 2.53.2](https://github.com/DataDog/dd-trace-dotnet/compare/v2.53.2...v2.54.0)


## [Release 2.53.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.53.0)

## Summary

* [Tracing] Add support for ActivityLinks/OTEL Span Links
* [Tracing] Add support for OpenTelemetry's AddEvent and RecordException API's, and environment variables
* [Tracing] Add support for Serilog v4 and NLog 5.3.0
* [CI Visibility] Add support for Microsoft.CodeCoverage
* [CI Visibility] Add support for UDS and NamedPipes
* [ASM] Enable Runtime Application Self-Protection (RASP) by default
* [Dynamic Instrumentation] Support using Boolean literals in the expression language
* [DBM] Add injection support for Oracle queries (service mode only)

## Changes

### Tracer
* [Tracer] Support remote config for `DD_TRACE_SAMPLING_RULES` and Adaptive Sampling (#5453)
* [Tracer] Finishes Adding Support for ActivityLink (#5627)
* [Tracing] Add standardized support for OpenTelemetry AddEvent and RecordException API's (#5630)
* Add support for Serilog v4 (#5649)
* Remap `http.response.status_code` to `http.status_code` (#5654)
* Exclude vsdbg from tracing (#5657)
* [Tracing] Adds support for mapping stable OpenTelemetry environment variables to their Datadog equivalents (#5661)
* Don't allocate very large buffers when deserializing responses (#5665)
* [Tracer] SpanLinks Permissive null Clean Up (#5674)

### CI Visibility
* [CI Visibility] Automatic reporting of Microsoft.CodeCoverage percentage (#5633)
* [CI Visibility] UDS and NamedPipes support (#5634)

### ASM
* [ASM] Update WAF log messages (#5571)
* [ASM] Improved Unsafe Encoder readability  (#5587)
* [ASM] Add the span id to the RASP events (#5588)
* [ASM] Add test for null response in aspnet core (#5590)
* [ASM] RASP: Add stack trace bottom and top filtering (#5621)
* [ASM] Enable RASP by default (#5625)
* [ASM] Capture exception to avoid errors (#5662)
* [ASM] Fix CloseLibrary condition (#5667)
* [ASM][IAST] Add `_dd.iast.json.tag.size.exceeded` telemetry metric (#5641)

### Continuous Profiler
* [Profiler] Fix services start/stop (#5616)
* [Profiler] Few missing changes for IService startup/stop (#5619)
* [Profiler] Improve configuration aroung SSI/non-SSI (#5620)
* Add a space before |fg: in case of an unknown type (#5624)
* Normalize the profiler thread names (#5626)
* [Profiler] Investigate and fix profiler benchmarks failures (#5631)

### Debugger
* [Dynamic Instrumentation] Aligned the line probe snapshot to fix System Tests failures (#5628)
* [Dynamic Instrumentation] Check specific path for diagnostics upload (#5461)
* [Dynamic Instrumentation] Cleansing third party module names to avoid conflicts with customer's modules (#5622)

### Fixes
* Fix RCM Capabilities bugs (#5606)
* Fix NLog direct log shipping 5.3+ when no config is present (#5609)

### Miscellaneous
* [DBM] add injection support for oracle queries (but only service mode) (#5506)
* [CrashTracking] Check if native crashes are caused by Datadog (#5573)
* Make crash tracking opt-out (#5582)
* [Test Package Versions Bump] Updating package versions (#5605)
* Fix NLog direct log shipping 5.3+ when no config is present (#5609)
* Record SSI injection values in configuration (#5611)
* Single-step guard rails: Move version.h to shared code (#5635)
* Single-step guard rails: Update `RuntimeInformation` to include "inferred" runtime version (#5636)
* Single-step guard rails: telemetry (#5637)
* Normalize the tracer thread names (#5644)
* Update libdatadog to v10 (#5653)
* [CrashTracking] Let libdatadog set the endpoint (#5666)
* [Crashtracking] Mark DD_* threads as suspicious (#5647)

### Build / Test
* Display C++ static analysis errors in the CI output (#5608)
* chore(lib-injection): update base image to alpine 3.20 (#5613)
* Set LD_PRELOAD in integration tests (#5617)
* [SINT-1401] update windows code signer to v0.2.3 (#5629)
* Ensure we catch exceptions in named pipe mock agent (#5646)
* Fix broken tests that only run on main (#5670)
* chore(serverless): update `CODEOWNERS` (#5672)
* [Profiler/Tracer] Bump FluentAssertions to 6.12.0 (#5599)
* [Profiler] Capture dump on timeout in wrapper tests (#5602)
* [Profiler] Fix race condition in SocketTimeout (#5648)


[Changes since 2.52.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.52.0...v2.53.0)


## [Release 2.52.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.52.0)

## Summary

* [CIVisibility] Fixes for `test.command` tag value and version-conflict scenarios
* [ASM] Adds support for session-timeout vulnerability
* [ASM] Adds support for Grpc.AspNetCore source tainting and exclusion marks
* [Tracing] Single step instrumentation no longer instruments EOL runtimes by default

## Changes

### Tracer
* [Tracer] Delay sampling decisions (#5306)
* [Tracer] Only set `_dd.agent_psr` tag when using sampling rates from Agent (#5545)
* Refactor `LifetimeManager` callbacks for `UnhandledException` (#5557)

### CI Visibility
* [CIVisibility] Add SourceLink support to CIEnvironmentValues (#5535)
* [CI Visibility] IPC subsystem (#5537)
* [CI Visibility] - Close and flush incomplete TSLV objects before exiting (#5549)
* [CI Visibility] Send data to the test session using IPC (#5551)
* [CIVisibility] Fix test.command tag value (#5560)
* [CIVisibility] Add a code coverage injection session tag (#5561)
* [CIVisibility] Tag profiles created by BenchmarkDotnet integration and add the IgnoreProfileAttribute (#5568)
* [CIVisibility] Fix support for custom spans with version mismatch (#5578)

### ASM
* [ASM][IAST] Add source tainting for Grpc dotnet (#5473)
* [ASM] Rasp sinks instrumentation (#5512)
* [ASM][IAST] Add vulnerability marks to Range + Add the mark to Escaped XSS (#5531)
* [ASM] RASP span metrics (#5542)
* [ASM] Upgrade WAF to version 1.18 (#5546)
* [ASM] Remove the need to pass httpcontext to SecurityCoordinators (#5548)
* [ASM][IAST] Session Timeout vulnerability (#5559)
* [ASM][IAST] Fix System.Text.Json: Properly implement GetRawText() aspect (#5572)
* [ASM] Fix null ref (#5596)

### Miscellaneous
* Bail out of instrumentation in SSI when an unsupported platform is detected (#5524)
* Don't instrument most `dotnet` SDK calls (#5564)
* [Test Package Versions Bump] Updating package versions (#5569)
* [Test Package Versions Bump] Updating package versions (#5585)
* Crash tracking (#5451)

### Build / Test
* Update `CODEOWNERS` for APM SDK IDM ownership (#5525)
* [All Natives] Fix C5105 Warning for Windows Native Projects (#5541)
* Update lib-injection docker image tags (#5544)
* Try fixing flake in `TelemetryControllerShouldUpdateGitMetadataWithTelemetry` on macOS (#5547)
* "Manually" install MSI dependencies instead of using choco install (#5553)
* Update the .DotSettings in `_build` (#5555)
* Remove span count assertions from Azure Function tests (#5556)
* [Tracer] scrub `_dd.agent_psr` from test snapshots (#5562)
* If a lot of snapshots have changed, we should check them all (#5563)
* [Build] Fix chiseled smoke tests jobs + capture coredump when crashing in all smoke tests jobs (#5570)
* Failing serverless tests are not reported in CI (#5574)
* [Tests] add null checks in `VerifyHelper` (#5575)
* Fix dependabot and improve `GeneratePackageVersions` (#5579)
* Disable automatic flush in AgentWriterTests.FaultyApi (#5581)
* Improve lib-injection tagging script (#5598)
* Bump Fody from 6.8.0 to 6.8.1 in /tracer/src/Datadog.Trace (#5576)
* [Tracer][Tests] scrub `_dd.agent_psr` tag from `TraceAnnotationsTests` snapshots only (#5591)


[Changes since 2.51.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.51.0...v2.52.0)


## [Release 2.51.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.51.0)

## Summary

- [APM] Fix rare `TypeLoadException` when running instrumented code
- [APM] Fix issue with runtime metrics that could cause memory usage to be reported as negative on x86
- [IAST] Directory listing leak vulnerability detection (Kestrel)
- [ASM] RASP: SSRF blocking. LFi reporting.
- [CI Visibility] Early Flake Detection
- [CI Visibility]  Selenium + RUM support
- [Dynamic Instrumentation] Support pointer and pinned local
- [Profiler] Several fixes

## Changes

### Tracer
* Encode the last seen Datadog span ID within `tracestate` (#5176)
* Check to ignore Activity when creating TraceID (#5318)
* read variable responsible for enabling SCA (#5432)
* Fix sending `Content-Length: 0` when using chunked-encoding (#5445)
* Add full support for multipart form requests (#5448)
* Avoid batching updates in runtime metrics (#5469)
* Update `RegexBuilder` to accept a `Timeout` so we can reduce flake (#5471)
* [Tracing] sampling code cleanup (#5477)
* Switch memory mapped counters to unsigned (#5480)
* [Dynamic Instrumentation] Add 'connectionString' to the list of redacted values (#5487)
* [Dynamic Instrumentation] Do not create probe processor and rate limiting for unbound line probes (#5503)
* [Dynamic Instrumentation] Consolidate PII redaction keys for all libraries. (#5522)

### CI Visibility
* [CI Visibility] Early Flake Detection (#5320)
* [CI Visibility] - Improvements to the `dd-trace ci ...` commands (#5468)
* [CI Visibility] - Selenium + RUM support (#5505)
* [CI Visibility] - Ensure continuous profiler flush on CI Visibility close method (#5513)
* [CI Visibility] - Fix force Evp proxy environment variable (#5526)
* [CI Visibility] Add linux `whereis` command as a fallback to locate the target binary. (#5532)

### ASM
* [ASM][IAST] Add Directory listing leak vulnerability (kestrel) (#5475)
* [ASM] change env variable name to remove experimental keyword (#5478)
* [ASM][IAST] Add exception for Vary: Origin (#5486)
* Send Rasp settings. Change codeowner file for snapshots. (#5490)
* [ASM] RASP: Lfi reporting (#5491)
* [ASM] Rasp: Block SSRF attacks (#5507)
* [ASM] Add stack traces to the span for RASP vulnerabilities (#5515)
* [ASM] Add RASP telemetry (#5527)

### Continuous Profiler
* [Profiler] Fix crash in Sampler at shutdown (#5483)
* [Profiler] Fix various thing in the profiler testing infrastructure (#5495)
* [Profiler] Fix bug debug info store & line of code (Code viewer) (#5496)

### Debugger
* [Dynamic Instrumentation] Fix `System.ArgumentNullException` while processing span decoration probes with empty tags (#5444)
* [Debugger][Test] skip some tests that fail in `DEBUG` mode (#5452)
* [Dynamic Instrumentation] DEBUG-2320 Support pointer and pinned local (#5464)
* [Dynamic Instrumentation] DEBUG-2321 Add local pinned and pointer for instrumentation verification (#5465)
* [Dynamic Instrumentation] DEBUG-2322 Find correct member ref based on best candidate (#5467)
* [Dynamic Instrumentation] Fix PinnedLocalTest (#5511)

### Serverless
* [Serverless] add `CI_COMMIT_TAG` to be sent downstream (#5460)

### Fixes
* Fix nullable reference bugs in Kinesis integration (#5528)

### Build / Test
* Avoid more flake in smoke tests (#5413)
* Try again to fix dd-trace build (#5429)
* Refactor test infrastructure to support chunked encoding/gzip correctly (#5446)
* Add testing of `IMultipartApiRequest` for UDS, streams and gzip (#5447)
* [CI] Minor cleanup (#5450)
* Fix dotnet_tool build (#5470)
* Fix some flaky tests in IAST and sampling (#5472)
* Ignore expected CI Visibility error (#5482)
* [CLI Tool] Updated COMPlus_EnableDiagnostics Message  (#5485)
* Simplify CI Visibility snapshot names (#5488)
* [CI] Fix flake in Git Telemetry (#5497)
* Remove direct references to Datadog.Trace from Security samples (#5500)
* Fix DSM SQS tests (#5530)

### Miscellaneous
* Calltarget `ref struct` support (#5442)
* [APM] Add git reference to application telemetry (#5459)
* Update WAF to version 1.17 (#5463)
* Don't send errors from Exceptions during requests to RCM (#5466)
* Fix RegisterIastAspects signature (#5474)
* Fix git metadata collection (#5489)
* Fix race condition when initializing metadata (#5508)
* Remove some write flags from GetModuleMetaData calls (#5517)
* Prefix dynamic assemblies with "Datadog." (#5523)
* Include inner exceptions in the telemetry logs (#5529)


[Changes since 2.50.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.50.0...v2.51.0)


## [Release 2.50.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.50.0)

## Summary

- [CI Visibility] - Improvements for MSTest: custom `TestMethod`, custom `DisplayName`, and missing tests
- [IAST] - NHibernate SQLI vulnerability detection
- [ASM] - Add support for null-returning controller actions
- [Dynamic Instrumentation] - Improvements to async method handling
- [Dynamic Instrumentation] - Improvements to symbol database

## Changes

### Tracer
* [ASM] Report external wafs headers (#5178)
* Add rate limit for the log written by `TraceRateLimiter` (#5229)
* Optimize HttpMessage.GetContentEncoding using spans (#5301)
* Use `TraceId128` in log instead of `TraceId` (#5312)
* Use vendored span in HexString (#5313)
* Add support for span links (#5354)
* [Tracing] Add `IsRemote` to `SpanContext` (#5385)
* Adding nullability to CallTarget code and null checks to the ducktyping constraints proxy (#5393)
* Add try/finally to Msmq integration (#5457)

### CI Visibility
* [CI Visibility] - New CI Visibility code coverage algorithm (#5254)
* [CI Visibility] Fix some test to avoid flakiness on retries. (#5325)
* [CI Visibility] - MSTest2 Improvements and Fixes (#5381)
* [CI Visibility] - Fix ITR Code Coverage collector attach algorithm (#5412)
* [CI Visibility] - Find .git folder when using GetFrom method as a fallback (#5425)

### ASM
* [ASM][ApiSecurity] Change Api Securitysampling algorithm (#5257)
* [ASM] never log WAF at debug level, since (#5295)
* [ASM] Dont deserialize rcm payloads until they are needed for memory optimization (#5296)
* [ASM] Fix our legacy encoder benchmarks memory leak  (#5308)
* Fix how security settings are read (#5317)
* [ASM] Ensure new sample and agent are used on each test (#5339)
* [ASM][IAST] NHibernate support (SQLI Vuln) (#5347)
* [ASM] Fix nullreference exception escalation on response body instrumentation for NET Fx (#5365)

### Continuous Profiler
* [Profiler] Use a homemade implementation of linked-list (#5284)
* [Profiler] Add FlushProfile public method (#5303)
* [Profiler] Remove flakiness for GC CPU comsumption (#5323)
* [Profiler] Add callstack provider (#5328)
* [Profiler] Avoid named pipe test flackiness (#5331)
* [Profiler] Bump to libdatadog 8 (#5348)
* Update libunwind to 1.8.1 (#5358)
* [Profiler] Fix bug in case of Agent error with .NET Framework (#5368)
* Include the libunwind double-free fix (#5397)
* [Profiler] Upgrade cppcheck to 2.12 (#5398)
* Fix profiler integration tests (#5423)
* [Profiler] Move GetAppDomain to ManagedThreadInfo (#5427)
* [Profiler] Pass memory_resource around (#5434)
* [Profiler] Fix possible crash when Agent does not answer namedpipe connection (#5437)
* [Profiler] Fix use-after-free ASAN diagnostic (#5441)

### Debugger
* [Dynamic Instrumentation] Consider 3rd party assemblies on SymDB (#5380)
* [Dynamic Instrumentation] Support legacy endpoint for diagnostics uploading (#5456)
* [Dynamic Instrumentation] Reduce allocations in probe processing (#5132)
* [Dynamic Instrumentation] Handle Out Of Range exception in SymDB (#5162)
* [Dynamic Instrumentation] Fix number of locals in async method (#5131)
* [Dynamic Instrumentation] Add NotCapturedReason for unreachable local var value in async method (#5161)
* [Dynamic Instrumentation] Normalize redaction keywords + add missing keywords (#5350)
* [Dynamic Instrumentation] Acknowledge log probe capture limits (#5364)
* [Dynamic Instrumentation] Added emitting status for probes (#5372)
* [Dynamic Instrumentation] Introduce diagnostics endpoint (#5373)
* [Dynamic Instrumentation] Temporary disable system tests (#5411)
* [Dynamic Instrumentation] Fix type of local in async method (#5414)
* [Dynamic Instrumentation] Fix probe status upload + refactor upload process (#5422)

### Exception Debugging
* [Exception Debugging] Introducing the Exception Debugging product (#5163)
* [Exception Debugging] Minor post-merge fix to Exception Debugging unwinding logic (#5327)
* [Exception Debugging] Better communicate non-captured exceptions (#5371)
* [Exception Debugging] Enhanced the reporting of non-captured exceptions (#5391)

### Serverless
* [Serverless] add serverless benchmarks (#5374)
* [Serverless] update benchmark variables (#5409)

### Fixes
* Add some more `#nullable enable` (#5332)

### Build / Test
* Fix 2.7.0 XUnit tests (#5341)
* Update CI support for release branches (#4811)
* Add explicit "clean" step to clone repo (#5309)
* Clean dangling AgentWriter instances in unit tests (#5311)
* Fix lib-injection container images (#5322)
* Increase the margin for the number of threads in RuntimeMetricsWriterTests (#5329)
* Remove automatic deploy to di (#5330)
* [Test] Running AspNetCore5IastTestsFullSampling Tests Serially (#5333)
* Disable inlining for restsharp exploration tests (#5335)
* Start pushing `latest_snapshot` images for lib-injection images (#5336)
* Filtering out Timer ExitApp span (#5337)
* [Test Package Versions Bump] Updating package versions (#5338)
* [ci] Add oci package build (#5340)
* Update CODEOWNERS file for MethodSymbolResolver.cs (#5342)
* [Build] Extend Azure Service Bus testing from versions 7.4.x - 7.17.x (#5343)
* Disable Inlining to 0 for both Cake & swashbuckle tests (#5344)
* Disabling ASM Throughput Job  (#5345)
* Running all WafLibraryRequiredTest tests serially (#5346)
* Exclude known error from smoke tests (#5349)
* Update some packages (#5353)
* Fix some warnings in the samples (#5366)
* separate DSM tests for more clarity (#5367)
* Fix smoke test issue and pin versions (#5376)
* Fix some more build warnings from the samples (#5378)
* Don't print snapshots diff unless running in CI (#5379)
* [Auto instrumentation generator] Add support for nested types (#5382)
* K8s Lib Injection: Migration (#5383)
* Try fix macos unit test crash (#5384)
* Try working around missing Docker Compose v1 in hosted runners (#5386)
* _Really_ clean up before doing anything (#5387)
* Only publish `:latest` lib-injection container images on merges to master (#5388)
* Temporarily disable profiler CppCheck (#5389)
* Split the macos build into 2 jobs and parallelise (#5390)
* Ensure we also clean hidden folders (#5399)
* Use docker mirror image in GitLab instead of dockerhub (#5401)
* Remove direct reference to Samples.AspNetCore.RazorPages from integration test project (#5402)
* Set the obfuscation querystring regex to something large to avoid flake in integration tests (#5403)
* Don't specify port for Yarp test to avoid flake (#5404)
* [Test Package Versions Bump] Updating package versions (#5405)
* Update approvals for debugger async tests (#5406)
* Update GitHub token to one that's not about to expire (#5407)
* Ignore complaints from NuGet about out of support packages (#5415)
* Add an explicit "clean docker" step (#5417)
* Don't re-build everything when building the runner in CI (#5424)
* Bump the timeout of the integration_tests_windows stage (#5426)
* Bump the macos timeout (#5430)

### Miscellaneous
* [Tracer][Logs] ILogger sample in Azure Functions (#4065)
* [DSM] - Use the same header adapter on get and put (#5361)


[Changes since 2.49.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.49.0...v2.50.0)


## [Release 2.49.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.49.0)

## Summary
* Significantly improved runtime metrics performance
* Fixes for MSTestV2 integration on .NET Framework
* Fixes for IbmMq instrumentation for DSM
* Added additional integration and improvements for IAST
* Added `DD_TAGS` to snapshot query parameter for Dynamic Instrumentation

## Changes

### Tracer
* [Tracing] Support configuring `DD_TRACE_ENABLED` remotely (#5181)
* Add support for `DD_DOGSTATSD_URL` (#5224)
* Minor (potential) fixes for `NullReferenceException` (#5230)
* Warm up the query string obfuscator regex (#5266)
* Include the trace sampling priority in the span debug log (#5274)
* [Tracer] Include propagation style in the configuration log (#5275)
* Fix errors identified from telemetry (#5279)
* Allow skipping span generation in `ProcessStart` integration (#5280)
* Don't allow adding `null` to the GRPC headers (#5286)
* Add `meta_struct` capability to the tracer (#5287)
* Handle case where `SetExceptionTags()` throws (#5291)
* Use vendored spans in tags generation (#5298)
* Optimize runtime metrics (#5304)
* [Tracing] Update instrumentation point for DD_TRACE_DELAY_WCF_INSTRUMENTATION_ENABLED=true (#5206)

### CI Visibility
* [CI Visibility] - Enable snapshot testing of current testing framework implementations (#5226)
* [CI Visibility] - Add a rate limit to the warning message of the OriginTagTraceProcessor (#5261)
* Disable profiling in benchmarks (#5262)
* [CI Visibility] Fix MSTestV2 integration on .NET Framework (#5269)

### ASM
* [ASM][IAST] Insecure Auth Vulnerability (#5148)
* [IAST] Added tests cases for Custom Manual and Attribute spans (#5218)
* [ASM][IAST] Support manual JSON deserialisation (System.Text.Json)  (#5223)
* [IAST] XSS vulnerability (#5231)
* [ASM] Rework encoder telemetry and logs (#5234)
* [ASM][IAST] Support manual JSON deserialisation (Newtonsoft.Json) (#5238)
* [IAST] Set redaction config values according to documentation (#5242)
* [ASM] Add processors and scanners to ruleset  (#5248)
* [ASM][IAST] Support manual JSON deserialisation (JavaScriptSerializer) #5238  (#5251)
* [ASM] Exclude NHibernate from callsite instrumentation (#5265)
* [ASM][IAST] Configure maximum IAST Ranges (#5292)
* [ASM] Deactivate benchmark for legacy encoder to help CI (#5299)
* [IAST] Vulnerability and Evidence truncation (#5302)
* [ASM] Try fix memory buildup in asm benchmarks removing destructor in Obj (#5305)
* [ASM] Add dummy agent writer for benchmarks (#5307)
* [ASM] - Fix HttpRequestValidationException Error (#5221)
* [IAST] Path in location is always the fully qualified type name (#5256)
* [IAST] Fix version parsing in Dataflow (#5263)

### Continuous Profiler
* [Profiler] Force gen2 GCs to avoid test flakyness (#5273)
* [Profiler] Exclude export error message from flaky test (#5277)

### Debugger
* [Dynamic Instrumentation] Fix not equal (ne\!=) operator in EL (#5212)
* [Dynamic Instrumentation] Remove async void in SymbolsUploader (#5155)
* [Dynamic Instrumentation] Adding ddtags to snapshot query parameter (#5210)

### Build / Test
* Enable Datadog static analysis (#5057)
* Try play asm benchmark only on  appsec changed (#5066)
* Report library configuration through telemetry (#5126)
* Removing check to allow the test to create snapshots (#5246)
* [Tracer] Adding Optional Parameter for MockTraceAgent's WaitForSpans (#5253)
* [Tracer] Fixing Missing Query String for CleanUri_HttpUrlTag Tests (#5258)
* [Tracer] Updating GrpcLegacy Sample App and Tests (#5264)
* Add analyzer to avoid implicitly capturing parameters with primary constructors (#5276)
* add a test case where message attributes are null (integration tests) (#5282)
* Skip .NET Core 2.1 tests on ARM64 (#5283)
* Set big regex timeouts for tests (#5297)
* Running All Datadog.Trace.ClrProfiler.IntegrationTests Tests Serially  (#5310)
* Fix: Skip System.Text.Json tainting tests on netcore3.0 (#5314)
* Skipping 3.0 Snapshot Check (#5316)
* [Tracer] Increasing GraphQL ObfuscationQueryStringRegexTimeout To Prevent Flakes (#5255)

### Miscellaneous
* [DSM] - Fixes for IbmMq instrumentation (#5271)
* Add db name & host to sql injected tags (#5278)

[Changes since 2.48.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.48.0...v2.49.0)


## [Release 2.48.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.48.0)

## Summary

* [Tracing] Swap default propagation styles from `tracecontext,Datadog` to `Datadog,tracecontext`
- [Tracing] Fix bug where dogstatsd tries to send to the wrong hostname
- [Tracing] Fix bug when trace-agent uses chunked responses
- [ASM/IAST] Add detection of Reflection injection vulnerability
- [Continuous Profiler] Enable exception profiling by default
- [Continuous Profiler] Fix race condition in stack unwind
- [DSM] Add DSM support for SQS

## Changes

### Tracer
* Swap default propagation styles from `tracecontext,Datadog` to `Datadog,tracecontext` (#5115)
* [Tracing] special-case the "any" pattern in sampling rules (#5142)
* Remove non-backtracking regular expressions (#5194)
* Fix scenario where dogstatsd tries to send to the wrong hostname (#5222)
* Fix product data collected for tracer flare (#5228)
* Add a `ChunkedEncodingReadStream` to use when talking to the agent (#5241)
* Update `DatadogHttpClient` to support `chunked` encoding (#5244)
* Remove usage of `ArrayPool<T>` from `ChunkedEncodingReadStream` (#5247)

### CI Visibility
* [CI Visibility] Sanitize git get-objects output (#5232)

### ASM
* [ASM] Rasp callsite instrumentation (#5186)
* [ASM] increase waf timeout on flaky unit tests (#5196)
* [IAST] Enabled hash in integration tests (#5205)
* [IAST] Add support to AspectMethodReplace with struct arguments (#5213)
* [ASM][IAST] Reflection Injection (#5219)
* [ASM] Update RASP snapshots (#5233)
* [ASM] handle array list in legacy encoder (#5239)
* [ASM] Fix null reference exception (#5243)

### Continuous Profiler
* [Profiler] Refactor to optimize samples collection (#5174)
* [Profiler] Optimize AppDomainStore (#5175)
* [Profiler] Detect Single Step Instrumentation (#5184)
* [Profiling] Reduce available symbols (#5195)
* [Profiler] On linux we may crash if we unwind a thread that was already unwinding its own callstack (#5197)
* [Profiler] Cleanup compilation warnings (#5201)
* [Profiler] Enable exception profiling by default (#5202)

### Miscellaneous
* [Test Package Versions Bump] Updating package versions (#4972)
* DSM support for SQS (#4973)
* refactor SQS send/receive instrumentation code (#5120)
* [Documentation] Add a sample that configures an ASP.NET Core app with OpenTelemetry (#5203)
* Support DOTNET_EnableDiagnostics in dd-dotnet (#5208)
* Move DSM checkpointing responsibility for Kafka from API method to integration (#5211)
* Use vendored unsafe class instead of emitting IL (#5215)
* IntegrationMapper.ConvertType simplification and Ducktype optimization (#5216)

### Build / Test
* Add testing for AWS Lambda on .NET 8 (#5236)
* Don't require additional Windows SDK for Nuke desktop notification (#5192)
* Tweak OpenTelemetry sample (#5204)
* Add IntegrationIdExtensions.cs to codeowners common files (#5217)
* Force update to latest Octokit version (#5249)
* Missing generated aspects (#5225)

[Changes since 2.47.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.47.0...v2.48.0)


## [Release 2.47.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.47.0)

## Summary

* [CI Visibility] - Add configure jenkins command in dd-trace
* [CI Visibility] - Add GAC installation feature for .NET Framework
* [ASM] - Add API Security for .NET Framework
* [ASM] - Add nosql (Mongo), stack trace leak, and xpath injection vulnerability detection
* [Profiler] - Add high/low thread count metrics
* [Dynamic Instrumentation] - Add `instanceof`, `isDefined`, parent type, static, public, and protected members to expression language
* [DSM] - Simplify DSM pathway context inheritance

## Changes

### Tracer
* Make MessagePack compatible with AOT compilation (#5092)
* Fix JSON.NET warnings for NativeAOT (#5122)
* Change AsyncManualResetEvent to use a TaskCompletionSource<bool> (#5165)
* [Tracing][ASM] http query string obfuscation should be case-insensitive (#5188)

### CI Visibility
* [CI Visibility] - Add intelligent test runner CorrelationId support (#5111)
* [CI Visibility] - Add support for event proxy v4 endpoint (gzip support) (#5114)
* [CI Visibility] - Include GAC installation feature to fix compatibility with .NET Framework (#5129)
* [CI Visibility] - Update CI specs (#5137)
* [CI Visibility] - Add configure jenkins command in dd-trace ci (#5158)
* [CI Visibility] Small optimizations (#5160)
* [CI Visibility] GAC commands in dd-trace (#5167)
* [CI Visibility] - Add netcoreapp2.x support for dd-trace GAC commands (#5173)
* [CI Visibility] - Fix DiscoveryService Agent configuration callback (#5187)
* [CI Visibility] Fix MakeRelativePathFromSourceRoot method when the path is invalid (#5189)
* Changes missing on the SCI git metadata spec (#5082)

### ASM
* [ASM] Add timeouts to the tokenizers regex (#5083)
* [ASM] Allow 0 values for iast regex timeout (#5139)
* [ASM] Fix of Context's disposing too early + new encoder's limits bug (#4884)
* [ASM] Api security for netfx (#4942)
* [ASM][IAST] MongoDB Integration (#4995)
* [ASM] Adapt ASM benchmarks (#5010)
* [ASM][IAST] New scrubbing for location data (#5047)
* [ASM] Concatenate the results of multi-WAF runs (#5055)
* [ASM] Stack trace leak vulnerability detection (#5067)
* [ASM] Xpath injection vulnerability (#5113)
* [ASM][IAST] Test IAST enum (#5116)
* [ASM] Exposes and test ephemeral address (#5121)
* [ASM] Fix flaky test (#5123)
* [ASM] Prevent null references: harden ControllerExtensions integration (#5124)
* [ASM] Fix log messaage for sys tests (#5135)
* [ASM] Add RASP configuration settings (#5136)
* [ASM][IAST] Fix Tests Location  (#5143)
* [ASM] Update waf to 1.16.0 (#5164)
* [ASM] Fix building IAST instrumented tests on macOS + increase QoL on macOS (#5169)
* [ASM] when appsec rules files is not found, dont continue init process and log confusing messages (#5171)
* [ASM][IAST] Fix weakcipher on macos (#5172)

### Continuous Profiler
* [Profiler] Refactor with a support for named pipes to communicate with Datadog Agent  (#4820)
* [Profiler] Remove unused statistics method in StackSamplerLoop (#5101)
* [Profiler] Add high/low thread count metrics (#5138)

### Debugger
* [Dynamic Instrumentation] Add probe-id tag to metric probe (#5023)
* [Dynamic Instrumentation] Send metric duration in case of evaluation error (#5059)
* [Dynamic Instrumentation] Support `isDefined` in expression language (#5021)
* [Dynamic Instrumentation] Fix EL operation names (#5022)
* [Dynamic Instrumentation] Add `instanceof` expression to EL (#5024)
* [Dynamic Instrumentation] Support parent type static public and protected members in EL (#5026)
* [Dynamic Instrumentation] Add @exception to locals (like @return) (#5051)
* [Dynamic Instrumentation] Replace @exceptions with @exception in template tests (#5140)
* [Dynamic Instrumentation] Scrub stacktrace value in probe tests snapshots (#5149)

### Build / Test
* Update OpenTelemetry snapshots for 1.7.0 (#4978)
* Update CosmosDb snapshots and csproj to ignore .NET Standard warning (#4979)
* Update PublishAotCompressed and enable LZMA compression (#5070)
* Fix `Non-serializable data ('System.Object[]') found` in tests (#5089)
* Stop rebuilding dddotnet (#5103)
* Fix instrumentation definitions source generator IDE performance (#5108)
* Test source generators for incrementality (#5109)
* [Build] Update the ubuntu Microsoft-hosted agents (#5117)
* Fix Debugger's snapshot tests (#5125)
* Avoid using dotnet run in nuke (#5127)
* [Build] Finish updating recent snapshots (#5130)
* fix unit test broket on master after merge in wrong order (#5133)
* Force execute permissions on OSX (#5145)
* Fix the issue of not having branch name when azure pipeline works with a detached HEAD (#5146)
* Output branch name to console output (#5150)
* [APM] Move common (more) files ownership on tracer folder to APM group (#5151)
* Add a fast developer loop option to the build project. (#5152)
* Create and publish arm64 version for docker image `latest_snapshot` (#5170)
* Default to .net core runtime on Linux in dd-dotnet (#5177)
* [Build] Fix dd-trace-dotnet:latest_snapshot image for system-tests (#5182)
* [APM] Move common files ownership on tracer folder to APM group (#5147)
* [tests] remove unused front-end files in sample/test web apps (jQuery, Bootstrap, fonts) (#4797)

### Miscellaneous
* simplify & fix DSM pathway context inheritance (#5074)


[Changes since 2.46.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.46.0...v2.47.0)


## [Release 2.46.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.46.0)

## Summary

* [Tracing] Add support for matching sampling rules by resource name and span tags, and for using glob patterns
* [Tracing] Add support for tracer flare for faster support resolution
* [CI Visibility] Reduce overhead of intelligent test runner, payload upload, and git unshallow
* [IAST] Add support for header injection vulnerability
* [IAST] Fix false-positive related to small-integer string cache
* [Serverless] Report exception details to Lambda extension

## Changes

### Tracer
* Add `DD_TRACE_SAMPLING_RULES_FORMAT` setting (#4984)
* [tracer] Match sampling rules by resource name and span tags (#5013)
* [Tracer] Update signature parsing in the tracer's native library to account for `ELEMENT_TYPE_PTR` byte (#5042)
* [Tracer] Send the Datadog-Entity-ID header, containing either the container-id or the cgroup inode if available (AIT-9281) (#5058)
* `NullConfigurationSource` should implement `ITelemetredConfigurationSource` (#5033)

### CI Visibility
* [CI Visibility] - Update Code Coverage percentage reporting (#5032)
* [CI Visibility] - Improve git upload logic (#5039)
* [CI Visibility] - Intelligent Test Runner: reduce overhead of the default branch (#5041)
* [CI Visibility] - Enable AutomaticDecompression on CI Visibility http clients (#5043)
* [CI Visibility] - Add support for GZip compression in Multipart payloads (#5060)
* [CI Visibility] - Fix exception when the CodeCoverage environment variable value is null (#5063)
* [CI Visibility] - TestPlatform AssemblyResolver .ctor integration (#5088)
* Ignore TestPlatform SDK assembly resolve error from CI CheckBuildLogs (#5084)

### ASM
* [ASM] IAST Header injection vulnerability detection. (#4981)
* [ASM] Dont catch CallTargetBubbleUpException native side, like on managed side (#5034)
* [IAST] SourceType refactor (#5037)
* [ASM] Add max concurrent request setting for api sec (#5048)
* [IAST] Dani/asm/small string cache bugfix (#5064)

### Dynamic Instrumentation
* [Dynamic Instrumentation] Upload symbols to SymDB (with System.Reflection.Metadata) (#4782)
* [Dynamic Instrumentation] Made the captured members size flexible due to `IndexOutOfRangeException` (#5099)

### Serverless
* Fix AWS Lambda tests (#5050)
* [SLES-1357] set exception on the aws.lambda span (#5054)

### Build / Test
* [Build] adds a notification on build end (#5008)
* Add an API to create a suspended process (#5015)
* Convert integration tests to async (#5018)
* bump default kafka lib version in sample app to solve a bug with mac (#5028)
* AutoGenerator bug fixes (#5029)
* [IAST] Folder casing fix (#5035)
* Use native debugging for procdump (#5046)
* [IAST] Removed Activator calls in SourceGenerator for performance reasons (#5052)
* Minor CI fixes (#5056)
* Fix BenchmarkTests civisibility reporting (#5069)
* Fix failing GraphQL tests on .NET Core 2.1 on alpine (#5075)
* Dani/asm/source generator refactor (#5078)
* Shorting the symbol extractor tests approval names (#5079)
* Fix trimming file (#5080)
* Disable code coverage unless forced (#5090)
* Suppress build warnings we don't care about (#5096)
* Skip debugger `SymbolExtractorTest` tests (#5095)

### Miscellaneous
* Reenable tracer flare and handle debug request (#5040)
* Fix - Change DelegateInstrumentation set continuations behaviour to copy Calltarget (#5049)
* Disable remote configuration in Serverless and CI scenarios (#5053)
* Always log rejit errors (#5061)
* Include telemetry data in tracer flare (#5062)
* Update some Github docs (#5077)

[Changes since 2.45.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.45.0...v2.46.0)


## [Release 2.45.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.45.0)

## Summary

* [Tracing] Fix trace context propagation when instrumenting a YARP reverse proxy
* [dd-dotnet tool] Detect when aspnetcore out-of-process is not initialized
* [ASM] Update waf 1.15.1 and rules 1.10.0
* [ASM] Fix incorrect encoding of route data in WAF

## Changes

### Tracer
* [Tracing] Fix trace context propagation when instrumenting a YARP reverse proxy (#5025)
* [Tracer] Update SNS integration (#4712)
* Add `PushStream` support to `IApiRequest` and support chunked-encoding (#4989)
* Add peer.hostname tag to grpc clients (#4992)
* Make custom sampling rules case-insensitive (#4999)

### ASM
* [ASM] Update waf 1.15.1 and rules 1.10.0 (#4958)
* [ASM] Fix path params not being all transformed to waf encodable values (#5011)
* [ASM] Division by zero could happen if param was 0 and apisecurity is enabled (#4975)

### Tools
* Detect when aspnetcore out-of-process is not initialized (#5012)

### Build / Test
* [ASM][IAST] Fix macOS build for IAST Instrumented tests (#4993)
* [Build] Fix Tracer Native Build on MacOS ARM64 (#4969)
* Change the echo output in Samples.Console (#4982)
* More workarounds for Rider/NuGet bug (#4986)
* Try to fix the RedirectInput test (#4998)
* Explicitly sort files before generating missing nullability csv (#5000)
* speedup CI step verify_files_without_nullability (#5003)
* Disable inlining on automapper tests (#5004)
* Remove SA1010 exclusions (#5007)
* Make sure OsX ITests don't require dd_dotnet stuff (#5009)
* little quality of life improvements on integration tests (#5016)
* Fix OSX solution filter (#5027)
* Small fixes for `MockTracerAgent` and `MockHttpParser` parsing (#4988)
* Refactor `MockTracerAgent` to allow sending custom responses for any endpoint (#4997)

### Miscellaneous
* Making RCM async (#4996)
* Add helpers for creating a sentinel file and for zipping debug logs (#4987)
* Add `TracerFlareApi` implementation for sending requests to endpoint (#4990)
* Add remote-configuration + manager support for tracer flare (#4991)
* Add nullable annotations to the datadog logging files (#4994)
* Add install signature to app-started telemetry event (#5002)
* Restore log level after tracer flare (#5017)
* Temporarily disable the tracer flare functionality (#5036)

[Changes since 2.44.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.44.0...v2.45.0)


## [Release 2.44.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.44.0)

## Summary

- [Tracer] Add support for NUnit 4.0. and Aersospike 7.0.0+
- [Tracer] Add workaround for NGEN bug in .NET runtime
- [Tracer] Add logs inject + agentless logging support for Microsoft.Extensions.Telemetry
- [ASM] Missing HSTS header and unvalidated redirect vulnerability detection
- [Dynamic Instrumentation] Added type support for PII redaction

## Changes

### Tracer
* Add global tags to dynamic config (#4901)
* Revert "Add CorProfilerInfo7::ApplyMetadata call" (#4945)
* Add logs injection + direct log shipping for Microsoft.Extensions.Telemetry (#4951)
* Add support for NUnit 4 (#4959)
* Un-skip manual instrumentation tests and fix flake (#4960)
* Stop caching exceptions in lazy (#4962)
* Add support for aerospike v7 (#4974)
* [IAST] Added missing nullable enable (#4977)

### ASM
* [ASM] Hsts header missing vulnerability (#4873)
* [IAST] Unvalidated redirect vulnerability detection (#4925)
* Add fix for null key in `SecurityCoordinator` (#4961)
* [IAST] Hardcoded Secrets location bugfix (#4965)
* [ASM] Add client IP feature to the AspNetMvc integration (#4970)

### Dynamic Instrumentation
* [Dynamic Instrumentation] Added type support for PII redaction (#4941)

### Build / Test
* Increase the dd-dotnet artifact tests timeout to 30 seconds. (#4947)
* Remove test environment variable in Samples.Console (#4948)
* [Build/Test] Add GitHub Action to track files without nullable reference types (#4954)
* [Test Package Versions Bump] Updating package versions (#4956)
* Add workaround for Rider bug (#4976)


[Changes since 2.43.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.43.0...v2.44.0)


## [Release 2.43.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.43.0)

## Summary

- [Tracing] Add support for WCF Web HTTP
- [Tracing] Add support for Npgqsl v8.0.0 and ServiceStack.Redis v8.0.0
- [Serverless] Remove up to 100ms latency in AWS Lambda when flushing traces

- [IAST] Trust boundary violation vulnerability detection


## Changes
### Tracer
* Add support for WCF Web HTTP `UriTemplate`s in WCF integration (#4903)
* [DBM] Don't inject DBM attributes into `IDbCommand` twice (#4909)
* Add support for Npgqsl 8.0.0 (#4910)
* Add support for ServiceStack.Redis 8.0.0 (#4911)
* Don't send some error logs to telemetry (#4934)
* Tiny cleanup of static `Tracer` instance usages (#4936)
* Set default batch interval in serverless scenarios (#4946)

### ASM
* [ASM] Handle anonymous types when extracting object (#4865)
* [IAST] Trust Boundary Violation vulnerability implementation (#4896)
* [ASM] Downgrade middleware log if no current span found (#4932)

### Continuous Profiler
* [Profiler] Update managed projects to net462 (#4683)
* [Profiler] Bump libdatadog to 5.0.0 (#4719)

### Dynamic Instrumentation
* [Dynamic Instrumentation] Improved snapshot pruning algorithm (#4893)

### Fixes
* Handle exception in MSMQ integration (#4931)
* Add manual+automatic instrumentation tests + fix `SetUser` bug (#4938)
* Fix recheck interval in DiscoveryService (#4907)
* Add null reference checks to SNS integration (#4917)
* Add null reference checks to elasticsearch7 integration (#4918)
* Fix ASP.NET Core DiagnosticObserver bugs (#4920)
* Add null reference checks to StackExchange.Redis integration  (#4921)
* Add null reference checks to RabbitMq integration (#4922)
* Fix bugs with DogStatsD when using named pipes or UDS (#4933)
* Wire up the DD_TRACE_BATCH_INTERVAL setting (#4940)
* [ASM] Add null check for content body before running security checks (#4950)

### Build / Test
* [Profiler] Adjust profiler tests for .NET 8 (#4908)
* [IAST] Added StringAspects.Concat() micro benchmark (#4713)
* Compile native code with C++20 (#4054)
* Reinstate version mismatch tests (#4879)
* [Test Package Versions Bump] Updating package versions (#4882)
* Remove pre-.NET8 workaround for MacOS in CI (#4888)
* [CI] Make sure all Linux images use Clang 16.0.6 (#4894)
* Attempt to add ignore various C++ warnings/errors (#4898)
* Make the agent check less verbose (#4905)
* Fix memory dumps on artifact tests (#4906)
* Fix AWS SQS test snapshots (#4913)
* Increase timeout benchmarks (#4919)
* Fix `dd_dotnet` version (#4923)
* [Tests] Ignore UDS telemetry test on windows (#4926)
* Sign `dd-dotnet.exe` that we package in MSI (#4939)
* Enable diagnostic messages in dd-dotnet artifact tests (#4944)
* Skip flaky manual instrumentation tests (#4949)


[Changes since 2.42.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.42.0...v2.43.0)


## [Release 2.42.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.42.0)

## Summary

- [Tracer] Update support for W3C interoperability (default propagation, enable 128-bits by default, improve operation names)
- [Tracer] Bundle dd-dotnet tool with installers, for easier onboarding and diagnostics
- [ASM] Support full URL request tainting, HTTP header tainting, X-Content-Type misconfiguration, and hardcoded secret detection
- [ASM] Fix potential native memory management bug
- [DSM] - Add support for IBM MQ
- [Tracer] Add support for .NET 8 GA
- [Tracer] Add support for .NET Remoting

## Changes

### Tracer
* [Tracer] add propagated (`_dd.p.*`) trace tags to the correct spans (#4332)
* Create a better `OperationName` for `Activity`/`OpenTelemetry` (#4700)
* [Tracer] Enable 128 bits by default (#4827)
* [Tracer] Updates Default W3C tracecontext Propagation AIT-8606 (#4859)
* [Tracer] .NET Remoting instrumentation (#4829)

### CI Visibility
* Add support for NUnit 3.14.0 (#4825)

### ASM
* [ASM] Api security foundation for dotnet core  (#4654)
* [ASM][IAST] Hardcoded secrets (#4666)
* [ASM] Taint full url of a request in IAST (#4789)
* [ASM] Enable IAST coverage tests NET8 (#4801)
* [ASM] unknown type to encode: log debug instead of warning (#4809)
* [ASM] Add IAST header tainting integration tests (#4814)
* [ASM] X-Content-Type header missing vulnerability (#4836)
* [ASM] Add the vale of the cookie/header name in source (#4856)
* Revert "[ASM] New marshalling system for Waf.Run calls to improve spe… (#4891)

### Continuous Profiler
* [Profiler] Refactoring to better wrap libdatadog (#4763)
* [Profiler] Add a scenario with obfuscation (#4788)
* [Profiler] Skip LinuxOnly Tests in VS Test explorer (#4803)
* [Profiler] Adjust Linux smoke test to avoid flakiness (#4842)
* [Profiler/CI] Align Cppcheck commandline linux/windows (#4854)
* [Profiler] Fix compilation warnings (#4855)
* [Profiler] Fix code hotspot feature tests (#4890)

### Debugger
* Dudik/instrumentation verification fixes (#4612)
* [Dynamic Instrumentaiton] Enriched probe status uploads with version and runtime id (#4853)

### Data Streams Monitoring
* [DSM] - Initial IBM MQ support (#4776)

### Fixes
* Stop pushing to the reliability environment (#4810)
* Tiny fix for crashing if `DD_PROFILER_ENABLED` is not set (#4849)
* Fix `NullReferenceException` in SQS integration (#4860)

### Build / Test
* Build standalone trimmed version for net7.0 (#4727)
* [Test Package Versions Bump] Updating package versions (#4806)
* Fix flaky DSM transport test (#4826)
* Properly read the installed tracer version in dd-dotnet (#4828)
* Fix `config_norm_rules.json` and `config_prefix_block_list.json` (#4830)
* [CI] Rerun waf download If it times out (#4838)
* [Test] Add propagator injection unit tests using 128-bit trace-ids (#4840)
* Try enabling crash dumps in artifact tests (#4841)
* Try to fix flake in hardcoded secrets test (#4843)
* Try to fix the pipeline monitor (#4844)
* [Test Package Versions Bump] Updating package versions (#4846)
* [CI] Delete previously generated files on Windows (#4848)
* Update xunit testing to latest (#4850)
* [Build] Update deb/rpm packaging with arm64 variant (APMON-377) (#4857)
* Re-instate the building of the system-test docker images (#4858)
* Add dd-dotnet to path on Windows (#4863)
* Handle ctrl+c in dd-dotnet (#4864)
* Add dd-dotnet to path on Linux (#4866)
* Update to .NET 8 GA release (#4869)
* Fix system-test snapshot image creation (#4871)
* Actually, really, definitely, fix the system-tests docker image (#4874)
* Run ARM64 integration tests against .NET 8 (#4875)
* Add testing for Microsoft.Data.Sqlite (#4881)
* Fix the system-test docker images once and for all (#4883)
* [ASM] Fix snapshot (#4886)
* Fix localstack not starting issue (#4895)

### Miscellaneous
* Add full null checking to MongoDB and AWS.SDK integrations (#4815)
* Update source generator to record the "instrumented assemblies" (#4832)
* Add redacted-error-log telemetry collector and sinks (#4833)
* Add redaction of telemetry error logs (#4834)
* Add de-duplication of telemetry logs (#4835)
* Stop recording individual integration telemetry (#4872)
* Record duplicate log count in log-message data (#4885)
* Improve `HostMetadata.OsVersion` value (#4819)


[Changes since 2.41.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.41.0...v2.42.0)


## [Release 2.41.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.41.0)

## Summary

- [Tracer] Improvements to the diagnostic tool
- [Tracer] Bug fixes for mixed-mode assemblies, ducktyping, and `WebRequest` handling
- [Tracer] Provisional support for .NET 8
- [Continuous Profiler] Workaround for unwinding crash
- [Dynamic Instrumentation] Added PII redaction support

## Changes

### Tracer
* Enabled invariant globalization in `dd-trace` tool (#4721)
* Include Datadog.Trace in our root-descriptors file (#4723)
* Diagnostic tool improvements (#4725)
* Use dd-dotnet in dd-trace (#4732)
* Add a better error message when inspecting worker process (#4735)
* Change the installer message in dd-dotnet (#4746)
* Add provisional support for .NET 8 (#4731)
* Add error message when IIS is not found (#4774)
* [Tracer] Elasticsearch Refactor Part 1 (AIT-8764) (#4767)
* Remove the check command on OSX (#4769)
* Update context propagation when using OTEL API is Enabled (#4783)
* Properly feed the arguments to dd-dotnet (#4775)
* 
### CI Visibility
* [CI Visibility] - BenchmarkDotNet + Datadog Profiler  (#4650)

### ASM
* Improve query string obfuscation regex  (#4504, #4764)
* [ASM] Remove debug mode for unit tests (#4728)
* [ASM]Cleanup null chars (#4733)
* [ASM] Update IAST source names (#4755)
* [ASM] Correct location error (#4780)
* [ASM] Join with char separator bug fix (#4793)

### Continuous Profiler
* [Profiler] Workaround to avoid unwinding SIGSEGV signal handler (#4753)

### Debugger
* [Dynamic Instrumentation] Fixed a crash caused by improper handling of module unload (#4779)
* [Dynamic Instrumentation] Added PII redaction support (#4786)
* [Dynamic Instrumentation] Improved probe status polling mechanism + fixed snapshot issues (#4678)

### Serverless
* [Serverless] Support tracing top-level statements for AWS Lambda (#4535)
* [serverless][SVLS-579] Add span error metadata to DD Lambda Extension request headers (#4743)
* [Serverless] [Fix PR-4535] EndInvocationAsync should be awaited. (#4752)

### Fixes
* Handle potential `NullReferenceException` in DSM (#4744)
* [Tracing] Fix WebRequest bug with existing distributed tracing headers (#4770)
* Fix bug when duck typing types with very long names (#4756)
* Avoid loader injection on <CrtImplementationDetails> (#4760)

### Build / Test
* [SLN file] move new test project into `test-applications` solution folder (#4798)
* Bump logger version (#4165)
* [TESTS] Segregate samples logs (#4698)
* [TESTS]Added BenchmarkDotNet debug helper (#4717)
* Update native build to use `/FS` option (#4718)
* Tweak `CopyNativeFilesForAppSecUnitTests` to stop it doing so much work (#4724)
* [Test Package Versions Bump] Updating package versions (#4734)
* Make `compare_throughput` stage more robust (#4739)
* Merge `throughput_appsec` into `throughput` stage (#4740)
* Fix flaky DSM test (#4741)
* [Test Package Versions Bump] Updating package versions (#4742)
* Disable profiling integration tests on non-profiler PRs (#4745)
* [Test Package Versions Bump] Updating package versions (#4758)
* [DD Tool] Port message changes to dd tool (#4762)
* Bump Timeit version to v0.1.14 (#4766)
* [Test Package Versions Bump] Updating package versions (#4773)
* Add missing dependencies to dotnet_tool job (#4777)
* Fix installer smoke tests (#4785)
* Produce "supported versions" artifacts (#4787)
* Fix MSBuild location in Nuke (#4790)
* [Test Package Versions Bump] Updating package versions (#4792)
* Update python packages and use the new image in gitlab (#4794)
* Increase timeout for query string obfuscator unit tests (#4802)
* Try to fix flake in DSM test (#4804)
* Basic smoke tests for .NET chiseled containers (#4805)
* Fix compilation errors in CodeQL job (#4768)

### Miscellaneous
* [DSM] - Lag metrics support (original PR #4574) (#4720)
* Update duck-typing documentation with best-practice recommendations (#4761)
* Add support for NLog 5.2.5 (#4772)
* Update URLs in README.md (#4778)
* Delete Telemetry V1 implementation (#4750)
* Rename TelemetryV2 to Telemetry (#4751)

[Changes since 2.40.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.40.0...v2.41.0)


## [Release 2.40.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.40.0)

## Summary

Fixes a possible application crash when using ASM. This issue was introduced in `2.38.0`. If you are using ASM with `2.38.0` or `2.39.0`, please upgrade to `2.40.0`.

## Changes

### CI Visibility
* [CI Visibility] Add support for AWS Code Pipeline (#4714)

### Continuous Profiler
* [Profiler] Add GC benchmarks for Windows (#4708)
* [Profiler] Add Profiler_Version as exported symbol to allow version check in dumps (#4710)

### ASM
* Fix possible application crash (#4726)

### Miscellaneous
* [Tool] Updating Tool checks for Windows scenarios (#4605)

### Build / Test
* Use dd-dotnet in the nuget smoke tests (#4695)
* Fix various GitHub Actions (#4716)


[Changes since 2.39.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.39.0...v2.40.0)


## [Release 2.39.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.39.0)

## Summary

- NLog logs-injection / agentless logging no longer requires configuration changes
- [CI Visibility] Remove ApplicationKey requirement from Intelligent Test Runner and add Unskippable tests support
- [ASM] - Weak-randomness vulnerability detection
- [Profiler] - The profiler takes care of some non-restartable syscalls (ex: `select`, `poll`...): restart them if the profiler interrupted them and/or avoid interrupting them whenever it's possible
- [Profiler] - Fix crash when resolving symbols from unloaded modules (ex: ASP.NET)

## Changes

### Tracer
* Make NLog configuration optional for Logs Injection/Agentless Logging (#4616)
* Introducing the Fault-Tolerant Instrumentation: A Self-Healing Mechanism for .NET Instrumentation Failures (disabled by default) (#4470)
* Add new dd-dotnet tool (#4623)
* [Tracer] Use peer.service as dddbs for DBM when available (#4619)
* [Tracer] add `dynamodb` integration (#4627)
* Adjust default log folder when running on AAS (#4656)

### CI Visibility
* [CIVisibility] Enable GZip compression on agentless mode (#4637)
* [CI Visibility] Intelligent Test Runner - Unskippable tests support (#4645)
* [CI Visibility] Remove ApplicationKey requirement from Intelligent Test Runner (#4659)
* [CI Visibility] Ensure Code Coverage percentage is always a valid number for the backend. (#4661)
* [CI Visibility] Improve unshallowing process with fallback commands (#4663)
* [CI Visibility] LifeTimeManager handling on VSTest (#4671)
* Simplify CiVisibility Telemetry check (#4679)
* [CI Visibility] Add dropped payloads Telemetry metric (#4681)
* [CI Visibility] Fix code coverage reporter (#4689)
* [CI Visibility] Capture network exceptions for telemetry (#4699)
* [CI Visibility] Telemetry metrics (#4596)

### ASM
* [ASM] Implementation of the weak randomness vulnerability detection (#4629)
* [ASM] Fix waf memory tests flakiness (#4636)
* [ASM] Add IAST throughput tests (#4640)
* [ASM] Limit number of same warning messages in waf benchmarks (#4643)
* [ASM] Filter `AspNetCore.Correlation.*` cookies vulnerabilities (#4652)
* [ASM] Taint Newtonsoft .net framework request body parameters (#4669)
* [ASM][IAST] Evidence redaction rules update (#4685)
* [ASM] Refactor the use of enums for WAF return codes (#4688)

### Continuous Profiler
* [Profiler] Add profiler timeit-based benchmarks (#4408)
* [Profiler] Wrap socket syscalls to prevent application errors (#4488)
* [Profiler] Clean up profiler C++ code (#4587)
* [Profiler] Fix flacky unit test on Alpine (#4647)
* [Profiler] POC for named pipes based IPC (#4649)
* [Profiler] Revisit the presence of the wrapping library check (#4655)
* [Profiler] Check choco exit code and retry if needed (#4665)
* [All] Run throughput jobs when they should run (#4670)
* [Profiler] Fix issue with Sentinel One Agent (#4672)
* [Profiler] Clean up profiler benchmark tests (#4673)
* [Profiler] Change Garbage Collector frame layout (#4696)
* [Profiler] Fix unit tests flackyness on Alpine (#4697)
* [Profiler] Fix Preprocessor variable (#4707)

### Debugger
* [Debugger] Run system tests for debugger scenarios (#4657)

### Fixes
* Delete unused `Distribution` metric (#4635)
* Add missing metric in agent writer (#4706)

### Miscellaneous
* [ASM] Move files in incorrect directory (#4687)
* [DSM] - Lag metrics support (#4574)
* Revert "[DSM ] - Lag metrics support (#4574)" (#4704)
* Add support for multiple enums in telemetry source generator (#4631)
* Store CIVisibility (and shared) metrics separately from APM/ASM  (#4634)
* Add artifact tests for the "run" command (#4639)
* Source generate the metric collector implementations (#4642)
* Improve the dd-dotnet.sh error message (#4664)
* Disable LZMA on Linux (#4668)
* Publish dd-dotnet symbols with the proper path (#4674)
* [Tracer][Telemetry] Add incentives to impact the telemetry config when adding an integration (#4701)
* Record TFM value in telemetry (#4702)
* Stop using public properties in built-in record methods (#4703)
* Inject serverless headers in agentless telemetry (#4705)
* [All] Add build-id to Linux binaries (#4711)

### Build / Test
* Add a dd-dotnet test for named pipes (#4646)
* Package dd-dotnet with the tracer (#4648)
* Disable dd_dotnet AOT build in OSX (#4658)
* Updates to source generators (#4660)
* Add copyright headers to source generated code (#4662)
* Add dd-dotnet to bundle nuget package (#4667)
* Add smoke tests for `dd-dotnet.sh` and `dd-dotnet.cmd` (#4675)
* Fix flake in `TracerSettingsTests` due to using environment variables (#4677)
* Try to fix GitLab build (#4684)
* Move `cppcheck` calls to separate stage (#4690)
* Rename intermediate Linux artifacts for consistency (#4692)
* Re-enable runnign the throughput tests on all PRs (#4693)
* Bump timeitsharp version (#4694)
* Try to fix GitLab flake (#4709)


[Changes since 2.38.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.38.0...v2.39.0)


## [Release 2.38.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.38.0)

## Summary

This release mainly contains:
- A _Kinesis_ integration for tracing

## Changes

### Tracer
* [Tracer] add `Kinesis` integration (#4521)
* [ASM] Filter azure assemblies in the stack of vulnerabilities (#4577)
* Lazy initialize the `AggregatedMetrics`. (#4602)
* Fix `HeaderTagsNormalizationFixEnabled` is not saved in settings (#4604)
* Fix race-condition in DuckType (#4608)
* Restrict sending APM-related metrics when running in CI app (#4618)

### CI Visibility
* [CIVisibility] Add code coverage exclusion filters (#4507)
* Allow explicitly disabling CI Visibility (#4550)
* [CI Visibility] `dd-trace ci configure` improvements (#4572)
* [CIVisibility] - Adds support for `System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute` (#4590)
* [CI Visibility] BenchmarkDotNet instrumentation refactor and fixes (#4628)

### ASM
* [ASM] New marshalling system for Waf.Run calls to improve speed and reduce allocations (#4302)
* [ASM] Waf update to 1.14.0 (#4523)
* [ASM] IAST fix for the 0 line bug (#4568)
* [ASM] Add waf benchmark with attack (#4578)
* [ASM] Iast telemetry metrics: executed instrumentation points (#4586)
* [ASM] Update IAST instrumented tests scripts for local debugging (#4595)
* [ASM] Fix IAST MVC telemetry test in Net4 (#4606)
* [ASM] Improve waf benchmarks (#4609)
* [ASM] Add request.tainted metric (#4610)
* [ASM] Update waf ruleset to 1.8 (#4633)
* Skip flaky Waf Memory Tests (#4641)

### Continuous Profiler
* [Profiler] Add missing runtime metrics (#4436)
* [Profiler] Remove unneeded debug logs (to be replaced by frames related metrics) (#4493)
* [Profiler] Add tests for Wrapper library + pthread_create for alpine (#4560)
* [Profiler] Improve integration tests output (#4569)
* [Profiler] Fix log message to have thread id in hexadecimal (#4583)
* [Profiler] Avoid returning managed thread with invalid handle (#4584)
* [Profiler] Fix vcxproj and filters (#4585)
* [Profiler] Add thread start/stop events to timeline (#4597)

### Serverless
* [Serverless][AWS] Fix serialization to use `JsonConverter` (#4559)
* Refactor `LambdaMetadata` settings creation (#4624)
* Disable telemetry metrics when running in serverless environment (#4625)

### Fixes
* Fix runtime metrics bugs + allow DD_TAGS tagging (#4580)

### Build / Test
* Change Samples.TracingWithoutLimits to use Samples.Shared (#3916)
* Swap Samples.WebRequest to use Activity (#4101)
* Assert that we don't timeout for MockTracerAgent (#4486)
* Add a retry to the macos unit tests (#4571)
* Try to remove more flake (#4581)
* Add separate log folder for throughput run (#4594)
* Crank: add logs as artifacts  (#4607)
* Fix HotChocolate tests and bump version to latest (#4614)
* Fix flake in smoke tests (#4617)
* Fix GraphQL integration tests (#4620)
* Fix flake in telemetry metric unit test (#4622)
* Fix `docker-compose stop` related flake (#4626)
* Update CODEOWNERS for serverless (#4630)

### Miscellaneous
* Initial version of the Datadog AutoInstrumentation Generator (#4422)
* [ASM] forgotten user blocking capability (#4545)
* Set the `Integration.Enabled` telemetry flag for direct log submission (#4552)
* [Test Package Versions Bump] Updating package versions (#4555)
* [Tracing] Add first-class tracing support for Azure Service Bus (#4575)
* [DSM] Add datastreams monitoring to Azure Service Bus integration (#4576)
* DuckType improvements (#4582)
* Use alpine base for lib-injection image (#4589)
* Update native log verbosity (#4591)
* [Test Package Versions Bump] Updating package versions (#4593)
* Delete unused helper (#4600)
* Add support for "missing" tag values in telemetry metrics (#4601)
* Support for Delegate instrumentation (#4613)
* Ducktyping `ValueWithType` struct support (#4621)
* Enable v2 telemetry by default (#4638)


[Changes since 2.37.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.37.0...v2.38.0)


## [Release 2.37.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.37.0)

## Summary

[DSM] - Report default time in queue and payload size

## Changes

### Tracer
* [Tracer] Fix telemetry metrics and add validator (#4543)
* [Tracer] use 2^64-1 as the modulo in the sampling formula (#4548)
* [Tracer] Make sure Process is not used concurrently (#4567)

### CI Visibility
* [CI Visibility] `ConfigureCiCommand` fixes. (#4558)
* [CI Visibility] Update CI specs (#4565)

### ASM
* [ASM] Create new appsec waf benchmark with benchmark agent (#4534)
* [ASM] Fix ASM WAF benchmarks (#4547)
* [ASM] DecompileDelegate lib bugfix (#4554)
* [ASM] bugfix - stop misreporting RC update failure (#4557)

### Continuous Profiler
* [Profiler] Add Sample value type provider (#4480)
* [Profiler] Fix race in ManagedThreadList class (#4513)
* [Profiler] Prevent symbols resolution from crashing on Windows (#4564)

### Build / Test
* Add OpenTelemetry Benchmarks (#4381)
* Test Package Versions Bump, Updating package versions (#4539)
* Bump the version of GRPC tested by default (in Windows) (#4542)
* Validate that we only use known configuration keys in telemetry (#4546)
* Fix flake in StackExchange.Redis integration tests (#4549)
* Fix warning in sample (#4551)
* Add a GH action for forcing required checks for version-bump PR to success (#4556)
* Fix version-bump PR forcer action (#4563)

### Miscellaneous
* [DSM] - Default time in queue + payload size (#4520)
* Migrate from Spectre.Console.Cli to System.CommandLine (#4395)


[Changes since 2.36.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.36.0...v2.37.0)


## [Release 2.36.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.36.0)

## Summary

This release:
- Fixes a regression with runtime metrics introduced in 2.31.0 where memory was not reported correctly
- WebRequest 4xx responses will not be reported as error if excluded by `DD_HTTP_CLIENT_ERROR_STATUSES`
- Add support for identifying PCF container IDs
- [ASM] Add support for trusted IP
- [ASM] Add shell commands integration
- [IAST] Add SSRF and LDAP injection vulnerability injection

## Changes

### Tracer
* [Agent] Do not retry response codes: 429, 413, and 408 (#4401)
* [Tracer] Consistent APM tagging for AWS requests (#4474)
* [Tracer] Logs The Setting used by dbm_propagation_mode to TracerManager (#4476)
* [Tracer] _dd.base_service now keeps the original service name when changed (#4481)
* [Tracer] Only tag Spans when DBM TraceParent is Injected (#4483)
* [Tracer] Fix WebRequest span when HTTP status code is 4XX (#4527)
* Add support for identifying Pivotal Cloud Foundry container IDs (#4536)

### CI Visibility
* [CIVisibility] Add new Intelligent Test Runner tags (#4458)

### ASM
* [ASM] Add Shell Commands collection (#4181)
* [ASM] IAST SSRF vulnerability detection (#4451)
* [ASM] Update waf to version 1.12.0 (#4482)
* [ASM] add trusted ip capablity (#4503)
* [ASM] IAST: Ldap injection vulnerability (#4506)
* [ASM] Improve the stack walker performance (#4537)
* [ASM] Filter new assemblies in the vulnerability stack (#4501)
* [ASM] Use of filters in the IAST stack walker (#4522)

### Continuous Profiler
* [Profiler] Clean up logs (#4418)
* [Profiler] Check HRESULT for generic parameter enumeration (#4443)

### Serverless
* [Serverless] Spawn mini agent in GCP & Azure Functions (#4204)

### Fixes
* Fix runtime metric generation (#4531)

### Build / Test
* Run all the system tests in CI (#4416)
* Various CI improvements (#4447)
* Fix GraphQL tests not running against package-versions API (#4455)
* [Build] Stop running master on the weekend (#4467)
* [Test Package Versions Bump] Updating package versions (#4473)
* Bump timeit version (#4478)
* Assorted speed improvements to tests (#4479)
* Fix macOS flaky unit test  (#4484)
* Bump timeitsharp version to v0.0.15 (#4485)
* Update java version to 1.17 (current LTS version) (#4496)
* Update pull_request_template to mention approval requirements (#4505)
* [Test Package Versions Bump] Updating package versions (#4510)
* CI fixes to increase reliability (#4512)
* More CI fixes to reduce flake (#4514)
* [Test Package Versions Bump] Updating package versions (#4517)
* Fix some flake and speed up some integration tests (#4519)
* Add Nuke helper for performing CPA on pipeline results (#4524)
* Add github action to run the generate package versions target (#4525)
* Split system tests as they're on the critical path (#4526)
* Fix flake in Metrics Telemetry collector tests (#4515)

### Miscellaneous
* Populate extra_services field (#4419)
* Add docs about testing automatic instrumentation (#4477)
* [Telemetry] Aggregate metrics in a separate loop (#4491)
* Don't include app-heartbeat in the first message-batch (#4497)
* Add Benchmarks public dashboard to the Readme file (#4502)
* Enable V2 Telemetry and Metrics by default in AAS (#4518)
* [Tracer] Explicit cases where configuration telemetry isn't recorded (#4464)


[Changes since 2.35.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.35.0...v2.36.0)


## [Release 2.35.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.35.0)

## Summary

This release mainly contains the last details of the preparatory work for the new service representation. It also disables the DBM and APM connection when executing a `StoredProcedure` command.

## Changes

### Tracer
* [Tracer] v1 Schema: Update AWS SNS spans (#4427)
* [Tracer] Add peer.service to RabbitMQ integration (#4341)
* [Tracer] Avoid including peer.service in kafka inbound flow (#4428)
* [Tracer] Separate inbound, outbound and client flows for msmq (#4432)
* [Tracer] Add peer.service to Service Remoting integration (#4435)
* [Tracer] Don't inject DBM data into stored procedures (#4466)
* [Tracer] Ensure the configuration of the trace context propagator is included in our telemetry (#4460)

### Miscellaneous
* [RabbitMQ] Add tracing for basic.consume, and add queue name as tag to DSM data on consume (#4398)
* Add known limitations from method_rewriter.cpp to docs (#4405)
* Update duck typing docs (#4417)
* [Test Package Versions Bump] Updating package versions (#4441)

### Build / Test
* Fix aspect definition order once and for all (#4438)
* Various test improvements (#4439)
* Fix `create_draft_release` when not specifying a specific commit (#4446)
* Update the Rel Env docker-image workflow (#4448)
* Change di backend repo to run dogfood pipelines (#4449)
* [Release] Remove the extra CI variables (#4452)
* Tweak GitLab jobs (#4453)
* Fix flaky rabbitmq datastreams test (#4457)


[Changes since 2.34.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.34.0...v2.35.0)


## [Release 2.34.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.34.0)

## Summary

- Improved WCF support for being/end async operations and distributed tracing over TCP
- Improvements to OpenTelemetry support
- Add signature to methods in Profiler

## Changes

### Tracer
* Replace the spinlock by a monitor in dogstatsd (#4328)
* Log header warnings only once (#4369)
* [Tracer] v1 Schema: Update AWS SQS spans  (#4386)
* [Tracer] v1 Schema: Update Aerospike spans (#4333)
* [Tracer] v1 Schema: Allow Peer.Service override (#4335)
* [Tracer] v1 Schema: Update AWS SQS `inbound` spans (#4434)
* [Tracer] Use ScopeContext instead of deprecated MDC for NLog 5.0.0 and higher (#4223)
* Improve NativeCallTargetDefinition marshalling (#4326)
* Fail gracefully when running with NetFx40_LegacySecurityPolicy (#4358)
* [Tracer] [Kafka] Directly use SetMetric instead of SetTag (#4370)
* [Tracer] WCF integration to read WCF message headers (#4387)
* Default to `Activity.OperationName` for `Span.OperationName` (#4409)
* Truncate mongodb query tag to 5K and Remove Generic Binary (#4421)
* Add better support for begin/end async operations in WCF (#4423)

### CI Visibility
* [CI Visibility] - Fix ITR skipped test spans (#4352)
* Add SetTag(string, double?) extension method (#4380)
* Add TelemetryMetric to SetTag and remove GetTagObject (#4389)

### ASM
* [ASM] fix error: run the waf once outside of the loop (#4338)
* [ASM] Check the path params count once list is finally built (#4365)
* [ASM] Fix appsec status log message (#4397)
* [ASM] Added 1 hour timer to vulnerability deduplication (#4411)

### Continuous Profiler
* [Profiler] Add signature to methods name (#4170)
* [Profiler] Fix bug in GC threads reporting feature (#4351)
* [Profiler] Bump libdatadog to 3.0.0 (#4356)
* [Profiler] Fix a potential bug in libunwind-datadog (#4366)
* [Profiler] Fix frame store for allocation recorder (#4382)
* [Profiler] Fix flacky test (#4383)

### Dynamic Instrumentation
* [Dynamic Instrumentation] Fixed NRE in locals name mapping   (#4348)

### Telemetry
* Refactor `TelemetryControllerV2` to be a singleton (#4354)
* Update Telemetry transport retry handling (#4371)
* Include `app-closing` in final batch (#4375)
* More telemetry fixes (#4359)
* [Telemetry] Capture metrics on fixed 10s interval and avoid drift in timer (#4388)
* Minor refactor of `BatchingSink` (#4402)

### Miscellaneous
* [BugFix] Break recursion in GetTypeInfo (#4415)
* Fix IntegrationDefinitions generics and null parameter types (#4407)
* [Test Package Versions Bump] Updating package versions (#4161)
* Bump to Serilog v3 (#4294)
* Ignore telemetry.sdk.* tags in OpenTelemetry 1.5.1 snapshots (#4330)
* Enforced order in aspects generator (#4342)
* [Diagnostic] Report process name  (#4353)
* [Test Package Versions Bump] Updating package versions (#4363)
* [Test Package Versions Bump] Updating package versions (#4400)
* [Test Package Versions Bump] Updating package versions (#4404)
* [Test Package Versions Bump] Updating package versions (#4414)
* Swap to Datadog as default propagation style (#4420)
* Revert "Swap to Datadog as default propagation style (#4420)" (#4442)
* [ASM] Waf version upgrade to 1.11.0 (#4355)
* Revert "[ASM] Waf version upgrade to 1.11.0 (#4355)" (#4430)

### Build / Test
* Remove AWS Lambda integration tests for <net6.0 (#4391)
* Add version/license/description to .deb and .rpm packages (#4377)
* Update test agent configuration (#4378)
* [Release] Fix the onboarding pipeline (#4347)
* Fix generated aspects order (#4379)
* Bump .NET SDK to 7.0.306 (#4289)
* [Release] Deploy AAS test apps twice a week to monitor memory leaks (#4322)
* [CI] A try to reducing flakiness (#4336)
* Add INTEGRATIONS system tests to Dotnet Tracer CI (#4345)
* Fix system-tests lib-injection (#4349)
* update CI parametric tests (#4350)
* Update GitLab code-sign step (#4374)
* Fix "obsolete warnings in NLog sample (#4384)
* Download cppcheck from blob storage and check the hash (#4392)
* Add AWS SNS integration automated tests, interation 1 (#4394)
* Pin aerospike server to single version (#4396)
* [Tests] Reintroduce retry on RuntimeMetricsTests with NamedPipes (#4406)
* [Builds] Update Reports comments to be updates (#4425)


[Changes since 2.33.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.33.0...v2.34.0)


## [Release 2.33.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.33.0)

## Summary

- [Serverless] AWS SDK SNS context propagation (broken in 2.32.0) has been fixed.
- [Tracer] Preparatory work for Dynamic Configuration and new service representation.
- [Tracer] Telemetry about the tracer's health can now be collected. It is disabled for now but will be rolled out slowly in the coming weeks.
- [Profiler] Report GC CPU time (disabled by default for now)

## Changes

### Tracer

#### v1 Schema
* [Tracer] v1 Schema: Update gRPC client spans (#4243)
* [Tracer] v1 Schema: Update CosmosDb spans (#4247)
* [Tracer] v1 Schema: Add peer.service tag to StackExchange and ServiceStack spans (#4261)
* [Tracer] v1 Schema: Update Couchbase spans (#4278)
* [Tracer] v1 Schema: Use existing tags for `_dd.peer.service.source` (#4306)
* [Tracer] v1 Schema: Update MSMQ spans (#4309)

#### Dynamic configuration
* [Tracer] Implement dynamic configuration (#4235)
* [Tracer] Move RCM state to the subscription manager (#4304)

#### Telemetry
* [Tracer] Send the telemetry app-started event only once (#4319)
* [Tracer] Add more telemetry metrics (#4269)
* [Tracer] Fixes for telemetry (#4291)
* [Tracer] Fix integration_name tag name (#4334)

#### Fixes
* Extract OpenTelemetry exception attributes (#4273)
* [Tracer] Fix Kafka span.kind tag regression (#4310)
* [Tracer] Fix `DuckTypeException` in earlier CosmosDb versions (#4325)

### CI Visibility
* [CIVisibility] Improving client side commands for git metadata upload (#4312)

### ASM
* [ASM] Instrument all the string builder methods (#4276)
* [ASM] Fix: avoid racing condition errors in IAST. (#4281)
* [ASM] Change the server.request.uri.raw WAF address (#4283)
* [ASM] path params: Dont run waf if no data (#4284)
* [ASM] Add support for ASM metrics (#4293)
* [ASM] Implement WAF metrics - part 1 (#4297)
* [ASM]  User events auto instrumentation in .Net Core: extended mode (#4301)
* [ASM] Insecure cookies vulnerability (#4317)

### Continuous Profiler
* [Profiler] Add CPU time for GC threads (#4256)
* [Profiler] Adjust label value to make it cleaner to display (#4280)
* [Profiler] Propagate git repository url and commit hash from tracer to profiler (#4298)
* [Profiler] Remove Profiler Github Actions CI (#4300)
* [Profiler] Enable new profiler and internal features for sanitizer jobs (#4318)
* [Profiler] Avoid loading more than 1 profiler instance (#4321)
* Fix compilation warnings (#4324)

### Debugger
* [Dynamic Instrumentation] Installing unbound probes upon module load (#4132)
* [Dynamic Instrumentation] Enable mixed instrumentation types on the same method (#4231)
* [Dynamic Instrumentation] Fixed update of probes (#4315)

### Serverless
* Fix SNS Context Propagation (#4305)

### Miscellaneous
* Use string create if net6.0 or greater (#4183)
* Allow shared call targets instrumentation with flags  (#4271)
* Revert removing IL2026 warning from customer trimming process. (#4295)
* Add CorProfilerInfo7::ApplyMetadata call (#4296)
* Handle new StyleCop errors (#4299)
* [Release] Sign and upload our packages to the agent repository for libinjection (docker/bare metal) (#4303)
* Fixup Datadog.Trace.sln file so it loads correctly on VS 2022 (#4314)

### Build / Test
* Add Windows support for -TestAllPackageVersions (#4277)
* Fix more trim warnings (#4282)
* [Tooling] Use pagination for code freeze (#4285)
* [Release] Deploy AAS test apps twice a week to monitor memory leaks (#4286)
* [Build] Remove the 3rd party pipeline (#4307)
* Bump NuGet.CommandLine from 5.9.2 to 5.11.5 in /tracer/build/_build (#4323)
* Fix the namedpipes runtime metrics tests (#4329)
* [Release] Move git tag creation back to before creating the release (#4339)


[Changes since 2.32.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.32.0...v2.33.0)


## [Release 2.32.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.32.0)

## Summary

- **Trimmed apps support**: You can now instrument trimmed apps by including the [Datadog.Trace.Trimming](https://www.nuget.org/packages/Datadog.Trace.Trimming/) nuget package to your project. This is a pre-release, do not hesitate to share feedback through Github issues.
* AWS SDK SNS is now supported by the tracer. 

## Changes

### Tracer

* Add app trimming support (Datadog.Trace.Trimming nuget package) (#4195)
* [Tracer] Add TraceClock implementation as a DateTimeOffset.UtcNow optimization (#4212)
* [Tracer] Fix TracerManager initialization when replaced (#4218)
* [Tracer] AWS SDK SNS integration (#4084)
* [Tracer] v0 Schema: Add opt-in configuration for peer.service and client service name removal (#4207)
* [Tracer] v1 Schema: Add peer.service tag to HttpClient and WebRequest spans (#4174)
* [Tracer] v1 Schema: Add peer.service tag to AdoNet spans (#4176)
* [Tracer] v1 Schema: Update operation name for WCF server integration (#4216)
* [Tracer] v1 Schema: Update operation name for gRPC server integration (#4217)
* [Tracer] v1 Schema: Update Elasticsearch spans (#4254)

### CI Visibility
* [CIVisibility] Fix repository and branch extraction in ITR and GitUpload (#4272)

### ASM
* [ASM] SqlInjection instrumented tests (EF, Sqlite, Dapper, SqlCommand, Linq2db) (#4168)
* [ASM] .NET Framework response headers (#4173)
* [ASM] static hash code for strings & ints (#4178)
* [ASM] User events auto instrumentation in .Net Core (#4184)
* [ASM] Instrumented tests for MySql, Oracle and Postgress (#4206)
* [ASM] Netcore response headers passed to the WAF (#4209)
* [ASM] Improve support of uri and response status addresses (#4211)
* [ASM] Make library invoker static (#4240)
* [ASM] Instrument all string methods (#4253)
* [ASM] Sample little fixes , sign out action hiding controller base member (#4270)
* [IAST] Update evidence redaction suite . yml and fixes accordingly (#4205)

### Continuous Profiler
* [Profiler] Fix warnings in the profiler (#4090)
* [Profiler] Avoid exceptions in code hotspots tests to reduce flacky tests  (#4197)
* [Profiler] Try to avoid a race condition in named pipe tests (#4199)
* [Profiler] Fix reading from named pipe (#4222)
* [Profiler] Introduce IThreadInfo interface (#4233)
* [Profiler] Remove dead code (#4234)
* [Profiler] Add http client to download files as demo app (#4244)
* [Profiler] Try fixing code hotspots tests (#4250)
* [Profiler] Allow lock contention provider to upscale by duration instead of by count (#4263)
* [Profiler] Add labels to send raw lock contention data (i.e., before upscaling for timeline) (#4268)

### Debugger
* [Dynamic Instrumentation] Added the ability to dynamically add tags to APM spans from method parameters or return values (#4098)

### Telemetry and Remote Configuration
* Add bulk of telemetry V2 implementation (#4188)
* Allow enabling v2 telemetry (#4198)
* Update PublicApiGenerator + minor telemetry updates (#4214)
* Delay recording of `TracerSettings` in configuration telemetry (#4221)
* Add `[GeneratePublicApi]` to `TracerSettings` (#4232)
* Update Telemetry Metrics implementation for performance (#4251)
* Add telemetry to public settings (#4259)
* Public API telemetry (#4257)
* Small telemetry updates from feedback (#4258)
* Ensure dependency collector persists across telemetry controllers (#4255)
* Move RCM initialization in the TracerManager (#4202)
* Update RCM and Telemetry poll settings (#4262)
* [RCM] In the agent TargetsVersion is a uint64 (#4208)
* Introduce per-trace settings (#4229)

### Fixes
* Fix NullReferenceException in GitMetadataTagsProvider (#4194)
* Fix "GitMetadataTagsProvider.TryExtractGitMetadata Extremely Slow" (#4248)
* Avoid making excessive & unnecessary calls to TryGetGitTagsFromSouceLink (#4249)
* Fix `<Module>` type loader injection (#4274)

### Build / Test
* Disable nullable warnings in trimming app (#4266)
* Swap Samples.GrpcLegacy to use .NET Activity (#3879)
* Swap Samples.MongoDB to use Activity (#4097)
* Disable parallelization for LargePayloadTests integration tests (#4185)
* Fix benchmark tests (#4210)
* Include CreateRootDescriptorsFile as a dependency of BuildTracerHome (#4260)
* Fix build break that was introduced when we merged the gRPC server ch… (#4239)
* Fix build: Update Trimming.xml and add missing NuGets to IntegrationGroups (#4245)

### Miscellaneous
* Refactor cache classes to avoid emitting new methods (#4192)
* Stop using Serilog.Log (#4242)
* Add the prerelease flag to the App trimming support (#4246)
* Fix nesting of Samples.AWS.SimpleNotificationService project (#4252)
* Fix explicit interface methods instrumentation (#4264)
* Fixes and tests for telemetry  (#4265)
* Fix TraceClock ctor() (#4275)



[Changes since 2.31.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.31.0...v2.32.0)


## [Release 2.31.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.31.0)

## Summary

[Serverless] Add support for instrumentation of methods in generic base classes

## Changes

### Tracer
* [Tracing] Initial work on configuration telemetry (#4033)
* [Tracing] clean up for 128-bit trace ids (#4075)
* [Tracing] Remove Span and TraceContext locks and add a cache layer (#4125)
* [Tracing] Add `nullable` and more tests for configuration (#4139)
* [Tracing] Fix potential recursion in managed loader by moving log message (#4153)
* [Tracing] Allows Adding `service` level DBM Comment on SqlServer queries. (#3989)
* [Tracing] v1 Schema: Add peer.service tag to MongoDb and Kafka spans (#4141)

### CI Visibility
* [CIVisibility] Change the code coverage EVP subdomain to `citestcov-intake` (#4150)
* [CIVisibility] Remove the pipeline url processing (#4177)

### ASM
* [ASM] Path traversal vulnerability (#4052)
* [ASM] Taint request body (#4080)
* IAST - Evidence sensitive data redaction (#4107)
* [ASM] Add source: taint request cookies (#4120)
* [ASM] Include ASM code ownership (#4121)
* [ASM] fix bug in test that meant user agent was being repeated in snapshots (#4124)
* [ASM] Add disabled flag and integration tests (#4129)
* missing custom rules capability (#4136)
* IAST - Evidence redaction Yaml suite (#4163)
* [ASM] update ruleset 1.7.0 > 1.7.1 (#4182)
* [ASM] Include path traversal method overloads in the netstandard library (#4131)

### Continuous Profiler
* [Profiler] Allow comparison for Poisson after allocation context (#4111)
* [Profiler] Bump libdatadog to 2.2.0 (#4119)
* [Profiler] Add the possible reason of SuspendThread failure (#4133)
* [Profiler] Fix profiler clang-tidy job (#4134)
* [Profiler] Allow .balloc/.pprof allocations comparison (#4145)
* [Profiler] Add log about wrapped function (#4167)
* [Profiler] Log information about secure-execution mode (#4196)

### Debugger
* [Dynamic Instrumentation] display object fields and collection items in log probe (#3947)

### Serverless
* [Serverless] Add support for instrumentation of methods in generic base classes (#4158)

### Fixes
* Add `Debug` build stage and fix warnings (#4140)

### Miscellaneous

* Add unit tests for all settings (#4115)
* Use ReadOnlySpan<byte> on ITags source code generator. (#4123)
* [Test Package Versions Bump] Updating package versions (#4128)
* `IntegrationTelemetryCollector` should only return changed integrations (#4142)
* Record enabled products in telemetry (#4143)
* Properly handle a wrong setup where `DD_DOTNET_TRACER_HOME` isn't set (#4146)
* Removed added lines and updated existent one (#4148)
* Fix ducktype over non public struct fields (#4149)
* [ASM] Merge IAST directories (#4151)
* Refactor loader injection rewrite (#4152)
* Improvements in the startup process. (#4157)
* Upgrade Mono.Cecil to 0.11.5 (#4166)
* Headers Tags improvements (#4172)
* Small updates to telemetry in preparation for V2 (#4180)
* More telemetry v2 preparation (#4187)

### Build / Test
* Add an additional scheduled run in which we explicitly enable debug mode (#4105)
* Include signed dlls in windows-tracer-home artifact (#4164)
* OSX Improvements (#4193)


[Changes since 2.30.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.30.0...v2.31.0)


## [Release 2.30.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.30.0)

## Summary

- [Tracer] Adds support for 128-bit Trace IDs
- [ASM] Adds custom rules support
- [Continuous Profiler] Enables timestamps and GC events by default for timeline view

> **Note**
> The Datadog .NET Tracer does not support application running in partial trust.

## Changes

### Tracer
* [Tracing] add support for 128-bit trace ids (#3744)
* Change the ownership of the RuntimeMetrics statsd instance (#4060)
* Make ModuleMetadata thread-safe (#4061)
* Update `MessagePack` to 1.9.11 (#4078)
* Reduce allocations in sampling mechanism tagging (#4085)
* [Tracer] Add interfaces to standardize operation name and service name calculations across schema versions (#4088)
* Add support for MySql.Data 8.0.33 (#4109)

### CI Visibility
* [CI Visibility] Rename Intelligent Test Runner tag names (#3909)
* [CI Visibility] Update ci specs and add codefresh support (#4049)
* [CI Visibility] Add support for importing code coverage from cobertura and opencover format to the test session. (#4069)

### ASM
* [ASM] Update waf and custom rules (#4053)
* [ASM] Add methods to location json (#4063)
* [ASM] Fix ip resolution: some local ips weren't seen as local (#4067)
* [ASM] Add custom rules support (#4077)
* [ASM] Add IAST instrumented tests ownership to ASM (#4087)
* [ASM] Update WAF (#4112)

### Continuous Profiler
* [Profiler] Enable timestamps and GC events by default for timeline view (#3982)
* [Profiler] Make sure the memory dump is copied when a profiler test failed (#4047)
* Fix rare and random crash on linux (#4055)
* Investigate failing test on alpine (#4073)
* [Profiler] Fix race for endpoint profiling (#4079)
* [Profiler/Windows] Release HANDLE when Managed thread dies (#4089)

### Fixes
* Remove support for partial trust environment (#4083)
* Add `EditorBrowsableState.Never` to types that should never be invoked (#4091)

### Build / Test
* [IAST] Enable deduplication tests on net7  (#3973)
* Enable crash dumps on Windows (#3975)
* [Tracer] Update samples for log collection, agentless logging, and logs trace ID correlation (#3994)
* Update Nuke build to latest (#4000)
* [Test Package Versions Bump] Updating package versions (#4013)
* [Tracer] Attribute Schema configuration: Create distinct v0 and v1 span metadata rules (#4031)
* Update dockerfile to build native code with clang-16 (#4036)
* Add checksums for release artifacts (#4041)
* Replace Datadog.Trace.OSX.sln with a solution filter (#4048)
* [Tracer] Comprehensive package version testing fixes (#4057)
* Fix CI Visibility source root in Docker based test (#4059)
* InstrumentationVerification should override the log folder only if enabled (#4066)
* Setup python3.9 for system tests (#4070)
* Add `obj` as a folder exception in the static analysis workflow. (#4071)
* Add debuglink to linux native lib to ease debugging experience (#4072)
* Add jetbrains diagnoser to Benchmark tests (#4074)
* Reduce the pressure on threadpool in the tests (#4086)
* Option to add Datadog Profiler to the BenchmarkDotNet tests (#4094)
* [Test Package Versions Bump] Updating package versions (#4096)
* Fix BenchmarkDotNet tests build warnings (#4110)
* Allow forcing code coverage in CI (#4113)
* Stop the flake (#4114)

### Miscellaneous
* RCM refactoring from event model to subscriptions (#3983)
* [Tracer] Improvement: Make the ServiceNames immutable (#4043)
* Bump spdlog version (#4044)
* Exclude more high-cardinality dependencies from telemetry (#4050)
* Update Minimum required SDK version in Readme (#4092)
* Skip injecting loader on partial trust (#4108)
* Add `trace::profiler` null check (#4116)

[Changes since 2.29.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.29.0...v2.30.0)


## [Release 2.29.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.29.0)

## Summary

Fixes the following issues:
- Fixes BadImageFormatException that occurred when trace annotations were used in conjunction with DD_TRACE_DEBUG
- Fixes possible memory leaks

## Changes

### Tracer
* [Tracer] Attribute Schema configuration: new configuration and v1 service naming (#4019)

### Continuous Profiler
* [Profiler] Compare fixed and Poisson threshold allocation sampling/upscaling (#4016)
* [Profiler/Improvement] Make `RawSample` classes move-only (#4024)
* [Profiler] Free the error structure on profile_add (#4025)
* [Profiler] Fix possible memory leak (#4029)
* [Profiler] Run Profiler Unit tests ASAN with leak detection enabled (#4034)
* [Profiler] Make sure we catch tests that crashed in CI (#4037)
* [Profiler] Fix missing CPU samples (#4046)

### Fixes
* Add more nullable annotations to settings objects (#4028)

### Build / Test
* Capture the sample output in IAST tests (#4021)
* Fix IAST tests (#4027)

### Miscellaneous
* Add WaitForDiscoveryService test helper (#4023)
* Bump DatadogTestLogger version to 0.0.38 (#4030)
* Fix the tracer solution for OSX (#4039)
* Fix BadImageFormatException that occurred when trace annotations were used in conjunction with DD_TRACE_DEBUG (#4045)


[Changes since 2.28.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.28.0...v2.29.0)


## [Release 2.28.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.28.0)

## Summary

Fixes a native memory leak when using the Continuous Profiler. This leak was introduced in `2.26.0`. If you are using the Continuous Profiler with `2.26.0` or `2.27.0`, please upgrade to `2.28.0`.

Also the tracer now supports
- HotChocolate 13
- [Data Streams Monitoring](https://docs.datadoghq.com/data_streams/) for RabbitMQ

## Changes

### Tracer
* [Tracer] Fix ActivityContext not being honored (#3796)
* [Tracer] DataStreamMonitoring - RabbitMQ support (#3917)
* [Tracer] Add `db.redis.database_index` to redis spans (#3941)
* [Tracer] Fix duplicate logging issue with DirectLogSubmission and Serilog (#3952)
* [Tracer] Reset the sampling mechanism tag during W3C tracecontext extraction (#3959)
* [Tracer] Upgrade HotChocolate to Version 13 (#3966)
* [Tracer] Fix AAS direct log submission log correlation (#3972)
* [Tracer] Make the querystring length in http.url configurable (#3980)
* [Tracer] Add nullable annotations to settings (#4009)

### CI Visibility
* [CI Visibility] Fix BenchmarkDotNet random value in job description (#3960)
* [CI Visibility] - Refactor and changes to improve debugging and to help the datadog logger to extract env-vars. (#3990)

### ASM
* [ASM] Taint StringBuilder.Append() and AppendLine() Methods (#3931)
* [ASM] Take into account if block exception is a child  (#3944)
* [ASM] Command injection vulnerability detection (#3954)
* [ASM] Remove weak hashing redundant tests (#3962)
* [IAST] Add updated source names. (#3988)

### Continuous Profiler
* [Profiler] Keep track of sampled/real exception/lock contention count per type/bucket (#3838)
* [Profiler] Avoid adding temporary runtime id names in cache (#3958)
* [Profiler] Don't read ExitTime if the process hasn't exited (#3992)
* [Profiler] Bump libdatadog version to 2.1.0 (#3993)
* [Profiler] Fix bug when thread name is set to null or "" (#4005)
* [Profiler] Fix native memory leaks (#4020)

### Debugger
* [Dynamic Instrumentation] Implemented the Span Probes (#3955)
* [Dynamic Instrumentation] Evaluation error on metric probe (#4001)

### Build / Test
* [Samples] Add sample to demonstrate instrumentation of an ASP.NET application inside a Windows container (#3798)
* [CI] Monitor retries and retry AgentMalFunctionTests on NamedPipes (#3887)
* Swap Samples.DatabaseHelper to use Samples.Shared (#3915)
* Swap Samples.LargePayload to use SampleHelpers (#3921)
* Swap DatadogThreadTest to use SampleHelpers (#3922)
* Swap DogStatsD.RaceCondition to not use Datadog.Trace (#3925)
* Limit the concurrency in xunit (#3930)
* Swap to SampleHelpers for LogsInjectionHelper (#3936)
* Fix TimeIt jobs and replace it with TimeItSharp (#3942)
* [Tracer] Fix flaky test graphql (#3945)
* Setup python 3.9 for system tests (#3948)
* Docker Base Images. Fix snapshot generation and fix draft releases (#3950)
* Convert RabbitMQ tests to snapshot tests (#3951)
* Capture full memory dumps instead of minidumps (#3963)
* Upgrade C++ toolset to v143 (#3964)
* Split `ZipMonitoringHomeLinux` task (#3967)
* Downgrade AWS dotnet7 image (#3969)
* Update the AspNetCoreTestFixture to let aspnetcore pick a port (#3971)
* Revert "Downgrade AWS dotnet7 image" (#3977)
* Temporarily remove python install from system tests (#3979)
* Disable Microsoft.Data.Sqlite tests on .NET Core 2.1 (#3981)
* Enable CI Visibility static analysis. (#3984)
* Disable code coverage except for scheduled builds on master (#3987)
* Reduce test flakiness in `ProbeTests.MethodProbeTest` (#3995)
* Increase log level in AspNetCore2 security sample app (#3997)
* Improve support of rolling log files in tests (#3998)
* Attempt to fix the DataStreams test (#4002)
* Try fix SetDotnetPath (#4003)
* Fix exploration tests typo (#4006)
* Remove the GraphQL4 websocket tests (#4010)
* Start the PipeServer synchronously (#4011)
* [Tracer] Set GraphQL7 Sample fixed packages version (#4022)
* [Tracer] Fix test: remove WebSockets tests on GraphQL version 4 (#3999)
* [Tracer] Add support for Metrics to span metadata (#3968)
* [Tracer] Adds MySql and NpgSql snapshot tests and files (#3867)

### Miscellaneous
* Replace FMT x86 and x64 builds to a single source folder (#3943)
* Windows ARM64 support (#3953)
* [Test Package Versions Bump] Updating package versions (#3957)
* Remove validation on IIS site names (#3961)
* Add a "block list" to profiled processes in native profilers (#3965)
* [Test Package Versions Bump] Updating package versions (#3978)
* Bump DatadogTestLogger version up to 0.0.37 (#3985)
* Fix the log level and remove redundant info (#3991)


[Changes since 2.27.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.27.0...v2.28.0)


## [Release 2.27.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.27.0)

## Summary

Tracer
- Support for isolated functions in Azure
- Support for GraphQL 7
- Performance improvements in the startup time. We had slowly decreased performances since 2.9.0 by adding more features, we're back to an equivalent state now.

## Changes

### Tracer
* Add a size limit to the serialization temp buffer (#3830)
* [Tracer] add support for GraphQL 7 (#3842)
* Optimize startup time (#3856)
* [Tracer] Protect against null Activity TraceId (#3870)
* [Tracing] parse propagated tags during header extraction (#3872)
* Initial support for isolated Azure Functions (v4) (#3900)
* Capture exceptions in Azure Functions (#3905)
* Exclude `App_LocalResources.` deps from telemetry (#3906)
* Performance improvements (#3907)
* Record SourceContext in direct submission logs (#3910)
* Add usr.id when propagating (#3912)
* Add recording of HTTP status code to Azure Functions HTTP triggers (#3914)
* Capture the querystring in `http.url` for client HTTP spans (#3935)

### CI Visibility
* [CI Visibility] Update CI Environment Variables spec (#3878)
* [CI Visibility] - Fixes git parser when using a SSH signature (#3940)

### ASM
* [ASM] Update rules WAF rules to 1.5.2 (#3896)
* [ASM] Correct casing for tag values in SDK (#3893)
* [ASM] Optimize http body parsing (#3853)
* [ASM] Taint String Substring and ToCharArray methods (#3854)
* [ASM] Taint string.Remove() and string.Insert() methods in IAST (#3877)
* [ASM] Taint string.Join, ToUpper and ToLower methods in IAST (#3897)
* [ASM] Instrumentate String.Trim(), String.TrimStart(), String.TrimEnd() in IAST. (#3911)
* [ASM] Instrument String.PadLeft() and String.PadRight() methods (#3918)
* [ASM] Add integration tests for global rules switch (#3886)

### Continuous Profiler
* [Profiler ] Fixes in FrameStore (#3861)
* [Profiler] Add support for Portable PDB in the profiler (#3904)

### Debugger
* [Dynamic Instrumentation] Add metric probe for dynamic instrumentation (#3727)
* [Dynamic Instrumentation] Deploy dotnet to debugger backend demo applications (#3920)

### Miscellaneous
* [Test Package Versions Bump] Updating package versions (#3759)
* Improve OSX dev experience (#3863)
* [Tracer] Implement all system-tests W3C tracecontext behaviors (#3873)
* Fix modules locking (#3892)
* Use a wrapper for synchronized access to collections (#3895)
* DSM - Span and Pathway linking (#3902)
* [Test Package Versions Bump] Updating package versions (#3929)

### Build / Test
* Swap Samples.Telemetry to use .NET Activity (#3819)
* Refine CodeOwners (#3860)
* Fix the clone-repo template for hotfixes (#3866)
* [Test] Fix flakiness in Aerospike integration test - Attempt 1 (#3890)
* Add processors benchmarks (#3898)
* Add support for attach jetbrains products in Benchmark tests (#3903)
* Remove unused reference to Datadog.Trace in HttpMessageHandler.StackOverflowException (#3923)
* Fix codeowners file around ASM folders. (#3926)
* Test Azure Functions out of process on .NET 7 (#3927)
* Fix a few issues with Samples.Shared (#3934)
* Fix native compilation warning (#3932)


[Changes since 2.26.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.26.0...v2.27.0)


## [Release 2.26.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.26.0)

## Summary

Adjustments on some previous tracer features, improve CI test skipping scenarios.
Profiler side, handle anonymous and inner named methods.
ASM side, suspicious request blocking is implemented through a consequent waf update.

## Changes

### Tracer
* Sorted and encoded tags and added new tests (#3851)

### CI Visibility
* [CI Visibility] Await git upload metadata before child command start only on test skipping scenarios. (#3827)
* [CI Visibility] - Improve manual api initialisation. (#3843)

### ASM
* [ASM] Waf block actions configurable via Remote configuration (#3794)
* [ASM] String concat propagation (#3805)
* [ASM] Waf update to 1.8.2 (#3822)
* [ASM] Update IP collection algorithm (#3831)
* [ASM] Add missing capabilities and other minor corrections (#3855)

### Continuous Profiler
* [Profiler] Add named/anonymous methods scenario (#3817)
* [Profiler] Bucketize contention events by duration (#3824)
* [Profiler] Bump libdatadog version to 2.0.0 (#3839)

### Build / Test
* Proposal for standardized storage of installable artifacts (#3762)
* Bump DatadogTestLogger version (#3833)
* [CI] Fix the flakiness of `TelemetryControllerTests`, but not the source of the issue (#3834)
* [Tracer] Container init job to run for hotfixes (#3844)

### Miscellaneous
* Enable rollforward on minor versions in global.json (#3841)


[Changes since 2.24.1](https://github.com/DataDog/dd-trace-dotnet/compare/v2.24.1...v2.25.0)

## [Release 2.24.1](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.24.1)

## Summary

Hotfix to fix a potential performance issues on Windows, for .NET Framework apps. 

## Changes

### Tracer
* Stop extracting SourceLink after 100 tries (#3837)

[Changes since 2.24.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.24.0...v2.24.1)


## [Release 2.24.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.24.0)

## Summary

Tracer 
- Added support for publishing init containers that will be used for library injection in kubernetes. The feature isn't yet available though at it requires changes in the datadog agent as well, that will be released next month.

Profiler
- Reduce CPU consumption on Linux 
- Improve performance of exceptions profiling

## Changes

### Tracer
* [Tracer] Fix `otel.status_code`/`otel.library.name` from .NET Activity API (#3750)
* [Tracer] add 128-bit `TraceId` struct (#3752)
* [AAS] Bail out from starting processes if API_KEY isn't present (#3775)
* [Tracer] Fix `IDatadogLogger` analyzer warnings (#3785)
* [Tracer] APM and DBM Link Injecting SQL Comment (#3784)
* [Tracer] Add support for Aerospike 6.0.0 (#3811)

### CI Visibility
* [CI Visibility] - BenchmarkDotNet framework support (#3774)
* [CI Visibility] - Extract traits recursively in NUnit (#3777)
* [CI Visibility] - Small changes to the CI Visibility processors. (#3788)
* [CI Visibility] - Lazy initialise the ITR instance (#3789)
* [CI Visibility] - Defer await for git upload task (#3825)

### ASM
* [ASM] Instrumented tests: basic setup (#3718)
* [ASM] Set span type to "vulnerability" for iast spans in console apps. (#3747)
* [ASM] Weak hashing instrumentation for net462 (#3776)
* [ASM] Add valueparts without source in vulnerability Json (#3810)
* [ASM] Weak cipher support for .net framework (#3818)

### Continuous Profiler
* [Profiler] Add allocations recorder (#3753)
* [Profiler] Reduce memory allocation of the profiler (#3764)
* [Profiler] Validate exceptions sampling (#3767)
* [Profiler] Improve .NET exception profiler (#3770)
* [Profiler] Fix CppCheck version when installing (#3772)
* [Profiler] Fix flacky tests (#3778)
* Remove all references to `DD_DOTNET_PROFILER_HOME` (#3782)
* [Profiler] Improve building thread stat file path (#3786)
* [Profiler] Improve Linux stackwalker deadlock detection (#3787)
* [Profiler] Take cores count into account for CPU profiling (#3793)
* [Profiler/CI] Remove profiler throughput tests from Github Actions (#3795)
* [Profiler] Add I/O-bound demo application (#3797)
* [Profiler] Add CI visibility on profiler AzDo jobs (#3799)
* [Profiler] Change scenario for better chances to get samples (#3801)
* [Profiler] Fix bug when retrieving number of cores (#3802)
* [Profiler] bug fixes (#3806)
* [Profiler] Increase leak size and fix exception (#3815)
* [Profiler] Add view for EndpointsCount controller (#3823)

### Debugger
* [Dynamic Instrumentation] Support duration in debugger DSL (#3765)
* [Dynamic Instrumentation] Addressed a leakage by reusing probe data indices (#3771)

### Miscellaneous
* Extract `git.commit.sha` and `git.repository_url` from SourceLink (#3652)
* Change profiler and native loader default log dir (#3790)
* Small performance improvements (#3809)

### Build / Test
* Add debugger team as CODEONWERS to missing directories (#3766)
* Generate container images for Kubernetes Admission Controller library injection (#3769)
* [Build] Add retries for build and package commands (#3780)
* Add analyzers for `IDatadogLogger` usages (#3781)
* [Build/Test] Limit upload_container_images build stage to individual CI (#3783)
* [Build/Test] Publish official dd-lib-dotnet-init images on tagged commit (#3791)
* Fix test trigger on scheduled builds (#3792)
* [Build/Test] Add system tests for the library injection images (#3803)
* Fix MongoDb integration tests and bump to latest (#3808)
* Add test and sample project for .NET Activity API (#3597)


[Changes since 2.23.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.23.0...v2.24.0)


## [Release 2.23.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.23.0)

## Summary

Tracer

- Resolve an issue introduced in 2.14.0 that could lead to the tracer not working after an upgrade of the tracer, if the server had been rebooted in between.
- Added support for Confluent.Kafka 2.x.


## Changes

### Tracer
* PRNG improvements for trace and span ids (#3651)
* Update `TagListGenerator` to use new `ForAttributeWithMetadataName` (#3662)
* Add an enum extensions source generator (#3700)
* Add helper source generators for telemetry metrics (#3701)
* Add Analyzer for checking we don't use a public API (#3704)
* Add support for Confluent.Kafka 2.x.x (#3710)
* [Tracing] Converting to and from hex strings (#3715)
* Update log message with minimum datadog-agent version required for RCM (#3729)
* Handle multiple empty `tracestate` headers in `W3CTraceContextPropagator` (#3745)

### CI Visibility
* [CI Visibility] - Fix NUnit integration (#3696)
* [CI Visibility] Adds support for NUnit TearDown attributes (#3713)
* [CI Visibility] - CI specs updates (#3719)
* [CIVisibility] - Replace the datacollector logger error calls with warnings (#3723)
* [CI Visibility] - Add retries support for IOException in the coverage collector (#3726)
* [CI Visibility] - Ensure dd-trace uses same settings as target process (#3728)
* [CI Visibility] - Simpler CIVisibility initialization for the dd-trace runner (#3736)
* [CI Visibility] - Avoid sending the global code coverage tag if we have ITR enabled (#3740)
* [CI Visibility] - Improve test source start line for CI Visibility UI (#3755)

### ASM
* [ASM] Call site instrumentation (#3453)
* [ASM] Added parent span Id to vulnerability json. (#3684)
* [ASM] SQL injection vulnerability detection (#3694)
* [ASM] bola events api (#3703)
* [ASM] Update format of vulnerabilities Json. (#3705)
* [ASM] Fix waf library loader unit tests (#3706)
* [ASM] Fix rcm integration tests flakiness (#3714)
* [ASM] Fixed typo in function parameter (#3720)
* [ASM][GIT] Fine tuned code owners (#3721)
* [ASM] Aspects code generator tests (#3741)
* [ASM] upgrade WAF to 1.7.0 and WAF rules to 1.5.0 (#3742)
* [ASM] dispose context and nullchecks  framework side (#3749)
* [ASM] Correct copy / paste error (#3760)
* [ASM] Removed unnecesary aspects file (#3711)

### Continuous Profiler
* Move profiler CI from GitHub Actions to AzDo (#2880)
* [Profiler] Measure profiled and real allocations count/size (#3698)
* [Profiler] Migrate profiler windows integration tests to AzDo (#3737)
* [Profiler] Fix integration tests not running (#3748)
* [Profiler] New scenario: Add endpoint with dots (#3756)
* [AAS/Profiler] Allow sending profiles if Tracer is deactivated (#3697)

### Debugger
* [Debugger] Limit snapshot size (#3709)
* [Dynamic Instrumentation] Perf improvements + Added probe metadata payload (#3725)
* [Dynamic Instrumentation] Display interface properties in snapshot (#3761)

### Miscellaneous
* Only Check Clsid32 Key If Tracer < 2.14 (#3549)
* Stop using the CorProfiler singleton in rejit logic (#3670)
* [Test Package Versions Bump] Updating package versions (#3691)
* Clean up codebase using clang-tidy (#3716)
* Adds the `ci crank-import` command (#3722)
* Wrap DbCommand.Connection getter with a try/catch (#3730)
* [Tracer] Check that the file in `DD_NATIVELOADER_CONFIGFILE` exists before using it (#3738)
* Record the MVID of a loaded assembly in dependency telemetry (#3746)

### Build / Test
* Add comparison of execution benchmarks posting to PR (#3672)
* Remove sync-over-async from AWS integration and fix flake (#3695)
* Add tests that we never write general ambient env vars to the logs (#3712)
* Force all tests to run as part of scheduled builds on `master` (#3724)
* Fix osx folder in GetNativeLoaderPath() (#3733)
* Add throughput tests for manual instrumentation scenarios (#3734)
* Make the log output digestable by system tests dashboard (#3739)


[Changes since 2.22.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.22.0...v2.23.0)


## [Release 2.22.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.22.0)

## Summary

Write here any high level summary you may find relevant or delete the section.

## Changes

### Tracer
* [Tracer] Add OpenTelemetry Resources as span tags (#3572)
* [Tracer] W3C Trace Context part 3: include additional vendor values in `tracestate` header (#3578)
* [Tracer] W3C Trace Context part 4: change default header settings (#3583)
* [Tracer] Fix sending multiple logs via DirectLogSubmission when using sub-loggers (#3589)
* [Tracer] Detect the actual Redis server when connecting to a cluster (#3594)
* [Tracer] Add support for Couchbase 3.4.1 (#3596)
* [Tracer] Small clean-up in `TraceContext.AddSpan()` (#3598)
* [Tracer] Allow throwing exception of type CallTargetBubbleUpException in call target integrations (#3608)
* [Tracer] Fix Remote Configuration Service Name not being sent as lower-case + added more DEBUG-level logging  (#3614)
* [Tracer] W3C Trace Context part 5: propagate `tracestate` in version-mismatch scenario (#3630)
* [Tracer] Add missing private ctors to singleton propagators (#3631)
* [Tracer] Log the version of the native tracer in the managed logs (#3643)
* [Tracer] Wait for ReJIT request call to complete before returning from ModuleLoadFinished profiler callback (#3650)
* [Tracer] Support standardized name for polling env var (#3653)
* [Tracer] Simplify `ThreadSafeRandom` API (#3656)
* [Tracer] Add a 100ms timeout on rejit request (#3664)

### CI Visibility
* [CI Visibility] Reduce integrations required for NUnit testing framework (#3577)
* [CI Visibility] Code Coverage Payload Format v2 (#3588)
* [CI Visibility] Replace XUnit sync integration for flushing with an async one. (#3591)
* [CI Visibility] Update spec for azurepipelines with required env vars for correlation (#3592)
* [CI Visibility] Port some sync thread primitives to the async version (#3609)
* [CI Visibility] Fixes multiple thread access to the global coverage List<> with a lock (#3611)
* [CI Visibility] Remove stdout output from debug level in the CoverageCollector (#3612)
* [CI Visibility] Change GetAwaiter().GetResult() with AsyncUtil.RunSync() (#3615)
* [CI Visibility] Refactor MSTest integration and add support for nuget version 3.x (#3616)
* [CI Visibility] Enable IntelligentTestRunner configuration request by default (#3647)
* [CI Visibility] Fix dd-trace arguments handling (#3676)
* [CI Visibility] Add Logs to the dd-trace command (#3683)
* [CI Visibility] Modify the .deps.json file only when the Datadog.Trace.dll is copied (#3686)
* [CI Visibility] Fix casting error on ITR skip validator (#3689)
* [CI Visibility] Small changes to improve stability (#3693)

### ASM
* [ASM] Stop throwing exception on unknown objects (#3553)
* [ASM] SQL injection vulnerability (#3595)
* [ASM] adding missing usings to dispose (#3622)
* [ASM] Fix access violation memory exception (#3666)

### Continuous Profiler
* [Profiler] Fix sanitizer jobs (#3181)
* [Profiler] Update the architecture to support heap profiling (#3445)
* [Profiler] Add MetricsRegistry (#3576)
* [Profiler] Detect and fix CPU overlaps (#3623)
* [Profiler] Add numeric labels (#3624)
* [Profiler] Fix warnings (#3634)
* [Profiler] Fix using nanoseconds instead of milliseconds (#3638)
* [Profiler] Provides an alternative stackwalk (#3642)
* [Profiler] Review log messages (#3648)
* [Profiler] Add a test scenario where short lived threads are created over and over again (#3649)
* [Profiler] Allow multiple scenarios to run sequentially in BuggyBits (#3655)
* [Profiler] Fix deadlock due to TLS initialization while unwinding (#3661)
* [Profiler] Fix text error (#3667)
* [Profiler] Check max CPU/Wall time consumption in tests (#3673)
* [Profiler] Remove internal metrics (#3678)

### Debugger
* [Dynamic Instrumentation] Added missing tags to `RcmClientTracer` (#3405)
* [Dynamic Instrumentation] Added messages to erroneous probe statuses (#3582)
* [Debugger] Run integrations tests with different debug type and optimizations (#3618)
* [Dynamic Instrumentation] Implement expression evaluator, conditions and log probes (#3688)
* [Debugger] Add default sampling rate for log probes (#3692)

### Serverless
* Add delay to serverless tests to reduce flakiness (#3619)

### Fixes
* Modernize C++ code (#3551)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#3540)
* Add integration tests for OWIN apps hosted on Microsoft.Owin.Host.SystemWeb (#3558)
* Exclude some processes from being profiled in nuke targets (#3568)
* Move maximum possible tasks from `Datadog.Trace.proj` to `Nuke` (#3573)
* Increase timeout for agent malfunction flaky test. (#3574)
* Improves ExitCodeException (#3580)
* Upload crank throughput results to AzDo artifacts (#3581)
* Removes Task.Delay dependency on TaskContinuation tests (#3584)
* Minor build fixes when testing all package versions (#3590)
* [Tracer/Native loader] Run tracer and native loader native unit tests (#3593)
* Update global.json to pin to the only supported version of the SDK (#3601)
* [Test Package Versions Bump] Updating package versions (#3602)
* Add testing against multiple package versions for OpenTelemetry.Api (#3604)
* Adds debugger break environment variable (#3613)
* Allow to build native code in Debug on Linux from Nuke (#3627)
* Write throughput results as a PR comment (#3628)
* Rework build to always build for AnyCPU instead of x64/x86 (#3632)
* Bump sdk used in CI to 7.0.101 (#3633)
* [Tracer] Update span metadata rules documentation with integration names (#3635)
* Allow azure upload via a variable (#3637)
* Fix CodeQL action and GitLab build (#3645)
* Fix execution time (startup time) benchmarks and save artifacts (#3654)
* [Tests] Refactor ASM integration tests to use IClassFixture for application and agent (#3657)
* Fix path to FakeDbCommand in execution time benchmarks (#3658)
* Drop SDK in global.json down to 7.0.100 (#3659)
* Add missing dependencies to `build_runner_tool_and_standalone` stage  (#3665)
* [Tests] Enable the parametric test suite from the system-tests repo (#3675)
* Log the PID in more test paths (#3677)

### Miscellaneous
* Add instance info to the IL dump (#3660)
* [Tracer] Fix the Datadog ServiceName for spans generated by different ActivitySource's (#3663)
* RCM requests should normalize 'service' and 'env`, but not other tags (#3669)


[Changes since 2.21.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.21.0...v2.22.0)


## [Release 2.21.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.21.0)

## Summary

> **Warning** We identified [a bug in the .NET Runtime](https://github.com/dotnet/runtime/issues/77973) in .NET 5+ that can cause crashes in rare cases. You can mitigate the issue by setting `DD_INTERNAL_WORKAROUND_77973_ENABLED=1`. However, this disables tiered JIT in affected runtimes (.NET 5, .NET 6, .NET 7), which may have a significant impact on application throughput.
>
> Note that setting this flag will have no effect or impact when set for unaffected runtimes. The root issue in the .NET runtime has been resolved and will be released in versions `6.0.13` and `7.0.2` of the runtime. No fix is available for .NET 5. Other .NET versions are not affected.

- [Tracer] Update ActivityListener to handle OpenTelemetry API methods
- [Continuous Profiler] Remove 100+ ms threshold for lock contention
- [CI Visibility] Improvements to Code Coverage

## Changes

### Tracer
* [tracer] W3C Trace Context part 2: `dd` values in `tracestate` header (#3491)
* [CLI] Check if DD_TRACE_ENABLED is set And Log if set to false (#3500)
* Keep single sampled spans when stats enabled (#3536)
* Small refactor for managed logging (#3541)
* Add support for CallTarget async continuations (`OnAsyncMethodEnd` returning a Task) (#3555)
* Updated Newtonsoft.Json to 13.0.2 (#3559)
* Adds a workaround for the dotnet runtime issue 77973 (#3506, #3579)
* Add environment variable DD_TRACE_OTEL_ENABLED  (#3531)
* [Tracer] Update ActivityListener to handle OpenTelemetry API methods (#3556)

### CI Visibility
* [CI Visibility] - Code Coverage rewrite and improvements (#3494)
* [CI Visibility] - Add validation for git metadata env vars (#3560)
* [CIVisibility] - Add CIVisibility known errors to the CheckBuildLogs task (#3564)

### ASM
* asm/waf rules enabling (#3321)
* [ASM] Security refactoring : removing instrumentation gateway and simplifying (#3442)
* [ASM] Taint request parameters (#3513)
* [ASM] Taint request headers (#3563)

### Continuous Profiler
* [Profiler] Improve Linux stackwalk (#3485)
* [Profiler] Bump libdatadog version from 0.9.0 to 1.0.0 (#3538)
* [Profiler] Move GC labels from enum to text (#3545)
* [Profiler] Bump libdatadog version from 1.0.0 to 1.0.1 (#3557)
* [Profiler] Remove per type allocation (#3561)
* [Profiler] Remove 100+ ms threshold for lock contention (#3565)
* [Profiler] Remove async call for parallel buggybits (#3569)

### Debugger
* Move debugger tests to separate project (#3526)
* Fix bug which caused `DD_WRITE_INSTRUMENTATION_TO_DISK` to stop working (#3566)
* [Debugger] Temporary disable debugger tests for `x86`, .net 3.1 and .net6.0 (#3575)

### Fixes
* Refactor launchSettings.json to load the CLR Profiler from the monitoring-home directory (#3532)

### Build / Test
* Add "analyze-instrumentation" command to dd-trace diagnostic tool  (#3408)
* Test against `net462` to fix code coverage (#3520)
* Log error code when fetching kafka topic (#3527)
* Set QUIC_LTTng=0 in docker images (#3529)
* Run arm64 and Lambda integration tests on .NET 7 (#3530)
* Add some output to the runtime metrics test (#3535)
* [Build] Add missing labels to auto labeller (#3537)
* Reduce number of testing frameworks in PRs (again) (#3542)
* Fix json fluent assertion comparion (#3546)
* UDS is a variant, not a scenario in system tests (#3567)
* Temporarily ignore error in logs from CI app (#3571)

[Changes since 2.20.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.20.0...v2.21.0)


## [Release 2.20.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.20.0)

## Summary

* Adds support for .NET 7
* Allow client-side filtering of direct log submission logs using `ILogger`
* [Profiler] Include GC pauses in profiles
* [Profiler] Improve Code Hotspots to include short spans
* [CI Visibility] Adds support for Buddy CI and improves intelligent test runner
* [Dynamic Instrumentation] Enables async method probes

## Changes

### Tracer
* [Tracer] refactor trace serialization part 3: `env`, `version`, and `_dd.origin` (#3316)
* [tracer] W3C Trace Context part 1: update propagation style settings (#3446)
* Fix Single Span Sampling tags to be metrics (#3459)
* [Tracer] Use the correct `MessagePackStringCache` methods for origin and version (#3462)
* Move SpanSampling tag names to Metrics.cs (#3469)
* [Tracer] Always add `SiteName` and `SiteType` on AAS Tags and add tags in serialization (#3472)
* Add support for .NET 7 (#3482)
* Add support for filtering `ILogger` for direct log submission (#3487)
* Include "Datadog-Container-ID" as a header RCM's configuration requests (#3488)
* [Tracer] Add link to the public doc in the logs (#3493)
* [Tracer] Move AAS metadata in settings (#3517)

### CI Visibility
* [CI Visibility] - Add a new helper method to the discovery service (#3441)
* [CI Visibility] - Add buddy ci provider support. (#3443)
* [CIVisibility] - Add fallback when pack-object returns a cross device error (#3458)
* [CIVisibility] Fix CIVisibility tests (#3463)
* [CI Visibility] - Add support for ITR backend rate limiting (#3490)
* [CI Visibility] Include Intelligent Test Runner stats tags in TestSession (#3524)

### ASM
* update rules to 1.4.2 (#3418)
* [ASM] Add IAST request configuration variables (#3432)
* [ASM] Tainted map for IAST (#3450)

### Continuous Profiler
* [Profiler] Replace usage of refcounted object by shared_ptr (#2981)
* [Profiler] Improve CodeHotspots (#3501)
* [Profiler] Fix clang tidy warnings (#3435)
* [Profiler] Add garbage collection in profile (#3476)
* [Profiler] Revisit the way Sample object are used (#3478)

### Debugger
* [Dynamic Instrumentation] Improved the instrumentation of async line probes (#3426)
* [Dynamic Instrumentation] Enable async method probe (#3504)
* [Dynamic Instrumentation] Gracefully ignore byref-like types + Added TypeRef to TypeDef resolution functionality (#3505)
* [Dynamic Instrumentation] Fixed the lookup of Symbol Method of async methods (#3481)

### Build / Test
* [Test Package Versions Bump] Updating package versions (#3383)
* Use our own VMSS for more builds (#3421)
* Fix builds being broken by "quoted things" in the commit message (#3438)
* Add missing entry to VSConfig (#3440)
* Don't use the DatadogTestLogger for local dev (#3444)
* [Build] macOS multitarget build support (x86_64 and arm64) from x64 mac (#3447)
* Update vsconfig some more (#3448)
* Add a webhook stage to the pipeline (#3449)
* [Build] - Add support for universal binary in osx (#3454)
* Bump DatadogTestLogger version (#3456)
* Pin the fpm version, because latest breaks the pipeline (#3457)
* Fix Exploration tests (#3470)
* Add Instrumentation Verification to AspNetCoreMinimalApisTests (#3474)
* Disable tiered compilation in integration tests (#3479)
* Avoid monitoring the dd-trace tool as it causes a crash on start-up (#3480)
* Handle GRPC test flakiness (#3484)
* Bump DatadogTestLogger version to 0.0.31 (#3492)
* Reduce flake by always choosing a random port for `MockTracerAgent` (#3496)
* Reenable Large payload tests (#3498)
* [Tracer] Versions conflicts tests are back (#3502)
* Force English for .NET CLI in build scripts (#3508)
* Bump DatadogTestLogger to 0.0.32 (#3509)
* Create custom image for building in GitLab (#3510)
* Reduce number of frameworks tested in PRs (#3511)
* Normalize names of logs and snapshot artifacts for consistency (#3521)
* Limit the number of jobs to the number of cores when building native code on Linux (#3477)
* [Profiler] Bump cppcheck version (#3497)
* [Profiler] Fix Benchmark jobs (#3499)
* [Profiler] Fix Windows Throughput tests (#3503)
* [Profiler] Publish symbols and install procdump as postmortem debugger (#3512)
* [Profiler] Disable tiered compilation in integration tests (#3519)
* [Profiler] Export tracer native symbols in Github Actions (#3523)
* [Profiler] Disable tiered jit compilation only when Tracer is activated (#3525)
* [Profiler] Update actions to avoid noisy warnings (#3528)

### Miscellaneous
* Removed internal edges for Kafka instrumentation (#3420)
* Update to .NET 7 SDK includes (#3455)
* Use new install_script_agent7.sh in thew sample Dockerfile (#3464)
* Improvements from CppCheck static analyzer (#3483)
* Adds the Bits .NET in our readme (#3489)
* Added DI to the README (#3514)


[Changes since 2.19.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.19.0...v2.20.0)


## [Release 2.19.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.19.0)

## Summary

Tracer
* IP Collection can now be enabled by setting `DD_TRACE_CLIENT_IP_ENABLED` (#3419)
* Automatic cleanup of log files that are 31 days or older (#3346)

## Changes

### Tracer

#### Enhancements

* Allow colons in global tag values (`DD_TAGS`) (#3328)
* Delete Log Files That are 31 Days or Older (#3346)
* Make RareSampler configurable (#3360)
* Move `SpanSampler` into `AgentWriter.WriteTrace` (#3381)
* Handle client-disconnect scenario in IIS (#3395)
* [Tracer] Add stats_computation_enabled in startup logs (#3400)
* Read performance counter values directly from memory (#3403)
* [Tracer] Reintroduce opt-in ip collection (#3419)

#### Fixes
* Fix `ILogger` direct submission when formatter returns `null` (#3398)
* Fix ASP.NET and ASP.NET Core resource name template expansion (#3409)
* Update `SetTag()` source generator to avoid incorrect usage (#3415)
* Add integration tests for Azure Functions and fix warning (#3422)
* Fix Azure Functions Runtime V4 distributed tracing (#3423)

### CI Visibility
* [CI Visibility] - Add support for agent's event platform proxy. (#3322)
* Datadog Test Logger (#3355)
* [CIVisibility] - Test session visibility support (#3389)
* [CIVisibility] Fix EVP tests by turning off the DD_TRACE_DEBUG flag (#3402)
* Fix BenchmarkDotNet Exporter (#3416)
* [CIVisibility] - Add Test custom configurations support for ITR (#3417)
* [CI Visibility] - Add support for git shallow clone (#3424)
* [CI Visibility] - CheckAgentConnectionAsync rewrite to use the DiscoveryService. (#3433)

### ASM
* [ASM] IAST request management (#3384)

### Continuous Profiler
* [Profiler] Rename DD_PROFILING_CONTENTION_ENABLED to DD_PROFILING_LOCK_ENABLED (#3414)

### Debugger
* [Dynamic Instrumentation] Activating line probe on async methods + Fixed snapshot serialization issues (#3406)

### Build / Test
* Fix OSX managed loader issue. (#3386)
* Change list of expected modified files for release (#3387)
* Fix Pipeline when Pull Request variables are not available (#3388)
* Add missing dependencies to `coverage` and `traces_pipeline` stages (#3390)
* Apply new PackageReference Conditional to fix IIS tests (#3394)
* Enable Test DataLogger (#3397)
* Small fixes for DatadogTestLogger (#3399)
* Bump version of DatadogTestLogger to remove direct reference to Datadog.Trace (#3401)
* Ensure test parameters are constant across test runs (#3404)
* Fix the env and service names for AppSec throughput tests and benchmarks (#3413)
* Add special ExitCodeException to test suites (#3425)
* Bump DatadogLogger version to 0.0.28 (#3427)
* [Build] Fix exported symbols issue with CMake builds (#3428)


[Changes since 2.18.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.18.0...v2.19.0)


## [Release 2.18.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.18.0)

## Summary

Profiler
* AAS support
* Allocation and Contention profilers are available! Enable them with `DD_PROFILING_ALLOCATION_ENABLED=1` and `DD_PROFILING_CONTENTION_ENABLED=1` respectively

## Changes

### Tracer
* Add `SpanRateLimiter` for Single Span Ingestion (#3282)
* Add `SpanSamplingRule` for Single Span Ingestion (#3283)
* Implement the SpanSampler into the Tracer (#3286)
* [Test Package Versions Bump] Updating package versions (#3300)
* [Tracer] refactor trace serialization part 2: `_sampling_priority_v1` (#3315)
* [CI Visibility] - Add a final try to load the pdb from a module. (#3350)
* Make cgroup `ContainerMetadata` parsing more lenient (#3354)
* [Test Package Versions Bump] Updating package versions (#3366)
* [Test Package Versions Bump] Updating package versions (#3376)
* Adding Tags Data to Span Started Logs (#3377)

### CI Visibility
* [CI Visibility] - Add Intelligent Test Runner support in MSTest testing framework (#3341)

### ASM
* [IAST] Implementation of the basic classes that will be used in IAST and the insecure hashing vulnerability detection (#3225)
* [ASM] Remove warnings and fix flake (#3338)
* [IAST] Weak cipher algorithms detection (#3353)
* [ASM] Deduplication of vulnerabilities (#3371)
* [ASM] Stop collecting IP if appsec is disabled, only collect ip for appsec (#3379)

### Continuous Profiler
* [Profiler] Add support for named pipes (#3257)
* [Profiler] Sample allocation and contention profilers (#3268)
* [Profiler] Send only activated profilers values in profile (#3337)
* [Profiler] Ensure all sample have high precision timestamps (#3349)
* [Profiler] Save and restore the value of errno in the signal handler (#3370)
* [Profiler] Samples supports timestamps as label (#3372)
* [Profiler] Disable namedpipe flacky test on x86 until fix is found (#3380)
* [Profiler] Customize wall time and CPU sampling constants (#3382)

### Serverless
* Update Samples.AWS.Lambda and tests (#3359)
* Add support for nested and generic arguments to Lambda handlers (#3367)
* Run serverless tests on .NET 5.0 and .NET 6.0 (#3369)
* Add better fallback for Lambda service name (#3378)

### Fixes
* Fixes Apple Silicon Build (#3358)
* Fix fairly subtle bug with remote config feature ASM_DD (#3344)
* Minor remote config fixes (#3347)
* Close the logger on exit (#3374)

### Build / Test
* Fix all build warnings and errors (#3324)
* [asm] Fix flake asm remote rules tests (#3334)
* Fix dotnet install in build (#3348)
* Exclude xml files from `dd-trace` tool and Datadog.Trace.Bundle (#3363)
* Fix broken package version bump + add GitHub action (#3364)
* Increase allowed variation in `SpanSamplerTests` to fix flake (#3368)

### Miscellaneous
* Revisit CMake projects architecture (#3329)
* Native loader build (#3357)


[Changes since 2.17.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.17.0...v2.18.0)


## [Release 2.17.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.17.0)

## Summary

- Fixes an error in instrumentation when certain code patterns are found in instrumented classes (first identified in `EFCache`)
- Fixes ASM one-click activation

## Changes

### Tracer
* Enable agent-based telemetry by default (#2800)
* [Tracer] refactor trace serialization part 1 (#3135)
* Add fix for method rewriter in non-void method with branch to last return (#3331)
* Add Data Streams Monitoring support when using manual instrumentation with Kafka (#3319)

### CI Visibility
* [CIVisibility] Public Api fixes (#3330)

### ASM
* Simplify blocking by updating the test rules (#3318)
* Use a different log file for tests using the log entry watcher (#3320)
* Correct index used by activation capability (#3333)

### Continuous Profiler
* [Profiler] Bump libdatadog version to 0.9.0 (#3313)

### Miscellaneous
* [Tracer] Use `Datadog.Trace.Bundle` in `NugetDeployment` samples (#3273)

### Build / Test
* Fix documentation URL (#3327)

[Changes since 2.16.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.16.0...v2.17.0)


## [Release 2.16.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.16.0)

## Summary

* [ASM] IP Blocking by remote config
* [Tracer] Making `Datadog.Trace.Bundle` Nuget package Generally Available. This package contains the full Datadog .NET APM suite for Tracing (automatic, and custom), Continuous Profiler and Application Security Monitoring (ASM). 
* [Tracer] Add support for instrumenting interface methods, allowing for instance for more support of some RabbitMq libraries.


## Changes

### Tracer
* Data Stream Monitoring .NET implementation
    * Initial data streams monitoring propagation (#3174)
    * Add Kafka data streams monitoring implementation (#3192)
    * Added support for `IDiscoveryService` to `DataStreamsManager` (#3220)
    * Add checkpointing and aggregation for data streams monitoring (#3191)
    * Fix edge case in `DataStreamsWriter` (#3304)
    * Disable DSM if `DD_TRACE_KAFKA_CREATE_CONSUMER_SCOPE_ENABLED=0` (#3311)
    * GZip the data streams monitoring data sent to the agent (#3249)
    * Make sure we remove the DSM propagation header from SQS attributes (#3312)
* Send Telemetry heartbeat independently of flushed data (#3239)
* Remove unneeded logs (#3265)
* Try loading OpenSSL eagerly on `netcoreapp2.0`-`net5.0` (#3284)
* [Tracer] Add support for instrumenting interface methods (#3256)
* [Tracer] Rename `Datadog.Monitoring.Distrib` into `Datadog.Trace.Bundle` (#3263)

### CI Visibility
* [CI Visibility] - Test API and Test Suite Visibility (#3276)
* [CI Visibility] - Initialize tracer earlier (#3295)

### ASM
* [ASM] ASM_DATA  - IP blocking data (#3235)
* [ASM] IP Blocking for .NET Framework (#3207)
* [ASM] upgrade waf and rules (#3274)
* [ASM] remote config update (#3120)
* [ASM] Fix asm RCM tests flakiness (#3266)
* [ASM][RCM] Reduce Flake > fix integration tests log watching (#3287)
* [ASM] Optimize blocking (#3306)

### Continuous Profiler
* [Profiler] Fix throughput tests on Linux (#3246)
* [Profiler] Prevent profiler from getting stuck on lost signal (#3255)
* [Profiler] Fix deadlock on alpine on thread creation (#3288)
* [Profiler] Change message when exporting profile (#3290)
* [Profiler] Change lock-duration to lock-time (#3298)
* [Profiler] Initialize signal handler only once (#3308)
* [Profiler] Log INVOKE and CALL warning message only once (#3309)
* [Profiler] Change log level from error to info in StackSamplerLoopManager (#3314)

### Debugger
* [Debugger] Adjust debugger snapshot json structure to new schema (#3297)
* [Debugger] Skip `DebuggerSnapshotCreatorTests.Limits_LargeDictionary` as it's flaky (#3310)

### Serverless
* Serverless build tidy up (#3110)
* [Serverless] Support base-class AWS Lambda methods (#3275)

### Miscellaneous
* Remove useless logs (#3230)
* Update coreclr files to fix errors on Alpine (#3260)
* Fix endian bug (#3270)

### Build / Test
* Throughput for blocking (#3277)
* Re-enable collecting crash dumps on Linux (#3227)
* Add ability to capture hang dumps on Linux (#3229)
* Update the list of expected file changes when doing a version bump (#3259)
* Samples.Probes must always be built (#3262)
* Bump timeouts in installer smoke tests (#3267)
* [CI] Fix permissions issue when uploading crash dumps on Linux in some cases (#3269)
* Exitcode should be zero (#3271)
* Give proper warning if the `createdump` tool crashes. (#3272)
* Add Apple Silicon support on tracer builds (#3279)
* Improve gitlab deployment (#3285)
* Bump some timeouts to reduce test flake (#3289)
* Fix test version package bump (#3291)
* Skip flakey test ProbesTests.TransparentCodeCtorInstrumentationTest (#3296)
* Add a workaround for missing profiling support in PyPI version of dd-apm-test-agent (#3299)
* Remove workaround for missing profiler support in PyPI version of dd-apm-test-agent (#3303)
* Run IP blocking tests with default rules (#3307)
* Fix flaky `DataStreamsWriter` test (#3317)


[Changes since 2.15.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.15.0...v2.16.0)


## [Release 2.15.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.15.0)

## Summary

- Added HotChocolate GraphQL integration (v11.x.x+)
- Added instrumentation for `Process.Start`
- Added endpoint profiling for continuous profiler

## Changes

### Tracer
* [Tracer] Tracking sampling mechanism with `_dd.p.dm` tag (#2982)
* Obfuscate ids with commas and obfuscate WCF requests (#3026)
* [Tracer] Stats computation: Drop P0 traces (#3048)
* [Tracer] Add telemetry for the stats computation feature (#3053)
* [Tracer] When stats computation is enabled, normalize and obfuscate traces (#3054)
* Fix build when using C#11 (#3102)
* Add `unchecked` to FNV hash calculations (#3109)
* Add `VarEncodingHelper` for use in Data Streams Monitoring (#3129)
* Add a thread-safe `Random` implementation (for Data streams monitoring) (#3130)
* Add hash helpers for data streams monitoring (#3131)
* Compile Regex in `CustomSamplingRule` (#3132)
* [Tracer] Add DiscoveryService to Tracer initialization and update StatsAggregator to use Agent feature `client_drop_p0s` (#3152)
* Refactor `DiscoveryService` to handle changes to settings and agent upgrade (#3154)
* Remove redundant string allocations (#3169)
* Add debug log in `Api` when sending to agent fails (#3180)
* Update DDSketch parameters for DSM to match backend (#3216)
* Add support for specifying a `Content-Encoding` in `IApiRequest` (#3238)
* Add `NullDiscoveryService` for CI visibility and testing (#3253)
* Add instrumentation for `Process.Start` (#3146)
* HotChocolate GraphQL integration (#3004)
* Fix ServiceStack SendReceive instrumentation (#3084)
* Add Kafka consumer group tag (#3099)

### CI Visibility
* [CIVisibility] Adds support to disable the tracer profiler + Lazy loading the tracer settings (#3108)
* [CIVisibility] - Counters based Code Coverage (#3134)
* [CIVisibility] - Fix InternalFlushEventsAsync task creation (#3148)
* [CIVisibility] Include ci-app-libraries-dotnet team as a CODEOWNER of PDB folder. (#3151)
* [CIVisibility] - Coverage fixes and improvements (#3170)
* [CIVisibility] - Correctly extract commit message from AppVeyor (#3183)
* [CIVisibility] - Fetch committer and author in buildkite and bitrise (#3187)
* [CIVisibility] - Move the CI Visibility check to native (#3196)
* [CIVisibility] Intelligent test runner (#3075)

### ASM
* [ASM] Blocking a request on .NET Core (#3066)
* [ASM] 1-Click activation (#3081)
* [ASM] Waf and ruleset update (#3087)
* [ASM] Increase waf timeout for all integration tests (#3124)
* [ASM] Features rename (#3223)
* [ASM] Waf memory leak fix (#3237)
* [ASM] Prevent waf from breaking app if non compatible native library file is loaded by tracer (#3251)
* Implement rcte2 - Configuration apply status (#3175)
* Remote Configuration Tracer Extension 3 - Remote Configuration Client capabilities (#3186)

### Continuous Profiler
* [Profiler] Add continuous profiler checks to dd-trace (#3167)
* [Profiler] Implement endpoint profiling (#3015)
* [Profiler] Use libdatadog as buffer (#2990)
* [Profiler] Add new profile tags (#3093)
* [Profiler] Update libdatadog to 0.8.0 (#3111)
* [Profiler] Measure exceptions and allocations profilers (#3112)
* [Profiler] Add contention profiler based on Clr Events (#3115)
* [Profiler] Activate the CPU profiling by default (#3121)
* [Profiler] Return string view for symbol resolution (#3127)
* [Profiler] Disable tracer for profiler timeit usage (#3128)
* [Profiler] Update SamplesCollectorTest (#3145)
* [Profiler] Add exceptions in BuggyBits demo app (#3150)
* [Profiler] Performance improvements for samples management (#3153)
* [Profiler] Measure contention profiler impact (#3172)
* [Profiler] Ensure that all API HRESULT are checked (#3179)
* [Profiler] Make exceptions profiler more real for BuggyBits (#3188)

### Debugger
* [Debugger] Fixed serialization issues in producing snapshots (#3064)
* Support Remote Configuration Management (#3077)
* [Debugger] Add support for probes in async methods (#3079)
* Support UDS and Named Pipes for Live Debugger (#3125)
* [Debugger] Stabilized the instrumentation of Method Probes and Line Probes (#3164)
* Remove ImmutableDebuggerSettings (#3166)
* [Debugger] Fix non-deterministic failure in UDS Integration Test (#3168)
* [Debugger] Fix Debugger Method Probe Async Tests (#3199)
* Use `LifeTimeManager` for LiveDebugger shutdown events (#3200)
* Run Remote Configuration system tests (#3212)
* [Debugger] Resolving Live Debugger's code coverage degradation (#3245)
* Disable async probe (#3248)

### Fixes
* [Tracer] Exit early during automatic instrumentation when the application is .NET Core 1.x (#3114)
* [Tracer] Refactor stats computation into StatsAggregator (#3133)

### Miscellaneous
* [Tracer] Ignore more assemblies and don't resend them all at each run (#2966)
* [Test Package Versions Bump] Updating package versions (#3008)
* [CI] Add doc to run smoke tests locally (#3088)
* Small refactoring to remove duplicate code around `SocketException` detection (#3123)
* Refactor transport strategies code (#3126)
* Refactor the exclude list for assembly instrumentation  (#3137)
* Remove redundant string allocations for ApiResponses (#3144)
* Set the version of the native loader (#3147)
* Fix warnings (#3155)
* Rename RuleBasedSampler to TraceSampler (#3156)
* Add a simple pooling mechanism for DDSketches (#3177)
* Avoid multiple configuration source enumeration (#3178)
* Update repo readme about security issues (#3185)
* Fix ICorProfilerInfo11 framework support message (#3194)
* Low hanging fruit startup optimization (#3195)
* Don't overwrite the origin (#3221)

### Build / Test
* [tests] clean up test project references (#3198)
* Remove obsolete snapshot URI (#3165)
* Fix order of spans in WcfTests (#3162)
* [Tracer] Add tests for stats computation feature (#3047)
* [Snapshots] Print a small diff at the end of the tests (#3098)
* Make sure we throw if uploading artifacts to S3 fails in gitlab (#3116)
* Automatically trigger AAS deploy with code freeze (#3118)
* Update GitLab to use newer build image (#3136)
* Skip the Razor Pages diagnostic listener tests on Linux .NET Core 2.1 (#3140)
* Enable tool integration tests on Windows (#3149)
* Exclude named pipe timeout from build log check (#3157)
* Ensure any test artifact has the job attempt number as part of the name. (#3173)
* Test `RemoteConfigurationApi` instead of using file provider (#3182)
* Add support for Microsoft.Data.SqlClient `5.x.x` (#3184)
* Schedule CI to run 10 times on a Saturday morning (#3202)
* [tests] show only diff in test failures when comparing long multi-line strings (#3205)
* Fix flakey test Http_Headers_Contain_ContainerId  (#3206)
* Fix WindowsContainer tracing sample (#3208)
* Added integration tests to verify that the tracer still sends traces if the agent doesn't work properly. (#3211)
* Small testing improvements (#3222)
* [Testing] Improve span metadata rules (#3226)
* Add manual repo clone to `unit_tests_macos` (#3232)
* Bump timeouts in `DiscoveryServiceTests` to reduce flake (#3233)
* Ensure we always run exploration tests on master (#3243)
* Add remote config label (#3244)
* [Snapshots] Diff on base branch (#3250)


[Changes since 2.14.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.14.0...v2.15.0)


## [Release 2.14.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.14.0)

## Summary

- GA release of the continuous profiler, adds support for NuGet-based deployment
- Addresses a double-billing issue in AAS

## Changes

### Tracer
* Allow null filenames in MultipartItem when using HttpClientRequest (#3024)
* Fix possible zero in traceid or spanid (#3033)
* [Tracer] Send AAS and Sampling Prio on all trace chunks (#3040)
* Add .NET Framework 4.8.1 to `FrameworkDescription` (#3100)

### CI Visibility
* [CI Visibility] Disable non testhost proc instrumentation on dotnet command (#3018)
* [CI Visibility] Refactor CI Visibility payloads with the EvpPayload abstraction (#3032)
* [CI Visibility] Stop using OS separator in relative paths (#3034)
* [Ci Visibility] - Update logs format to the new spec (#3037)
* [CI Visibility] Fix Coverage version type (#3039)
* [CI Visibility] Upload Git tree metadata (#3045)
* [CIVisibility] Change build file and CODEOWNERS (#3046)
* [CIVisibility] Add support to bypass some ci environment variables (#3082)
* [CIVisibility] Fix CIAgentlessWriter flush algorithm (#3096)

### Continuous Profiler
* [Profiler] Use uws_backtrace for stackwalking on Linux (#2867)
* [Profiler] Implement ICorProfilerCallback::EventPipeEventDelivered to receive CLR events synchronously (#2998)
* [Profiler] Do not build the profiler native code in parallel for ASAN (#3021)
* [Profiler] Check profiler log files for smoke tests (#3038)
* Revert "[Profiler] Use uws_backtrace for stackwalking on Linux" (#3042)
* [Profiler] Update libunwind to 1.6.2 (#3043)
* [Profiler] Disable profiler when running in a container with <1 CPU (#3050)
* [Profiler] Try to use default UDS path on Linux (#3057)
* [Profiler] Fix generic types name for exception and allocation profilers (#3058)
* [Profiler] Remove DD_DOTNET_PROFILER_HOME (#3073)
* [Profiler] Improve error reported by libddprof (#3089)
* [Profiler] Fix Profiler integration tests in VS (#3090)
* [Profiler] Fix Sanitizer jobs (#3091)
* [Profiler] Remove beta version for the profiler (#3092)
* [Profiler] Change profiler library output directory on linux (#3094)

### Debugger
* [Debugger] Fix issue where line probes with backslashes did not work (#3028)
* Disable non-deterministic tests (#3030)
* [Debugger] Leverage AdaptiveSampler for probes (#3078)

### Build / Test
* Rename native projects in preparation for package layout refactor (#3016)
* [CI] Allow throughput to run on benchmark branches (#3031)
* Always use native loader for tests (part of package layout update) (#3036)
* [AppSec] Enable AppSec in installer smoke tests (#3055)
* Update package layouts & ship continuous profiler in dd-trace/NuGet (#3060)
* Enable debug logs for smoke test (#3062)
* Run MSI smoke tests against x86 runtime with the x64 installer (#3065)
* Add a very simplistic snapshots checker (#3068)
* Add a few smoke tests for the `dd-trace` NuGet package (#3070)
* Small build tidy up - improve log file checking (#3071)
* Delete `UpdateMsiContents` Target and `SyncMsiContent` (#3074)
* More build tidying up (#3076)
* Fix build error in OSX when using sdk version 6.0.400 (#3083)
* [Snapshots] Add a note on version mismatch tests (#3086)
* Centralise handling of HTTP requests in `MockTracerAgent` (#3095)
* Increase smoke tests timeout (#3101)
* Force fpm gem install to not update dependencies (#3104)
* Use default monitoringHome path if env var is empty (#3105)

### Miscellaneous
* Remove x-datadog headers from SQS message attributes (#3044)
* Fix OSX native loader build issue (#3052)
* Fix race condition during profilers initialization (#3056)
* Add note on 'round-tripping' to Instrumentation Verification doc (#3067)
* Fix macOS logs and add `DD_INTERNAL_NATIVE_LOADER_PATH` env var (#3069)
* Zippy1981/add note to update documentation when you add an instrumentation (#3080)


[Changes since 2.13.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.13.0...v2.14.0)


## [Release 2.13.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.13.0)

## Summary

- The `http.route`, http.url`, `http.useragenet`, and `http.client_ip` tags have been standardised
  - As part of this change, the (obfuscated) querystring is now reported in `http.url`. Set `DD_HTTP_SERVER_TAG_QUERY_STRING=false` to disable querystring collection.
- Fixes a bug where `x-datadog-tags` propagation header was added even when empty or disabled
- Add support for continuous profiler on Cent0S7

## Changes

### Tracer
* [Tracer] Fix span properties (#2918)
* [Tracer][AAS] Add Resource Id on chunks to avoid double billing (#2960)
* Add support for Multipart form data to ApiWebRequest and HttpClientRequest (#2962)
* Add FNV-64bit hash implementation for Data Streams Monitoring (#2973)
* [Tracer] Do not add x-datadog-tags header when empty or disabled (#3001)
* [Profiler] Fix Arm64 installer smoke tests (#3002)

### ASM
* [ASM] Tags standardization, http.route, http.url, http.useragent, http.client_ip (#2915)
* Non-backtracking regex from .NET 7.0 (#3009, #3022, #3025)

### Continuous Profiler
* [Profiler] Refactor raw sample processing (#2917)
* [Profiler] Ensure the profiler run on CentOS7 (#2950)
* [Profiler] Deactivate profiling on linux if wrapper library is not used (#2967)
* [Profiler] Bump libddprof to libdatadog (former libddprof) 0.7.0 (#2970)
* [Profiler] Run Profiler unit tests in container in Github Actions (#2975)
* [Profiler] Minor cleanup (#2977)
* [Profiler] Remove shared managed code (#2978)
* [Profiler] Use net6.0 for integration tests (#2987)
* [Profiler] Deactivate profiler on ARM64 (#2994)

### Debugger
* [Debugger] Introducing the Live Debugger product (#2965)
* Temporarily disable Live Debugger (#3012)
* Increase WaitForExit time in `DebuggerSampleProcessHelper` (#3013)

### Build / Test
* Installer test tweaks (#2963)
* [Test Package Versions Bump] Updating package versions (#2972)
* Update vendored version of Newtonsoft.Json (#2980)
* Fix Aerospike tests and convert to snapshots (#2985)
* Remove confusing DD_HEADER_TAGS configuration in OwinWebApi2Tests (#2986)
* Ignore `process_id` in smoke test snapshots on Linux (#3003)
* [CI] Allow throughput to run on benchmark branches (#3005)
* Fix the path to the native loader (#3006)
* Try disabling telemetry in ci (#3010)
* [Tracer] Add Fluent API to validate integration spans and produce documentation of tracing integrations -- Redo (#3011)
* Downgrade version of `dotenv` installed with `fpm` (#3014)
* Use macos-11 for builds instead of macos-10.15 as that is deprecated (#3035)

### Miscellaneous
* [CI Visibility] - Add support for CoveragePayload message pack serialization (#2969)
* [CI Visibility] Send Code Coverage Payload to the agentless endpoint (#2983)


[Changes since 2.12.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.12.0...v2.13.0)


## [Release 2.12.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.12.0)

## Summary

- [Tracer/ASM] Adds horizontal propagation, and enables optional user id propagation
- [Profiler] Build for Linux Arm64
- [Tracer] Add support for latest StackExchange.Redis release

## Changes

### Tracer
* Propagate trace tags to downstream services (horizontal propagation) (#2897)
* Clean the way we build the tracer native code on Linux (#2943)
* Log the number of dropped spans when flushing the buffer (#2948)
* Ensure we release cached StringBuilder instances back to the StringBuilderCache (#2956)
* Allow user id to be propagated (#2968)
* Add support for StackExchange.Redis 2.6.48 (#2959)

### Continuous Profiler
* [Profiler] Run profiler tests on .NET 6 (#2909)
* [Profiler] Reenable sampling test (#2913)
* [Profiler] Fix parsing thread information (#2929)
* [Profiler] Disable walltime profiler during exception tests (#2935)
* [Profiler] Do not dereference nullptr to avoid crashing (#2940)
* [Profiler] Clean the way we build the profiler on Linux (#2942)
* [Profiler] Remove profiler managed code (#2946)
* [Profiler] Build and package the Profiler for Arm64 architecture (#2952)
* [Profiler] Bump libddprof version to 0.6.0 (#2958)

### Debugger
* Add instrumented IL verification (#2829)

### Build / Test
* Setup Code Scanning for dd-trace-dotnet (#2286)
* Add named pipe support to the mock agent + convert telemetry tests to Snapshot (#2816)
* Add smoke tests for the distribution NuGet on Linux (#2878)
* [Pipeline Monitoring] Make it run at the end in any case (#2890)
* Save loader and profiler native symbols from GitLab (#2896)
* [Test Package Versions Bump] Updating package versions (#2901)
* [codeowners] Rename ci-app-tracers to ci-app-libraries (#2919)
* Convert StackExchange.Redis to snapshots and add support for latest (#2921)
* Fix changed error message in Kafka 1.9.0 (#2922)
* Update usages of Newtonsoft.Json to 13.0.1 across test applications (#2923)
* [Tracer] Convert SQS integration tests to snapshots (#2926)
* [Tracer] Convert ServiceStackRedis integration tests to snapshots (#2927)
* Fix NuGet installer smoke tests not running (#2928)
* Allow queuing multiple connection for acceptance in UDS test agent (#2930)
* [Build] Fix S3 upload (#2932)
* [Tracer] Add throughput tests for stats computation (#2936)
* Add smoke tests for the MSI installer (#2937)
* Add smoke tests for windows-tracer-home.zip (#2941)
* Add smoke tests for dotnet-tool instrumentation on Windows (#2944)
* Add Smoke testing of the NuGet package on Windows (#2947)
* Add smoke tests for dotnet-tool instrumentation on Linux (#2949)
* Add support for alpine to the dd-trace tool (#2951)

### Miscellaneous
* Bump NuGet.CommandLine from 5.8.1 to 5.9.2 in /tracer/build/_build (#2907)
* Exclude guid-like assembly names from telemetry (#2954)


[Changes since 2.11.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.11.0...v2.12.0)


## [Release 2.11.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.11.0)

## Summary

- [Tracer Sampling] The tracing library no longer applies a default sampling rate of 100%. Instead, the library applies the sampling rates calculated in the Datadog Agent.
- [Linux Packaging] Make the `createLogPath.sh` executable again (issue introduced in 2.10.0)

## Changes

### Tracer
* Add support for computation of stats in the tracer (#2591)
* [Tracer] Take into account the default sampling values sent by the agent (#2836)

### CI App
* [CIApp] MSBuild logger improvements (#2894)

### Continuous Profiler
* [Profiler] Add CPU scenario to profiler throughput tests (#2864)
* [Profiler] Add iterator scenario in computer01 demo (#2889)
* [Profiler] Do not print stack walker error messages everytime (#2902)
* [Profiler] Don't sample if no CPU time was consumed nor in Ready state (#2903)

### Miscellaneous
* [Test Package Versions Bump] Updating package versions (#2877)

### Build / Test
* Replace use of semantic info with syntax-only check instead (#2892)
* Rename `isScheduledBuild` to `isBenchmarksOnlyBuild` (#2893)
* [Linux packaging] Make sure the createLogPath script is executable (#2911)


[Changes since 2.10.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.10.0...v2.11.0)


## [Release 2.10.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.10.0)

## Summary

Main changes are:
- Continuous profiler now available on linux (needs GLIBC 2.18+, which means Centos 7 is not supported in this release)
- CPU profiling and Exception profiling are available.

Also here are more minor changes on the Tracer integrations:
- `NLog` integration supports v5.0.0
- Stops prefixing `aspnet.request` resource name with IIS virtual apps in the rare cases it happened
- Fixes the incorrect `http.status_code` tag for ASP.NET MVC with IIS in Classsic-mode when an exception is thrown
- `MySqlConnector` support starts at v0.61.0

## Changes

### Tracer
* Add support for UDS to telemetry transport (#2617)
* Return const char* instead of std::string on C linkage function (#2824)
* Fix SamplingPriority in B3 and W3C headers (#2828)
* Add Redis obfuscator (#2847)
* Exclude dynamic assemblies from telemetry (#2855)
* Avoid calling AsyncLocal.Value twice when GetSpanContextRaw() is null (#2857)
* Rewrite P/Invoke maps for Native Loader (#2858)
* [Tracer] Support MySqlConnector from version 0.61.0 (#2870)
* Update NLog integration to be compatible with v5.0.0 (#2820)

### CI App
* [CIApp] - Per-test Code Coverage (#2739)
* [CIApp] - Adds library_version to the message metadata (#2831)
* [CIApp] - Refactor CodeOwner feature + Zero duration on Skipped Tests (#2845)

### ASM
* [ASM] Change to rate limit tests (#2759)

### Continuous Profiler
* [Profiler] Implement exception profiler (#2743)
* [Profiler] Update CPU profiling implementation (#2765)
* Package the profiler, tracer and native loader together on Linux (#2777)
* Add throughput tests for profiler (#2784)
* [Profiler] Fix error reported by UBSAN (#2799)
* [Profiler] Do not aggregate sample with empty callstack (#2805)
* [Profiler] Flush samples and export a last .pprof on exit (#2814)
* [Profiler] Add a cache for native frame resolution (#2817)
* [Profiler] Add a profile_seq tag to each uploaded .pprof (#2819)
* [Profiler] Allow stack sampler metrics for Linux (#2822)
* [Profiler] Implement sampling for exceptions (#2823)
* [Profiler] Activate log message only in debug build (#2825)
* [Profiler] Run profiler integration tests in AzDo (#2830)
* [Profiler] Fix empty labels (#2832)
* [Profiler] Fix profiler throughput test on master (#2837)
* [Profiler] Add async scenario to demo application (#2840)
* [Profiler] Disable debug logging for throughput tests (#2841)
* [Profiler] Fix analyzer error (#2844)
* [Profiler] Add exceptions throughput test scenario (#2856)
* [Profiler] Set _GLIBCXX_USE_CXX11_ABI to 0 and remove liblzma dependency (#2861)
* [Profiler] Run profiler benchmark tests with monitoring home instead for windows (#2862)
* [Profiler] Add CPU and exceptions to profiler benchmarks (#2865)
* [Profiler] Prevent from blocking the application (#2866)
* [Profiler] Do not resolve native frame if not needed (#2868)

### Serverless
* [Serverless] Support sampling in universal instrumentation (#2751)

### Fixes
* [CallTarget] - Fix Nested Types Instrumentation (#2818)
* Stop prefixing resource names with IIS app name when TracingHttpModule only (#2852)
* Fix incorrect `http.status_code` in ASP.NET MVC with IIS classic mode (#2854)

### Build / Test
* Execution Benchmark and Throughput cleanup (#2790)
* Replace wiremock with `dd-apm-test-agent` in smoke tests (#2793)
* [Test Package Versions Bump] Updating package versions (#2803)
* Speed up native compilation on Linux (profiler, tracer, native loader) (#2804)
* Use azure scale-sets for more jobs (#2806)
* Split linux integration tests to reduce overall runtime (#2807)
* Fix Gitlab job (#2821)
* Fix `ThreadAbortAnalyzer` to work with the latest .NET SDK (#2833)
* Split ARM64 integration tests to reduce overall run time (#2834)
* [Release] Changes following last release (#2835)
* Fix downstream job trigger for deployments to rel-env (#2838)
* Change code ownership (#2839)
* Use Native Loader for exploration tests (#2842)
* [Tests] Allow updating snapshots from an AzDo build (#2843)
* Add workaround for race condition in GRPC library (#2848)
* Increase timeout in `AspNetCoreDiagnosticObserver` tests (#2849)
* Revert "Use azure scale-sets for more jobs (#2806)" (#2850)
* Add snapshot tests for ASP.NET virtual applications (#2851)
* Fix flaky `LambdaRequestBuilderTests` (#2863)
* Fix crash in execution benchmark tests (#2873)
* Stripping out unneeded information from native `so` library files (#2874)
* Upload linux-native-symbols artifacts and add to release artifacts (#2879)
* Create a Code Freeze bot (#2881)
* Fix code freeze workflow (#2882)
* Fix code-freeze bot (part deux) (#2885)

### Miscellaneous
* [Test Package Versions Bump] Updating package versions (#2827)
* [Doc] Add a quick comment on docker for integrations (#2869)


[Changes since 2.9.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.9.0...v2.10.0)


## [Release 2.9.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.9.0)

## Summary

This version mainly contains Tracer bug fixes:
- Avoid a Stackoverflow exception in the context of ci-app or Azure functions when using different versions of the Tracer for automatic and custom instrumentation
- Fix the order of precedence of the parameters to connect to the Trace agent.


## Changes

### Tracer
* [Tracer] Fix precedence in ExporterSettings (#2737)
* Call get_Instance instead of GetDistributedTracer in case of version mismatch (#2767)
* Don't check agent connectivity when tracing is disabled (#2772)
* Fix number of spans in telemetry tests (#2786)
* Throw `ArgumentNullException` when trying to set `Tracer.Instance` to `null` (#2437)
* Instrument custom methods using New Relic attributes (#2780)

### CI App
* [CiApp] - Avoid setting env:none if not environment variable has been set (#2783)

### ASM
* [ASM] Little waf metrics changes (#2745)

### Continuous Profiler
* [Profiler] Remove classes/files part of the old pipeline (#2750)
* [Profiler] build profiler linux in AzDo (#2761)
* [Profiler] Rename `pid` tag into `process id` (#2789)
* [Profiler] Rename tests apps with "Samples." prefix instead of "Datadog.Demos." (#2788)

### Serverless
* Convert AWS lambda tests to using snapshots (#2681)

### Fixes
* Delete obsolete AutomapperTest sample (#2771)

### Build / Test
* [Release] Trigger AAS release automatically (#2721)
* Stop building 1.x branch daily (#2732)
* Monitor the pipeline from a final stage (#2746)
* [Build] Don't build twice docker image in ITests (#2760)
* Split benchmarks between 6 different agents (#2763)
* Fix all sample package versions and `UpdateVersion` task (#2766)
* Remove timeouts from .NET install and add default timeout (#2768)
* Write integration test logs directly to `build_data` directory (#2773)
* Refactor Windows Integration tests (#2779)
* Use the same .NET SDK version in GitHub Actions as we do in Azure Devops (#2781)
* Improve git checkout to handle rebases on Benchmark VMs (#2782)
* Run `git clean -ffdx` in checkout code (#2785)
* Add missing GraphQL 5 tests (#2757)

### Miscellaneous
* [All] - Refactor ITags/TagsList tracer implementation (#2753)
* Minor UDS support updates (#2787)
* Remove dependency to libuuid (#2792)
* [Test Package Versions Bump] Updating package versions (#2795)


[Changes since 2.8.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.8.0...v2.9.0)


## [Release 2.8.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.8.0)

## Summary

This version mainly:
* Solves a use case where the tracer would hang on startup, on CentOs.
* Runtime Metrics now matches traces for service names that were normalized by the Tracer.
* Changes the default resource name when using `[Trace]` attributes
* The profiler now reports the same service name, environment and version as the Tracer (even when configuring the Tracer by code)

## Changes

### Tracer
* Activity Compatibility Layer (#2446)
* Use native `HttpClient` for UDS in .NET 6 (#2665)
* Add more Debug logs in the tracer loader. (#2673)
* Refactor base endpoint calculations (#2688)
* Read profiler application info from tracer (#2699)
* [dnlib] Enable THREAD_SAFE preprocessor constant (#2718)
* Update default resource name for TraceAnnotationsIntegration (#2720)
* Improve profiler logging in the tracer (#2733)
* [DuckTyping] Two pass check to avoid creation of invalid types in memory. (#2716)
* Return `CORPROF_E_PROFILER_CANCEL_ACTIVATION` if Tracing is Disabled (#2685)
* Normalize DogStatsD client service name with Trace Agent logic (#2719)
* Add support for GraphQL 5.x (#2632)
* Fix hang on Centos and Improve installer smoke tests (#2726)

### AppSec
* [AppSec] Unhandled exception bug (#2698)
* [AppSec] Monitor path params for asp.net core 3.0 routing endpoints, webforms and webapi (#2715)
* [Appsec] Remove unused data model files (#2722)

### Continuous Profiler
* [Profiler] CPU profiling implementation (#2645)
* [Profiler] Add Undefined-Behavior sanitizer on the profiler (#2690)
* [Profiler] Fix duration computation in CPU time profiler (#2738)
* [Profiler] Allow Stack collector to collect callstack of the current thread (#2740)
* [Profiler] Rework the linux stack frames collectors (#2747)

### Miscellaneous

* [ALL] Add overload to create std::string from WCHAR* (+ size) (#2744)

### Build / Test
* Allows our pipeline to be monitored (#2704)
* Convert GraphQL tests to snapshot tests (#2707)
* Try building samples in parallel (#2709)
* [Tests] Remove Datadog.Trace references from samples (#2710)
* Add additional entry to version bump files (#2714)
* Add tests for extension methods with DD_TRACE_METHODS (#2717)
* If we kill the process in our GraphQL tests on Linux, raise a `SkipException` (#2727)
* [Pipeline Monitoring] Works better with an agent (#2728)
* Consolidate custom frameworks (#2729)
* Delete Samples.MultiDomainHost test application and its dependencies (#2731)
* Use ARM64 AWS auto scale group (#2734)
* Don't wait forever for a hanging sample to end (#2735)
* Rework RabbitMQ sample to try avoid race condition (#2736)
* Refactor Windows Build and clean Beta Msi related code (#2742)
* Use a separate agent pool for running status updates (#2749)
* [Build] Add timeout to dotnet installs (#2752)
* Try using local git configuration instead of global (#2755)

[Changes since 2.7.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.7.0...v2.8.0)


## [Release 2.7.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.7.0)

## Summary

This version includes:
-  Support for automatic custom tracing using `[Trace]` attributes, using [Datadog.Trace.Annotations](https://www.nuget.org/packages/Datadog.Trace.Annotations)
- API for easier correlation with distributed tracing
- [Profiler] The Code Hotspot feature is now available: You can now see profiles associated to your traces
- [AppSec] New API for setting the user associated with a trace


## Changes

### Tracer
* Add net6.0 target (#2405, #2658)
* [Tracer] Add API to extract SpanContext (#2694)
* If DirectLogSubmission is enabled, enable Logs Injection by default (#2697)
* Adds Tracer Side SQL Query Obfuscator (#2498)
* Automatically instrument methods decorated with `[Trace]` (`Datadog.Trace.Annotations.TraceAttribute`) (#2606)
* Add wildcard support to DD_TRACE_METHODS (#2628)
* Update Aerospike integration to support 5.0.0 (#2639)

### AppSec
* [AppSec] Api to allow user data to be associated with the local root span (#2546, #2682, #2706)
* [AppSec] Update waf and ruleset 1.3.0 (#2638)
* [Appsec] Call waf only once, add path params address (#2676)
* Activate and expose the WAF's obfuscator (#2696)
* [AppSec] Move AppSec config keys to their own file (#2700)

### Continuous Profiler
* [Profiler] Use shared runtime id in the profiler (#2635)
* [Profiler] Stop building the profiler outside of the repository folder (#2651)
* [Profiler] Use libddprof-based pipeline by default + cache value (#2659)
* [Profiler] Enable CodeHotspot feature by default when the profiler is enabled (#2660)
* [Profiler] Add beta revision in the profiler version (#2664)
* [Profiler] Fix Code Hotspots tests (#2669)
* [Profiler] Do not compute a default output path for pprof files (#2671)
* [Profiler] Make local testing easier (#2680)
* [Profiler] Add new job: Address sanitizer on Linux (#2687)
* [Profiler] Do not export empty profiles (#2701)
* [Profiler] Bump profiler beta version (#2702)
* [Profiler] Add the profiler deployment script to the bumping process (#2705)

### Serverless
* [Serverless] Send the lambda invocation context to our extension (#2656)

### Build / Test
* CLI - Display the version of the profiler and tracer (#2594)
* Ensure we test a consistent commit for PRs (#2649)
* Update GraphQL tests to take a memory dump when not shutting down (#2655)
* Add simplistic labeller (#2662, #2674, #2683)
* Fix build in gitlab (#2666, #2678)
* Add retries to more flaky steps (#2679)
* Fix "MakeGrpcToolsExecutable" when NugetPackageDirectory is not provided (#2689)
* Make running integration tests on OSx great again (#2708)

### Miscellaneous
* Disable warnings in vendored code (#2672)
* Remove remaining references to nlohmann.json NuGet package (#2691)
* Move `loading dynamic library` mechanism to shared code (#2624)

[Changes since 2.6.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.6.0...v2.7.0)


## [Release 2.6.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.6.0)

## Summary

This version mainly brings:
* Tracing for Grpc.AspNetCore.Server, Grpc.Net.Client and Grpc.Core. More information in [the public doc](https://docs.datadoghq.com/tracing/setup_overview/compatibility_requirements/dotnet-core/#integrations)
*  Correlation between Live Process and APM (#2544)

## Tracer
* Remove Duplicate Content-Type  (#2492)
* Add support for Grpc.AspNetCore.Server and Grpc.Net.Client (#2535)
* add `process_id` tag to root span during serialization (#2544)
* Add support for Grpc.Core (#2545)
* Add timeouts to remote requests (#2572)
* Do not load the tracer when loading NInject temporary appdomain (#2600)
* Add additional diagnostic for Tags source generator (#2610)
* Fix `DD_TRACE_METHODS` issue with manual-automatic version mismatch (#2621)
* [Log Submission] Fallback to using GlobalTags for direct log submission (#2636)
* Fix tag concatenation for direct log submission (#2642)

## CI App
* [CIAPP] - CODEOWNERS support (#2596)
* [CIApp] - Update payload metadata format to latest spec (#2603)
* Add null checks and remove the possibility to do wrong type casting (#2609)
* [CIApp] - Implement specific CLI Run CI Settings and Descriptions (#2625)
* [CiApp] Fix null environment variable in payload (#2640)

## AppSec
* [Appsec] Scanning request body by the waf (#2495)
* Fix log message (#2623)
* Update WAF rules to 1.2.7 (#2641)

## Continuous Profiler
* [Profiler] Use smart_pointer to manage services lifetime (#2570)
* [Profiler] Implement Code Hotspot in the profiler (#2588)
* [Profiler] Fix profiler build (#2619)
* Rework the Native Logging API for shared code (#2620)

## Serverless
* [Serverless] Send lambda response payloads (#2608)
* [Serverless] Merge two serverless debug lines into one (#2637)

## Fixes
* NGEN - Refactor rejit handler to remove inliners on module unload. (#2602)
* [CLI] Correctly handle end of stream in ProcessMemoryStream  (#2616)

## Build / Test
* Add Tracer testing and more repos to exploration tests (#2308)
* Remove direct Datadog.Trace assembly references in integration tests (#2586)
* [Release] Remove Tracer MSI and Improve release notes categorization (#2607)
* Start allowing patch versions on master (#2613)
* Improve source generator verification (#2614)
* Allow setting `force_run_exploration_tests_isTracerChanged` variables (#2615)
* Upload snapshots directory as an artifact (#2618)
* [Profiler] Use Monitoring-home package in Profiler Rel.Env. (#2622)
* [Release] Add profiler files to version bump (#2630)
* [Release] Upload the windows-tracer-home file from GitLab (#2631)
* Reorder Trace Annotation tests to reduce flakiness (#2633)
* Fix issue where PdbReaderTests fail when running locally but pass in CI (#2646)


[Changes since 2.5.1](https://github.com/DataDog/dd-trace-dotnet/compare/v2.5.1...v2.6.0)

## [Release 2.5.1](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.5.1)

## Summary

* From now on, _Datadog Continuous Profiler_ is released within the MSI on Windows. It is deactivated by default. Set the environment variable `DD_PROFILING_ENABLED=1` to enable it.
* You can now instrument methods through configuration thanks to the `DD_TRACE_METHODS` variable. Public documentation change is in progress (Install 2.6.0 instead if you want to test this feature as we have fixed one issue when using different versions between Custom and Automatic instrumentation). 
* Finally, the release also brings support for B3 and W3C headers  (#2536).

## Tracer

### Changes
* Add clarification to automatic instrumentation docs (#2473)
* Add `ExpandRouteTemplatesEnabled` setting for ASP.NET Core (#2496)
* stop propagating `x-datadog-tags` header (#2507)
* Add ASP.NET support for `DD_TRACE_EXPAND_ROUTE_TEMPLATES_ENABLED` (#2517)
* If the `int` status code is not valid, don't set it (#2529)
* Managed loader cache (#2533)
* SpanContextPropagator refactor (#2536)
* Instrument custom methods through configuration (DD_TRACE_METHODS) (#2543)
* Add DD_TRACE_RATE_LIMIT parameter (#2557)
* Add small amount of Debug logs for runtime metrics submission (#2582)
* Refactor all sync over async disposals (#2583)
* Adds Timeout support to RequestFactories Http implementations. (#2548)

### Fixes
* handle `language` tag during serialization and add to manual spans (#2542)
* Add missing `volatile` in Tracer creation (#2508)
* Adds missing using statement and fix telemetry deadlock (#2574)
* Fix error in HttpWebRequest timeout value. (#2581)

### CLI Tool
* Make ProcessEnvironmentWindows more robust (#2499)
* Add checks for the profiler path in the CLI (#2482)
* Update the CLI tests to use the new EnvironmentHelper methods (#2528)
* CLI checks: consolidate IIS output messages when listing sites/apps (#2532)
* Fix CLI tool failing process checks when using Native Loader (#2551)
* Increase the retry delay in ProcessEnvironmentWindows (#2577)

## CI App
* [CI App] - Agentless Writer (#2402)
* [CIApp] - Add support for XUnit LogsDirectSubmission (#2531)
* [CI-App] Adds test.bundle tag (#2561)
* [CIApp] - Protect foreground thread with a timeout to avoid blocking process shutdown (#2564)
* [CIApp] - Fixes some agentless tags (#2575)
* [CIApp] - Small improvements. (#2584)
* [CIApp] - Add agentless url configuration key (#2589)

## AppSec
* Remove some CI appsec tests since blocking is not supported yet (#2505)
* Increase WAF timeout in tests (#2512)
* [Appsec] Update rules file (#2516)
* [AppSec] Support postfix time format for WAF timeout (#2519)
* [AppSec] small fix: don't log a warning if no waf timeout has been specified (#2576)

## Continuous Profiler
* Reverse to protobuf 3.7.0 to avoid unexpected new dependency (System.Memory.dll) (#2513)
* [Profiler] Implement new pipeline to generate .pprof via libddprof (#2524)
* [Profiler] Backport feature: send heartbeat metric on each export (#2565)
* [Profiler] Prevent additional/useless copies in logging wrappers (#2585)
* [Tracer] Implement Code Hotspot feature (#2587)
* Fix warnings (#2518)
* [Profiler] Use managed code to generate pprof file (#2540)

## Shared
* Allow sharing runtime ids between Tracer and Profiler (and other) (#2474)
* Ensure the native loader works with 3rd party dispatcher (e.g.: Contrast) (#2478)
* Add better handling of nullable type chaining (#2424)
* Shared Loader - Add support for more rewriting points (#2487)
* Add proper spdlog-based logging to NativeLoader (#2489)
* [Cleanup] Move shared classes/files to shared and ensure Profiler, Tracer and Native Loader use them (#2493)
* [Shared Loader] - Fix variable name (#2504)
* [All] Use custom `std::filesystem` implementation for Linux (#2527)
* Add basic PDB reading capability (and vendor-in dnlib) (#2592)
* Update joint MSI with original .NET Tracer configuration (#2597)
* Remove manual call to logger shutdown (#2559)

## Build / Test
* Make all integration tests utilize Native Loader instead of loading `Datadog.Trace.ClrProfiler.Native` directly (#2358)
* Improve error handling in CLI (#2463)
* Increase Redis test matrix (#2472)
* Ignore common test failures (#2477)
* Fixes for the build related to hotfix releases (#2511)
* Add artifacts for the standalone tool (#2514)
* Run profiler pipeline on PRs to hotfix branches (#2522)
* Allow disabling samples on Alpine, and always running only major versions (#2534)
* Reduce number of integration tests built and run on master (#2547)
* Add  `--overwrite true` to Azure upload (#2556)
* Use Azure VMSS hosted runners (#2560)
* Allow skipping builds for some packages on ARM64 (#2562)
* Update test packages and fix MongoDb sample (#2563)
* Fix Yaml in .gitlab-ci.yml (#2566)
* Use CustomTestFramework in runner integration tests (#2590)
* Strengthen GraphQL span expectation to address test flakiness (#2593)
* CLI - Check for suspicious registry keys in WOW6432Node (#2595)
* Fix typo in docker-compose.yml that is causing an error to appear in CI (#2475)
* [Profiler] Add profiler in the automatic version bump process (#2530)
* [Profiler] Fix build_windows_profiler AzOp step (#2541)
* [Tracer] Use the native loader for Windows integration tests (#2549)
* [Profiler] Activate checks in smoke tests for the new pipeline (#2552)
* Run system tests over UDS (#2571)
* Improve docs on Linux builds with Docker on Windows (#2523)

## Misc
* Use mermaid for flow chart (#2476)
* Remove TODO from stylecop.json (#2490)

[Changes since 2.4.4](https://github.com/DataDog/dd-trace-dotnet/compare/v2.4.4...v2.5.1)



## [Release 2.4.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.4.0)

## Changes
* Add Telemetry (#2241, #2431, #2454, #2410)
* Support cleaning of filenames in HttpClient + ASP.NET (#2471)
* Add warning when attempting to use UDS on < .NET Core 3.1 (#2412)
* Make IntegrationRegistry and DD_LOGS_DIRECT_SUBMISSION_INTEGRATIONS case insensitive (#2447)
* [CIApp] - Revert `ci_library.language` tag to `language` (#2433)
* [CIApp] - Ensure the Origin tag value on the public SpanContext .ctor (#2434)
* Update protobuf version to 3.19.4 (#2443)
* Refactor all EnumNgenModuleMethodsInliningThisMethod call sites (#2470, #2442)
* Refactorings to avoid merge conflicts with the Live Debugger (#2452)
* Add support for trace-level tags (vertical propagation) (#2432)
* Updates to CLI command (process checks, IIS checks, version conflict detection) (#2416, #2450, #2448)

## Fixes
* Fix MongoDB integration displaying incorrect query (#2435, #2430)
* Update the http.status_code on root-level aspnet.request spans after TransferRequest calls (#2419)
* clean up `StartSpan()` and `StartActive()` overloads in `Tracer` (#2406)
* Remove unused `IApiRequest.PostAsJson()` method (#2411)
* Fix missing `http.status_code` tag on ASP.NET Core spans with errors (#2458)
* Always set response header tags in ASP.NET Core (#2480)

## Build / Test
* Improvements in `SpanContextPropagatorTests` (#2414)
* Improvements to CI reliability (#2438, #2449, #2451, #2453, #2456, #2457, #2462, #2467, #2468)
* Add regression tests for running in partial trust environments (#2338)
* Include ad-hoc integration versions for coverage (#2311)
* Update README badges (#2418)
* Trigger deployment to the reliability environment (#2362)
* Update `.vsconfig` (#2407)
* Setup Github Actions for the profiler CI (#2415)
* Add SampleHelpers.CreateScope (#2427)
* Update PR template (#2429)
* Add Auth header to HttpClient that downloads Azure DevOps build artifacts (#2436)
* New tags useful for throughput testing (#2439)
* Increase coverage in mongodb integration tests (#2469)
* Describe the best scenarios to upgrade from v1 to v2 (#2417)
* Adding more documentation on instrumenting specific methods (#2441)

[Changes since 2.3.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.3.0...v2.4.0)


## [Release 2.3.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.3.0)

## Changes
* Refactor Rejit Handling to support debugger use case (#2250)
* Add internal "start" api to `Tracer`/`TracerManager` (#2330)
* Implement agent connectivity checks + add UDS support (#2337)
* Check the registry in the CLI (#2403)
* [AppSec] Upgrade waf to 1.0.17, Support Arm and fix unimportant memory leak (#2357)
* [AppSec] Configurable timeout for the WAF (#2400)
* [CIApp] - Adds CI Library Language and Version according to CIApp specs. (#2388)
* [CIApp] - Change CIEnvironmentValues from static to singleton. (#2389)
* [Serverless] interact with extension (#2352)
* [Serverless] add void return type support for AWS Lambda (#2413)

## Fixes
* Remove `TraceContext.SamplingPriority` setter (#2368)
* use `int` internally instead of `enum` for sampling priority values (#2372)
* Don't log to Console.WriteLine (#2379)
* remove unused `FormatterResolverWrapper` (#2384)
* [AppSec] Fix incorrect type arguments to AppSec Debug log (#2392)

## Build / Test
* Use SkippableFact in payload tests (#2343)
* Small fix for environment configuration source tests (#2361)
* Skip Cosmos tests for now (#2364)
* Re-use ultimate pipeline on forked repositories (#2373)
* Add support for ServiceStack.Redis 6.x (#2374)
* Explicitly allow public reads on objects we upload to S3 from gitlab (#2376)
* Update FluentAssertions to 6.4.0 (#2386)
* Fix the benchmark project build (#2391)
* Bind the agent in the CLI tests (#2393)
* Display a warning when a test has been running for too long (#2396)
* [Gitlab] More explanations on the --grant option used to upload artifacts (#2397)
* [Serverless] Fix AWS Lambda integration tests (#2408)
* [Release] A few enhancements after last release (#2387)
* Fairly minimal .vsconfig (#2401)
* Move profiler source files into the tracer repository (#2404)
* Add profiler x64 MSI to releases (#2409)


[Changes since 2.2.0](https://github.com/DataDog/dd-trace-dotnet/compare/v2.2.0...v2.3.0)


## [Release 2.2.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.2.0)

## Changes
* Add support for direct log submission (#2240, #2332)
* Add UDS Transport (#2142)
* [AppSec] Prepare the public beta of the product
  * Rate Limiter for appsec traces (#2350)
  * Conform to new standard logs docs and remove some spammy logs (#2129)
  * Refactoring of instrumentation gateway, call security at end request for 404 rules (#2251)
* [Serverless] auto instrument lambda handler (#2233)
* [AAS] Allow using custom metrics or tracing without automatic tracing (#2186)
* [AAS] Azure functions enabled by default, but still unpluggable (#2326)
* [AAS] Default debug logs to false (#2314)
* [CLI] Invest in our CLI tool to ease onboarding
  * Add process checks to the CLI  (#2323)
  * Add a test to detect when the CLI home folder is missing (#2320)
  * Add new command line arguments (#2295)
  * Migrate CLI to Spectre.Console  (#2254)
  * Add artifact tests for the dd-trace tool artifacts (#2280)
* Add SpanContext.None (#2309)
* Add initial support for x-datadog-tags propagation header (horizontal propagation) (#2178)
* Move some static readonly fields to const (#2292)
* Documentation
  * Add documentation for new InstrumentationDefinitions generator (#2317, #2310)
  * Delete outdated blog entry (#2304)
* Add TryParse function from WSTRING to int (#2369)

## Fixes
* Fix recording for `405 Method Not Allowed` in ASP.NET Core integration (#2333)
* Add `#if NETFRAMEWORK` to System.Web integrations #2294
* Avoid potential exception in Security constructor #2235

## Build / Test
* [DEPENDABOT] Ignore Patches (#2315)
* [Build] Add a no-op pipeline for PRs without code changes (#2378, #2347, 2334, 2303, #2296, #2342, 2287)
* [Release] Make the rellease process faster (#2377, #2375, #2351, #2346, #2335, #2279)
  * Make releases instant(ish) (#2324)
  * Automatic upload of MSIs and Nugets (#2340)
* [Build] Add env variable in CI builds to select a specific ref for the continuous profiler build (#2345)
* Don't install the .NET tool in the CI build  (#2363)
* Add retry to cosmosdb initialization (#2348)
* Fix some test data (#2329)
* Bump the version of SourceLink  (#2319)
* Use a source generator to build InstrumentationDefinitions (#2288, #2305)
* Update Verify files and version (#2301)
* CI Improvements (#2306)
* Update TagsList generation output and add verification action (#2285)
* Run adhoc throughput test (#2248)
* [Test Package Versions Bump] Updating package versions (#2284)
* SpanContextPropagator unit tests (#2273)


[Changes since 2.1.1](https://github.com/DataDog/dd-trace-dotnet/compare/v2.1.1...v2.2.0)



## [Release 2.1.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.1.0)

## Changes
* Added support for instrumenting abstract methods (#2120, #2169)
  * Enables support for generic ADO.NET libraries, for example IBM.Data.Db2(#1494)
* Ignore ping commands in MongoDB (#2216)
* [CiApp] Include .NET 6.0 in dd-trace tool (#2206)
* Add additional constructor to TracerSettings for discoverability (#2266)
* Performance improvements and refactoring
  * Expand usage of StringBuilderCache (#2214)
  * Code clean up in `SpanContextPropagator` (#2180, #2261)
  * Add more attributes from `System.Diagnostics.CodeAnalysis` namespace (#2181)
  * Move logs-injection related classes to sub-folder (#2238)
  * Explicitly state contentType when calling IApiRequest.PostAsync() (#2237)
  * Remove unused `ITraceContext` (#2225)

## Fixes
* Support child actions in aspnet (#2139)
* Do not normalize periods in header tags if specified by the customer (#2205)
* Replace MongoDB/WCF reflection lookups with DuckTyping (#2183)
* Remove all LibLog code and simplify ScopeManager code (#2184)
* Fix shared installer version (#2277, #2209)

## Build / Test
* Add Exploration Tests on Linux (#2193)
* Remove unused test case for calltarget abstract (#2215)
* Consolidate mock span implementations (#2119)
* Add DuckType Best Practices documentation in Readme.md (#2223)
* Add Source Generator for TagsList (#2076, #2258, #2262)
* [Test Package Versions Bump] Updating package versions (#2145, #2219, #2231, #2246, #2276)
* Pipeline reliability updates (#2149, #2226)
* Fix flaky test in AspNetVersionConflictTests (#2189)
* Fix Datadog.Trace.sln build issues (#2192)
* Add more tests around public API (#2202)
* Rewrite logs injection benchmarks (#2204)
* Disable parallelization in runtime metrics tests (#2227)
* Remove ConcurrentDictionary in SpanStatisticalTests (#2229)
* Add a Nuke target to update snapshots (#2232)
* Fix benchmark allocation comparison (#2236, #2207)
* [AppSec] Improve testing (#2239)
* Add regression tests for the tool command line arguments (#2243, #2253, #2263)
* Add workaround to support VS2022 with Nuke (#2252)
* Run GraphQL tests against latest package versions (#2264)
* [Test Package Versions Bump] Updating package versions ()

[Changes since 1.31.1](https://github.com/DataDog/dd-trace-dotnet/compare/v1.31.1...v2.1.0)

## [Release 2.0.1](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.0.1)

## Changes
* Add README for Datadog.Trace NuGet package (#2069)
* Re-implement NLog logs injection (#2096)
* Remove LockSamplingPriority (#2150)
* Re-implement Serilog logs injection (#2152)
* Reset the AsyncLocal DistributedValue when starting an automatic instrumentation continuation (#2156)
* [Redo] Fix logs injection to work correctly when there's a version mismatch (#2161)
* Revert "Disable version conflict fix (#2155)" (#2162)
* Isolate transport settings (#2166)
* Fix parser null ref and upgrade rule-set (#2167)
* [AppSec] Handle null keys when reading headers, cookies and query strings (#2171)
* Synchronize runtime id across versions of the tracer (#2172)
* Fix build paths in README (#2175)
* Minor improvements (#2177)
* Include missing properties on Exporter Settings (#2179)
* [AppSec] Update rules file 1.2.4 (#2190)
* [2.0] Simplify Tracer.StartActive overloads to match ITracer.StartActive overloads (#2176)
* Changes types visibility (#2185)

## Fixes
* [2.0] - Skip loader injection on profiler managed loader (#2196)

## Build / Test
* [appsec] throughput tests (#2160)
* Rename profiler projects (#2187)
* Modify tests to use Tracer.StartActive(string, SpanCreationSettings) (#2191)
* Fix warnings in Nuke (#2174)
* * Properly disable parallelization in AzureAppServicesMetadataTests (#2173)

[Changes since 1.31.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.31.0...v2.0.1)

## [Release 2.0.0-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v2.0.0-prerelease)

## Changes
* Resolver and Formatter improvements for domain-neutral scenarios. (#1500)
* Remove unused throughput test (#1802)
* Couchbase instrumentation (#1925)
* [2.0] Add ImmutableTracerSettings (#1951)
* [2.0] Remove obsolete APIs (#1952)
* [2.0] Drop support for .NET < 4.6.1 (#1957)
* [2.0] - Remove CallSite instrumentation (#1958)
* [2.0] Update default value of DD_TRACE_ROUTE_TEMPLATE_RESOURCE_NAMES_ENABLED to true (#1961)
* [2.0] - Native stats fixes (#1967)
* [2.0] Make various APIs internal (#1968)
* [2.0] - Adds a simple agent port checker on CI Visibility scenarios. (#1972)
* [2.0] Mark deprecated settings obsolete (#1974)
* [2.0] Cleanup old factory method and tests (#1980)
* fold `IntegrationIds.ElasticsearchNet5` into `ElasticsearchNet` (#1983)
* [2.0] - Remove unnescessary copies from native side. (#1989)
* [2.0] Handle multiple tracer instances gracefully (#1990)
* Improves DomainMetadata class (#2003)
* [2.0] Split integration id `AdoNet` into individual ids per db type (#2008)
* [2.0] Use distributed tracing for compatibility across different versions of the tracer (#2020)
* [2.0] Rename ReplaceGlobalSettings() -> Configure() (#2023)
* [2.0] Various small DiagnosticObserver optimisations (#2024)
* [2.0] Use buster-based debian for building (#2032)
* Update CI App specs (#2035)
* Profiler uses environment variables instead of current module for pinvoke generation (#2042)
* Remove dependency from the shared project to main project (#2043)
* [2.0] - Detect current module at runtime and use it for PInvoke rewriting (#2044)
* [2.0] Relax duck type visibility requirements (#2045)
* [2.0] Simplify IntegrationSettingsCollection (#2048)
* [AppSec] Waf fixes: reading register for waf and unit tests for alpine (#2060)
* Restoring Couchbase instrumentation (#2064)
* Remove the newline between the log message and properties (#2070)
* Update supported ADO.NET versions (#2077)
* Remove CIApp Feature Tracking (#2088)
* Change the public API to only use ISpan / IScope (#2090)
* CallTarget ByRef (#2092)
* Add a pointer to the "Performance Counters and In-Process Side-By-Side Applications" doc (#2093)
* Add space in log line (#2094)
* Mock the active span when using multiple versions of the tracer (#2095)
* Add helper for collecting host metadata (#2097)
* Change the CallTargetReturn struct to a ref struct (#2103)
* [CIApp] - MsTest 2.2.8 integration. (#2107)
* Bump supported version of NUnit3TestAdapter (#2118)
* [AppSec] Fix tag prefix bug (#2123)
* Add a big fat warning in NativeCallTargetDefinition file (#2126)
* Use the non truncated UserAgent property in .netfx webapi (#2128)
* Update ITracer interface (#2131)
* Add space before exception message (#2133)
* Make Span internal (#2134)
* Improve performance of AutomaticTracer (#2135)
* Log additional information about the AssemblyLoadContext (#2136)
* Reinstate Integration.AdoNet integration (#2137)
* DBScopeFactory improvements. (#2138)
* Use PathBase.ToUriComponent in AspNetCoreDiagnosticObserver (#2141)
* Adds feature flag to disable integration version checks. (#2147)
* Disable version conflict fix (#2155)

## Fixes
* [2.0] Additional cleanup from CallSite removal (#1966)
* [2.0] - Refactor Integration struct, and remove unused code. (#1969)
* [2.0] - Remove unused files (#1985)
* [2.0] Cleanup some more obsolete usages (#1997)
* Remove SpanId argument from StartActiveWithTags (#2017)
* [2.0] Minor restructuring of logging files (#2040)
* [2.0] Add modified WCF CallTarget instrumentation via opt-in environment variable (#2041)
* Fix a couple of obsolete API usages (#2056)
* [2.0] remove leftover references to `integrations.json` and `DD_INTEGRATIONS` (#2073)
* [2.0] remove unused class `MethodBuilder` and test references (#2074)
* Fix disabled integrations log message (#2078)
* CallTarget ByRef: Fix ByRef Generics arguments (#2099)
* Fix host metadata kernel information (#2104)
* Fix benchmarks comparison (#2130)

## Build / Test
* [2.0] Add support for .NET 6 (#1885)
* [2.0] Update GitLab build to use .NET 6 SDK (#2010)
* [2.0] Fix ASP.NET Core tests + snapshots (#2012)
* [2.0] Add .NET 6 WebApplicationBuilder tests (#2016)
* Don't push artifacts to AWS/Azure unless on main/master (#2018)
* [2.0] Add Linux installer smoke tests (#2036)
* Switch to using curl to send AzDo build GitHub status (#2049)
* Try switch dependabot generation to use pull_request_target (#2055)
* Don't throw in AgentWriterBenchmark (#2057)
* Allow running ITests locally on Mac (#2063)
* [Test Package Versions Bump] Updating package versions (#2072)
* Implementation of Exploration Tests (#2089)
* Redesign package version generator to allow more granular control (#2091)
* Fix flaky test in unit tests (#2106)
* Centralize Mock Trace Agent Initialization (#2114)
* Update dependabot/Nuke targets  (#2117)
* Fix asp snapshots file names (#2148)

[Changes since 1.31.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.31.0...v2.0.0-prerelease)

## [Release 1.30.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.30.0)

## Changes
* Make vuln app database samples path work cross OS (#1824)
* Add the standardizes logs for AppSec (#1894)
* Refactor reverse duck-typing and add negative tests (#1900)
* Additional updates for the joint MSI (#1915)
* Correct _dd.appsec.enabled (#1918)
* Refactor ModuleMetadata handling to reduce memory allocations (#1931)
* [Appsec] Send events in utf 8 without byte marker (#1932)
* Use UserKeep(2)/UserReject(-1) in the rules-based sampler (#1937)
* Add AssemblyLoadContext to logs for netcoreapp assembly builds (#1977)
* Update tests and CI App environment variable parser fixes. (#1995)
* Cherry-pick/backport to master (#1996)
* [AppSec] Update waf version to 1.14  (#1998)
* Use sensible default service name in AAS (Functions & WebApps) (#2007)

## Fixes
* Shared Managed Loader delays loading assemblies until AD has initialized. (#1916)
* Fix typo in comments (#1928)
* Escape http.url tag in AspNetCore spans (#1938)
* Properly set sampling priority when using GetRequestStream (#1947)
* Fix issue with WAF with x86 on x64 (#1984)
* Add modified WCF CallTarget instrumentation via opt-in environment variable (#1992)
* Stop writing warning to log about ServiceFabric if we're not running in ServiceFabric (#1999)

## Build / Test
* Add test application for MySqlConnector nuget package (#1863)
* Build a beta MSI that contains multiple .NET products (#1870)
* Don't use ITestOutputHelper after test has finished (#1877)
* Improve testing for Aerospike (#1889)
* Upgrade to Alpine 3.14 (#1899)
* Remove the "comprehensive" testing suite (#1907)
* Clean the workspace before building on ARM64 (#1908)
* Create version.txt (#1917)
* Update Datadog.Trace to 1.19.1 in regression test (#1919)
* Don't downgrade cmake on OSX (#1920)
* Include the package version in all the MySqlConnector tests (#1921)
* Modify the GitLab CI to build and sign the multi-product MSI (#1924)
* Give some time for the aspnetcore process to exit in AppSec tests (#1926)
* Use GitHub API to hide old code coverage/benchmark reports when adding a new one (#1927)
* Run log injection tests on linux (#1929)
* Update dependabot PRs  (#1930)
* Small build fixes (#1936)
* Add a "LatestMajors" option for testing all major package versions (#1939)
* Add system tests into CI (#1942)
* Fix GitHub Actions workflows (#1946)
* Fix condition in Datadog.Trace.proj breaking the build on master (#1950)
* "Update test package versions" PR has to run UpdateIntegrationsJson (#1954)
* Treat release/ branches as the "main" branch (#1963)
* Use anyCPU on Mac as well for target: CompileRegressionDependencyLibs (#1994)
* Don't push artifacts to AWS/Azure unless on main/master (#2019)

[Changes since 1.29.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.29.0...v1.30.0)

## [Release 1.29.1-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.29.0)

## Changes
* [Appsec] Send events in utf 8 without byte marker (#1932)

[Changes since 1.29.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.29.0...v1.29.1-prerelease)

## [Release 1.29.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.29.0)

## Changes
* Re-implement log4net logs injection (#1710)
* [AppSec] Send ip addresses headers to the backend (#1764)
* CI Visibility Mode v1 (#1795)
* Add PInvoke Map rewriting in all platforms to support native library renaming (#1809)
* CallSite instrumentation - Add exceptions to active span during ASP.NET Web API 2 message handler exception (#1817)
* [CIVisibility] Add Test Framework version to test spans (#1828)
* Add lookup for `LocalRootSpanId` property and tests for `SpanId` and `LocalRootSpanId`.  (#1839)
* Add LifetimeManager for handling shutdown events (#1841)
* Report attack when response has ended (#1847)
* [CIVisibility] Update CI namespace types (#1864)
* Add tags for App Sec (#1869)
* Cleanup startup logs (#1890)
* Reduce the number of times we call the WAF (#1901)

## Fixes
* Skip WriteTrace call when no there's no spans and improve filtering (#1843)
* Fix bug logging response even if successful (#1874)
* [AppSec] Fix appsec event tag value (#1898)

## Build / Test
* Generate Dependabot File for Integrations (#1754)
* Scan integration test logs for errors (#1776)
* Post benchmark result comparison as a comment to the PR (#1811)
* Small build improvements (#1813)
* Dont test all integration package versions on every PR (#1818)
* Parallelise Windows integration tests by framework (#1819)
* Change more timeouts in MassTransit (#1829)
* Add a sleep to CallTargetNativeTests to minimize risks of segfaults on 2.1 (#1830)
* Fix path in gitlab.bat after repository move (#1832)
* Enable static analysis for ConfigureAwait (#1833)
* Update Gitlab build image to use 5.0.401 SDK (#1834)
* Skip segmentation faults in .NET Core 2.1 tests (#1835)
* Fix transient error in aspnetcore tests (#1836)
* Use temporary folder for NServiceBus storage (#1840)
* Add a separate performance pipeline for running Performance tests (#1842)
* Additional updates to launchSettings.json for test applications (#1848)
* Fix performance pipeline (#1851)
* Use Xunit.SkippableFact for inconclusive tests (#1858)
* Update test package versions (#1862)
* Add more information to aerospike tags (#1865)
* Kill the old Samples.Shared project (#1867)
* Delete performance pipeline, and manually update GitHub statuses (#1868)
* Initialize LocalDB ahead of time in the CI (#1873)
* Handle the expected segfault in smoke tests (#1878)
* Fix errors in the CI when the startup log thread gets aborted (#1879)
* Test the tracer works with F# web framework 'Giraffe' (#1888)
* Add sanity check for _OR_GREATER compiler directives (#1895)
* Skip Pipeline for Dependabot Lures (#1905)

[Changes since 1.28.8](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.8...v1.29.0)

## [Release 1.28.8](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.8)

## Changes
* Adds automatic instrumentation for GraphQL 3 and 4 (#1751)
* Adds automatic instrumentation for Elasticsearch 7 (#1760, #1821)
* Adds initial beta Azure Functions automatic instrumentation (#1613)
* Remove CallTarget Integrations from json file. Integrations are now loaded directly from the dll. (#1693, #1780, #1771)
* Add exceptions to active span during ASP.NET Web API 2 message handler exception (#1734 #1772)
* Refactor ILogger integration (#1740, #1798, #1770)
* Refactor repository folder locations (#1748, #1762, #1762, #1806, #1759, #1810)
* Updates to the shared native loader (#1755, #1825, #1826, #1815, #1729)
* AppSec updates (#1757, #1758, #1768, #1777, #1778, #1796)
* Improve DuckType generic methods support (#1733)
* Rename ADO.NET providers integration names (#1781)
* Enable shared logger for managed log file (#1788)
* Remove unused ISpan/IScope (#1746, #1749)

## Fixes
* Restore Tracer.ActiveScope in ASP.NET when request switches to a different thread (#1783)
* Fix duplicating integrations due to multiple Initialize calls from different AppDomains. (#1794)
* Fix reference to mscorlib causing failures with reflection (#1797)
* Propagate sampling priority to all spans during partial flush (#1803)
* JITInline callback refactor to fix race condition. (#1823)

## Build / Test
* Update .NET SDK to 5.0.401 (#1782)
* Improvements to build process and automations (#1812, #1704, #1773, #1792, #1793, #1799, #1801, #1808, #1814)
* Disable memory dumps in CI (#1822)
* Fix compilation directive for NET5.0 (#1731)
* Restore the original env-var value before asserting. (#1816)
* Catch object disposed exception in Samples.HttpMessageHandler (#1774)
* Add minimal test applications that use service bus libraries (#1690)
* Synchronously wait for tasks in HttpClient sample (#1703)
* Update test spans from Crank runs (#1592)
* Update code owners (#1750, #1785)
* Exclude liblog from code coverage by filepath (#1753)
* Move tracer snapshots to /tracer/test/snapshots directory (#1766)
* Increase timeout in MassTransit smoke tests (#1779)
* Fix CIEnvironmentVariable test (#1765)

[Changes since 1.28.7](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.7...v1.28.8)

## [Release 1.28.6](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.6)

## Changes
* Add support for Aerospike (#1717)
* Reduce native memory consumption (#1723)
* Implement 1.0.7 of libddwaf library for AppSec (#1732, #1742)
* Finalise naming of Datadog.Monitoring.Distribution NuGet package (#1720, #1728)

## Fixes
* AppSec Header keys should be lower case (#1743)

## Build / Test
* Updates to code coverage (#1699)
* Fixes for various flaky tests (#1713, #1715, #1718, #1719, #1722
* Package windows native symbols in a separate archive (#1727)
* Disable AppSec crank till a new runner machine can be created (#1739)
* Updates to shared loader build (#1724, #1725, #1735, #1736)

[Changes since 1.28.4](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.4...v1.28.6)

## [Release 1.28.5-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.5-prerelease)

## Changes
* Remove usage of non-builtin types in Attribute named arguments (#1601)
* Add Microsoft.Extensions.Logging.ILogger instrumentation (#1663)
* Adding appsec crank scenarios (#1684)
* Proxy calls to dl (#1686)
* Add tracer metrics to startup logs (#1689)
* New version of the WAF (#1692)
* Merging repos: 'dd-shared-components-dotnet' into 'dd-trace-dotnet'. (#1694)
* Sending more relevant data to backend (#1695)
* Prepare the `/shared` folder for consumption by the Profiler. (#1697)
* Don't cache the process instance for runtime metrics (#1698)
* Use AppDomain.CurrentDomain.BaseDirectory to get current directory for configuration (#1700)
* Don't trigger Tracer-specific CI for changes to shared assets not used by the Tracer (#1701)

## Fixes
* Add PreserveContext attribute for async integrations (#1702)

## Build / Test
* Add end-to-end integration tests for logs injection (#1637)
* Produce NuGet package to deploy automatic instrumentation (#1661)
* Adds Execution time benchmarks (#1687)
* Add fix for Samples.MultiDomainHost.App.NuGetHttpWithRedirects test application (#1691)
* Reduce snapshot file path length (#1696)

[Changes since 1.28.2](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.2...v1.28.5-prerelease)

## [Release 1.28.3-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.3-prerelease)

## Changes
* Adds Datadog.AutoInstrumentation.NativeLoader (#1577)
* The v0 version of App Sec (#1647)
* Read performance counter values from environment variables in AAS (#1651)
* Improve error handling for performance counters (#1652)
* Add instrumentation for Begin/EndGetResponse to WebRequest (#1658)
* Cache native AssemblyReference instances (#1665)
* Use link shortener for IIS permissions (#1666)
* Native profiler Initialize callback optimization (#1672)
* Update CI Visibility specification (#1682)

## Fixes
* Fixes native regex usage on non windows platforms. (#1662)

## Build / Test
* Merge auto-instrumentation code into Datadog.Trace.dll (#1443)
* replace "minimal" solution with a solution filter (#1631)
* Add support for a temporary NGEN pipeline (#1642)
* Small build improvements (#1646)
* Filter now applied to the samples when compiling (#1653)
* Crank native profiler fix (#1655)
* Reduce length of snapshot paths (#1657)
* Update GitHub action release workflows (#1659)
* Fixes crank pipeline on PR merge commits. (#1669)
* Disable CallSite scenario from Throughput tests. (#1674)
* Removes code for Callsite scenario from the throughput tests (#1679)
* Add a custom test framework to monitor execution of unit tests in ducktyping library (#1680)
* Add tests for changes to Datadog.Trace's Public API (#1681)

[Changes since 1.28.2](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.2...v1.28.3-prerelease)

## [Release 1.28.2](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.2)

## Changes
* Add additional logs injection fallback for NLog 1.x (#1614)
* Remove version from the `test.framework` tag in CIApp (#1622)
* Fix ReJIT and Shutdown log levels (#1624)
* Logger API refactoring (#1625)
* Add experimental NGEN support (#1628)
* Clear metadata when an appdomain unloads (#1630)
* Don't add the sampling priority header if empty (#1644, #1649)

## Fixes
* Fix CIApp in latest version of MSTest (#1604)
* Add fallback for logs injection for NLog versions < 4.1.0 (#1607)
* Fix PInvokes to the native lib on non windows os. (#1612)
* Add fix for log injection with log4net.Ext.Json versions < 2.0.9.1 (#1615)
* Fix CIApp Feature Tracking (#1616)
* Fix crank project reference (#1617)
* Fixes the dd-trace exit code always returning 0 (#1621)
* Preserve the task cancelled state when using calltarget instrumentation (#1634)
* Fix the native logger path issue (#1635)
* Add better error handling for the Header Tags feature accessing System.Web.HttpResponse.Headers (#1641)

## Build / Test
* Add analyzer project + ThreadAbortAnlayzer to detect inifinte loops on ThreadAbortException (#1325, #1619)
* Add ASP.NET Core on IIS Express tests (#1582)
* Split Windows regression tests and integration tests to save drive space (#1586)
* CIApp - Add support to add custom env-vars from dd-trace wrapper (#1594)
* Merge tools into Nuke (#1605)
* Make the benchmark step optional (#1608)
* Add GitHub workflows for automating Release creation (#1611)
* Fix throughtput/crank pipeline. (#1618)
* Fix ARM64 Integration tests (#1629)
* Exclude more vendored files from code coverage (#1632)
* Add additional scrubbing for stacktraces in snapshots (#1633)
* Fix throughput tests (#1650)

[Changes since 1.28.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.28.0...v1.28.2)

## [Release 1.28.1-prerelease](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.1-prerelease)

## Changes
* Add a public ForceFlushAsync API on the Tracer (#1599)
* CIApp: Update Bitrise spec (#1593)

## Fixes
* Fix memory leak in native code (#1564, #1600)

## Build / Test
* Switch to Nuke consolidated pipeline (#1595, #1587, #1598)
* Add a custom test framework to monitor execution of unit tests (#1572)

[Changes since 1.28.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.29.1...v1.28.1-prerelease)

## [Release 1.28.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.28.0)

## Changes
* Add support for NestedTypes and GenericParameters to EnsureTypeVisibility (#1561)
* Add support for Microsoft.Data.SqlClient 3.* (#1579)
* Enable calltarget by default on .NET 4.6+ runtimes (#1542)
* Utilize lower-overhead CustomSerilogLogProvider for older LogContext.PushProperties API when LogContext.Push API is not present (#1560)
* Ducktype - Explicit interface method implementation support (#1555)
* NUnit integration improvements (#1533)
* Add automatic instrumentation for AWS SQS (#1471)
* Upgrade spdlog to 1.4 and move to Static lib version (#1507)
* Cosmos Db support (#1473)
* Add net5.0 support to dd-trace (#1516)
* Avoid the trace copy when flushing spans (#1502)
* CIApp: Update CircleCI spec (#1503)

## Fixes
* Initialize performance counters asynchronously (#1564)
* Use a UUID for runtime-id instead of container id (#1548)
* Revert the order in which the log providers are resolved (#1578)
* Fixes environment values in the logs on non windows platforms (#1581)
* Ducktyping - Replace "calli" call over generic methods (#1557)
* Fix spans flushing on Testing framework instrumentations (#1535)
* Adds CorLib detection for assembly ref (#1522)
* Modify GetReJITParameters callback method to never return E_FAIL HRESULT (#1517)
* Flush both span buffers in a FlushTracesAsync() call (#1514)
* CIApp: Correctness and stability fixes. (#1504)
* AgentWriter FlushTracesAsync changes (#1501)

## Build / Test
* Remove callsite benchmarks and set iteration time back to 2 seconds (#1511)
* Nuke build: overwrite files when copying trace home directory (#1567)
* Wait 10 more seconds on runtime metrics tests (#1566)
* Hide warnings for EOL .NET Core targets (#1569)
* Fix x86 builds in consolidated pipeline (#1563)
* Fix race condition in PerformanceCountersListenerTests (#1573)
* Update README (#1576)
* Reduce dependencies between build tools and helper projects (#1568)
* CI tweaks (#1570)
* Fix "PrepareRelease msi" command (#1583)
* Fix flaky Kafka test (#1585)
* Small ASP.NET Snapshot refactoring (#1580)
* Don't create an azure artifact (#1589)
* Change native format to custom style (#1553, #1544)
* Update ci provider extractor according to specs (#1554)
* Add small CI fix and docker optimization (#1551)
* Upgrade non windows native builds to C++17 (#1543)
* Fix Enable32Bit flag for IIS container (#1536)
* Add an OWIN test application to the integration-tests pipeline (#1525)
* Small build improvements (#1531, #1524)
* Downgrade the version of cmake used for MacOs builds (#1529)
* Fix xUnit 2.2.0 test flakyness (#1526)
* Fix CosomsDb tests and disable PR triggers for old pipelines (#1523)
* Fix Nuke pipeline and remove some unused sample projects (#1521)
* Convert GitLab package signing build to use Nuke targets (#1512)
* Enable ultimate pipeline for PRs (#1515)
* Delete project NugetProfilerVersionMismatch (#1520)
* Crank sample app profiler detector. (#1518)
* Fix race condition in runner pipeline (#1510)
* Include Nuke build project in the sln (#1508)
* Add Nuke build project and update consolidated pipeline (#1476)
* Cleanup project files (redux) (#1499)

[Changes since 1.27.1](https://github.com/DataDog/dd-trace-dotnet/compare/v1.27.1...v1.28.0)

## [Release 1.27.1](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.27.1)

## Fixes
* Fix possible crash condition in .NET Framework 4.5, 4.5.1, and 4.5.2 (#1528, #1539)

## Build
* Update build pipelines to run in release/* and hotfix/* branches where appropriate (#1545, #1546)

[Changes since 1.27.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.27.0...v1.27.1)

## [Release 1.27.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.27.0)

## Changes
* Add ARM64 support (.NET 5 Only) (#1449)
* Add MSMQ automatic instrumentation integration (#1463)
* Add Confluent.Kafka automatic instrumentation integration (#1444, #1492)
* Exclude well-known URLs from tracing, to avoid multiple top level spans in AAS (#1447)
* Optimize log injection with NLog and log4net (#1475, #1489)
* _dd.origin tag improvements for CIApp (#1481)
* Cache MessagePack Span tag keys in UTF8 (#1482)
* Add DuckInclude attribute (#1487)

## Fixes
* Handle exceptions in async integrations in Calltarget (#1458)
* Fix Call opcode in DuckTyping on struct targets (#1469)
* Refactor DisposeWithException invocations to remove null conditional operator (#1493)
* Add runtime-id tag to metrics to improve Fargate support (#1496)
* Remove the static collection in the HTTP module (#1498)

## Build / Test
* Remove stale AAS tests (#1466, #1467)
* Add Windows container sample (#1472)
* Add tests for IIS classic mode (#1462)
* Add CIApp test framework integrations test suite (#1317)
* Add and enforce copyright headers (#1445, #1485)
* Clean up project files (#1464, #1468)
* Add GH Action to auto-create benchmark branch (#1483)
* Add throughput test for ARM64 (#1490)
* Convert ASP.NET tests to use Snapshot Testing with VerifyTests/Verify
* Fix .vcxproj file for latest msbuild version. (#1495)
* Remove a few benchmarks to make the pipeline faster (#1497)
* Increase crank duration to 4 minutes (#1505)

[Changes since 1.26.3](https://github.com/DataDog/dd-trace-dotnet/compare/v1.26.3...v1.27.0)

## [Release 1.26.3](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.26.3)

## Fixes
* Fix crash in the ASP.NET integration when running in IIS in classic mode (#1459)
* Fixes dynamically emitted methods signatures (#1455, fixes #1232)


## Build / Test
* Add benchmarks for log4net and nlog (#1453)
* Update CoreCLR headers from dotnet/runtime v5.0.5 tag (#1451)
* Adds the FeatureTracking tool and CIApp implementation (#1268)

[Changes since 1.26.2](https://github.com/DataDog/dd-trace-dotnet/compare/v1.26.2...v1.26.3)

## [Release 1.26.2](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.26.2)

## Changes
* Reduce overhead when using log injection (`DD_LOGS_INJECTION`)  with Serilog (#1435, #1450)
* Use the profiler API instead of the IIS configuration to register the ASP.NET integration (#1280)
* Various optimizations (#1420, #1425, #1434, #1437, #1448)
* Allow calltarget instrumentation of nested classes (#1409)
* Add debug logs to help diagnose partial flush issues (#1432)
* Add execution time logs for native callbacks (#1426)
* Upgrade LibLog to 5.0.8 (#1396)


## Fixes
* Remove obsolete "Using eager agent writer" warning at startup (#1441)
* Fix wrong service name when a DbCommand implementation is named "Command" (#1430, fixes #1282)


## Build / Test
* Run calltarget integration tests only with inlining (#1439, #1452)
* Clean up the PrepareRelease tool (#1442)
* Stop using external domains in integration tests (#1438)
* Prevent dependabot from opening PR's against the Microsoft.Build.Framework NuGet package (#1427)
* Remove useless dependency from benchmark project (#1428)
* Fix a build issue with the MSI (#1423)

[Changes since 1.26.1](https://github.com/DataDog/dd-trace-dotnet/compare/v1.26.1...v1.26.2)

## [Release 1.26.1](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.26.1)

## Changes
* Serialize tags/metrics in a single pass to improve performance (#1416)
* Add Ducktype reverse proxy for implementing interfaces indirectly (#1402)

## Fixes
* Don't throw or log exceptions in TryDuckCast methods (#1422)
* Fix git parser on really big pack files (>2GB) in CIApp (#1413)

## Build / Test
* Reinstate the consolidated multi-stage build pipeline (#1363)
* Enable endpoint routing in aspnetcore benchmark (#1418)
* Re-enable AspNet integration tests in CI (#1414)
* Update NuGet packages in integration tests, under existing instrumentation version ranges (#1412)

[Changes since 1.26.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.26.0...v1.26.1)

## [Release 1.26.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.26.0)

## Changes
* Compute top-level spans on the tracer side (#1302, #1303)
* Add support for flushing partial traces (#1313, #1347)
  * See [the documentation](https://docs.datadoghq.com/tracing/setup_overview/setup/dotnet-core/#experimental-features) for instructions on enabling this feature.
* Enable Service Fabric Service Remoting instrumentation out-of-the-box (#1234)
* Add log rotation for native logger (#1296, #1329)
* Disable log rate-limiting by default (#1307)
* CallTarget refactoring and performance improvements (#1292, #1305, #1279)
* CIApp: Add a commit check before filling the commiter, author and message data (#1312)
* Update ASP.NET / MVC / WebApi2 Resource Names (#1288)
  * See [the documentation](https://docs.datadoghq.com/tracing/setup_overview/setup/dotnet-framework/#experimental-features) for instructions on enabling this feature.
* Update ASP.NET Core Resource Names (#1289)
  * See [the documentation](https://docs.datadoghq.com/tracing/setup_overview/setup/dotnet-core/#experimental-features) for instructions on enabling this feature.
* Report tracer drop-rate to the Trace Agent (#1306, #1350, #1406)
* Update URI "cleaning" algorithm to glob more identifier-like segments and improve performance (#1327)
* Upgrade Serilog & Serilog.Sinks.File Vendors (#1345)
* Update OpenTracing dependency from 0.12.0 to 0.12.1 (#1385)
* Include PDB symbols in MSI installer, and linux packages (#1364, #1365)
* Generate NuGet package symbols (#1401)
* Improve `DD_TRACE_HEADER_TAGS` to decorate web server spans based on response headers (#1301)

## Fixes
* Fix Container Tagging in Fargate 1.4 (#1286)
* Increase buffer size to avoid edge cases of span dropping (#1297)
* Don't set the service name in the span constructor (#1294)
* Replace `Thread.Sleep` with `Task.Delay` in dogstatsd (#1326, #1344)
* Fix double-parsing not using invariant culture (#1349)
* Fix small sync over async occurrence in DatadogHttpClient (#1348)
* Delete accidentally pushed log file (#1408)

## Build / Test
* Add additional ASP.NET Core tests + fix response code bug (#1269)
* Minor build improvements (#1295, #1352, #1359, #1403)
* Crank importer and pipeline (#1287)
* Add benchmarks for calltarget (#1300)
* Define benchmarks scheduled runs in yaml (#1299, #1359)
* Call a local endpoint in DuplicateTypeProxy test (#1308) 
* Fix components in `LICENSE-3rdparty.csv` file (#1319)
* Enable JetBrains Tools in the Benchmarks projects (#1318)
* Started work on a consolidated build pipeline (#1320, #1335)
* Add Dependabot for keeping dependencies up to date (#1338, #1361, #1387, #1399, #1404)
* Improvements to flaky tests (#1271, #1331, #1360, #1400)
* Add further test resiliency against assembly loading issues (#1337)
* Additional testing for TagsList behaviour (#1311)
* Fix native build to allow specifying configuration (#1309, #1355, #1356, #1362)
* Add benchmark for Serilog log injection (#1351)
* Fix Datadog.Trace.Tests.DogStatsDTests.Send_metrics_when_enabled (#1358)
* Don't run Unit test or runner pipelines on all branch pushes (#1354)
* Add additional test for ContainerID parsing (#1405)
* Fixes the CMake version 3.19.8 in CMakeLists (#1407)

[Changes since 1.25.0](https://github.com/DataDog/dd-trace-dotnet/compare/v1.25.0...v1.26.0)

## [Release 1.25.0](https://github.com/DataDog/dd-trace-dotnet/releases/tag/v1.25.0)

## Changes
 * Runtime metrics are publicly available. They can be enabled by setting the `DD_RUNTIME_METRICS_ENABLED` environment variable to `1`. For more information: https://docs.datadoghq.com/tracing/runtime_metrics/dotnet/
 * Changes in the trace buffering logic (#1151) :
   * Traces are now serialized as soon as possible, instead of every second. This reduces the lifetime of Span objects, which in turn should decrease the number of gen 1/2 garbage collections
   * Whenever adding a trace would cause the buffer to overflow, the contents are immediately flushed. This should reduce the number of dropped traces for customers with a very large amount of spans
 * Optimizations in the native profiler (#1224, #1217, #1215)
 * Duck-typing: rename typing cast methods to better reflect the intent (#1220), and add a `DuckIgnore` attribute (#1257)
 * Disable log rate limit when debug logging is enabled (#1239)
 * CallTarget instrumentation:
    * Add support for Redis (#1230)
    * Add support for GraphQL (#1241)
    * Add support for MongoDB (#1214)
    * Add support for ASP.NET MVC and WebAPI (#1208)
    * Add support for CurlHandler (#1252)
    * Add support for Elasticsearch (#1248)
    * Add support for RabbitMQ (#1186)
    * Add support for WCF (#1272)
    * Refactor HttpMessageHandler-based instrumentations (#1258) and enable them by default (#1277)
    * Add fast-path for integrations with 7 or 8 parameters (#1261)
    * Enable inlining by default (#1276)
    * Change log severity (#1278)

 * Various changes to CI integration (#1242, #1247, #1251, #1244)

## Fixes
 * Fix some log messages (#1240)
 * Status was incorrectly reported for NUnit tests with no assertions (#1235)
 * Strengthen type check in the method resolution (#1225) and ducktyping (#1291). This should fix some `BadImageFormatException` errors when loading assemblies into different load contexts 
 * Remove sync-over-async when communicating to the agent through named pipes in AAS (#1218)
 * Calltarget:
    * Don't call `FindMemberRef` when the signature is empty (#1259)
    * Remove useless instruction in the emitted IL (#1267)
    * Properly return a faulted task when an exception is thrown in an instrumented async method (#1270)

## Build / Test
 * Update Moq to version 4.16.0 and Xunit to version 2.4.1 (#1227, #1231)
 * Update .NET SDK version to 5.0.103 (#1237)
 * Update log4net to 2.0.12 (#1243)
 * Fix Xunit serialization in tests (#1236)
 * Update the automatic logs injection sample apps (#1195)
 * Add a Service Fabric sample app (#1190)
 * Improve ASP.NET integration tests (#1246)
 * Fix solution load deadlock for Rider on non-Windows OS (#1256)
 * Fix build errors in CallTargetNativeTest (#1254)
 * Update 3rd party license file (#1260)
 * Enable WCF integration tests (#1273)
 * Fix flaky tests (#1262, #1263, #1264, #1265, #1266)

Changes since 1.24.0: [All commits](https://github.com/DataDog/dd-trace-dotnet/compare/v1.24.0...v1.25.0) | [Full diff](https://github.com/DataDog/dd-trace-dotnet/compare/v1.24.0..v1.25.0)

---

### Release notes for releases before 1.25.0 can be found in the [releases page](https://github.com/DataDog/dd-trace-dotnet/releases) on GitHub.
