// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include <cctype>
#include <functional>
#include <initializer_list>
#include <memory>
#include <optional>
#include <string>
#include <utility>
#include <vector>

#include "Configuration.h"
#include "EnvironmentVariables.h"
#include "IHeapSnapshotManager.h"
#include "OpSysTools.h"

#include "shared/src/native-src/string.h"
#include "shared/src/native-src/util.h"

using namespace std::literals::chrono_literals;
using EV = EnvironmentVariables;

extern void unsetenv(const shared::WSTRING& name);
extern void setenv(const shared::WSTRING& name, const shared::WSTRING& value);

#ifdef LINUX
static constexpr bool IsLinux = true;
#else
static constexpr bool IsLinux = false;
#endif

#ifdef ARM64
static constexpr bool IsArm64 = true;
#else
static constexpr bool IsArm64 = false;
#endif

namespace {
// Sets (or only unsets) an environment variable for the lifetime of the object, then restores its previous state.
// The restoration also happens when an ASSERT_* returns early from the test body.
class ScopedEnvVar
{
public:
    explicit ScopedEnvVar(const shared::WSTRING& name) :
        _name{name}
    {
        if (shared::EnvironmentExist(_name))
        {
            _previousValue = shared::GetEnvironmentValue(_name);
        }
        unsetenv(_name);
    }

    ScopedEnvVar(const shared::WSTRING& name, const shared::WSTRING& value) :
        ScopedEnvVar(name)
    {
        setenv(_name, value);
    }

    ~ScopedEnvVar()
    {
        if (_previousValue.has_value())
        {
            setenv(_name, *_previousValue);
        }
        else
        {
            unsetenv(_name);
        }
    }

    ScopedEnvVar(const ScopedEnvVar&) = delete;
    ScopedEnvVar& operator=(const ScopedEnvVar&) = delete;

private:
    shared::WSTRING _name;
    std::optional<shared::WSTRING> _previousValue;
};

class ConfigurationTest : public testing::Test
{
protected:
    ConfigurationTest()
    {
        // Clear every configuration env var (and SSI helpers) so inherited DD_* from the
        // process cannot change defaults. ScopedEnvVar restores the caller's values on teardown.
        for (auto const* variable : {
                 &EV::ProfilerEnabled,
                 &EV::DebugLogEnabled,
                 &EV::LogPath,
                 &EV::LogDirectory,
                 &EV::DeprecatedLogDirectory,
                 &EV::OperationalMetricsEnabled,
                 &EV::Version,
                 &EV::ServiceName,
                 &EV::Environment,
                 &EV::Site,
                 &EV::UploadInterval,
                 &EV::AgentUrl,
                 &EV::AgentHost,
                 &EV::AgentPort,
                 &EV::NamedPipeName,
                 &EV::ApiKey,
                 &EV::Hostname,
                 &EV::Tags,
                 &EV::GitRepositoryUrl,
                 &EV::GitCommitSha,
                 &EV::NativeFramesEnabled,
                 &EV::CpuProfilingEnabled,
                 &EV::WallTimeProfilingEnabled,
                 &EV::ExceptionProfilingEnabled,
                 &EV::AllocationProfilingEnabled,
                 &EV::DeprecatedContentionProfilingEnabled,
                 &EV::LockContentionProfilingEnabled,
                 &EV::GCProfilingEnabled,
                 &EV::HeapProfilingEnabled,
                 &EV::HeapHandleLimit,
                 &EV::ExceptionSampleLimit,
                 &EV::AllocationSampleLimit,
                 &EV::ContentionSampleLimit,
                 &EV::ContentionDurationThreshold,
                 &EV::CpuWallTimeSamplingRate,
                 &EV::WalltimeThreadsThreshold,
                 &EV::CpuTimeThreadsThreshold,
                 &EV::CodeHotspotsThreadsThreshold,
                 &EV::TimestampsAsLabelEnabled,
                 &EV::ProfilesOutputDir,
                 &EV::DevelopmentConfiguration,
                 &EV::Agentless,
                 &EV::CoreMinimumOverride,
                 &EV::AllocationRecorderEnabled,
                 &EV::DebugInfoEnabled,
                 &EV::GcLifecycleEventsSkipProcessing,
                 &EV::GcThreadsCpuTimeInternalEnabled,
                 &EV::GcThreadsCpuTimeEnabled,
                 &EV::InternalMetricsEnabled,
                 &EV::ThreadLifetimeInternalEnabled,
                 &EV::ThreadLifetimeEnabled,
                 &EV::SystemCallsShieldEnabled,
                 &EV::EtwEnabled,
                 &EV::ManagedActivationEnabled,
                 &EV::SsiDeployed,
                 &EV::EtwLoggingEnabled,
                 &EV::EtwReplayEndpoint,
                 &EV::CpuProfilerType,
                 &EV::CpuProfilingInterval,
                 &EV::SsiLongLivedThreshold,
                 &EV::HttpProfilingInternalEnabled,
                 &EV::HttpProfilingEnabled,
                 &EV::HttpRequestDurationThreshold,
                 &EV::HeapSnapshotEnabled,
                 &EV::HeapSnapshotInterval,
                 &EV::HeapSnapshotCheckInterval,
                 &EV::HeapSnapshotMemoryPressureThreshold,
                 &EV::HeapSnapshotSkipTraversal,
                 &EV::HeapSnapshotReferenceTreeFormat,
                 &EV::MemoryFootprintEnabled,
                 &EV::EnableProfilerArchitectureArm64,
                 &EV::ForceHttpSampling,
                 &EV::TestHeapSnapshotInterval,
                 &EV::LibrariesInfoCacheStartTimeout,
                 &EV::WatcherStartTimeout,
                 &EV::CIVisibilityEnabled,
                 &EV::InternalCIVisibilitySpanId,
                 &EV::WaitHandleProfilingEnabled,
                 &EV::UseManagedCodeCache,
                 &_injectForce,
                 &_telemetryForwarderPath})
        {
            _isolatedVariables.push_back(std::make_unique<ScopedEnvVar>(*variable));
        }
    }

private:
    inline static const shared::WSTRING _injectForce = WStr("DD_INJECT_FORCE");
    inline static const shared::WSTRING _telemetryForwarderPath = WStr("DD_TELEMETRY_FORWARDER_PATH");

    std::vector<std::unique_ptr<ScopedEnvVar>> _isolatedVariables;
};

// ---------------------------------------------------------------------------------------------------------------------
// Table-driven cases: the environment to set up, and the check done on the resulting Configuration.
// ---------------------------------------------------------------------------------------------------------------------

struct EnvSetting
{
    const shared::WSTRING* name;
    std::optional<shared::WSTRING> value; // std::nullopt means: make sure the variable is not set
};

using ConfigurationCheck = std::function<void(const Configuration&)>;

struct ConfigurationCase
{
    std::string name;
    std::vector<EnvSetting> environment;
    ConfigurationCheck check;
};

// Prints the name of the case instead of the bytes of the object when a test fails
static void PrintTo(const ConfigurationCase& configurationCase, std::ostream* os)
{
    *os << configurationCase.name;
}

static EnvSetting Set(const shared::WSTRING& name, shared::WSTRING value)
{
    return {&name, std::move(value)};
}

static EnvSetting Unset(const shared::WSTRING& name)
{
    return {&name, std::nullopt};
}

// The configuration value (returned by the getter) must be equal to the expected one
template <typename Getter, typename Expected>
static ConfigurationCheck Expect(Getter getter, Expected expected)
{
    return [getter, expected](const Configuration& configuration) {
        ASSERT_THAT(std::invoke(getter, configuration), ::testing::Eq(expected));
    };
}

// The configuration value (returned by the getter) must match the given matcher
template <typename Getter, typename Matcher>
static ConfigurationCheck ExpectThat(Getter getter, Matcher matcher)
{
    return [getter, matcher](const Configuration& configuration) {
        ASSERT_THAT(std::invoke(getter, configuration), matcher);
    };
}

// Builds a test name with only characters allowed by gtest: "DD_VALUE" -> "Value", "-1" -> "Minus1", "" -> "Empty"
static std::string ToTestNamePart(const char* value)
{
    if (value == nullptr)
    {
        return "Unset";
    }

    if (*value == '\0')
    {
        return "Empty";
    }

    std::string result;
    for (const char* c = value; *c != '\0'; ++c)
    {
        if (*c == '-')
        {
            result += "Minus";
        }
        else if (*c == '.')
        {
            result += "Point";
        }
        else
        {
            result += std::isalnum(static_cast<unsigned char>(*c)) ? *c : '_';
        }
    }
    return result;
}

// One case per row: the variable is set to the row's value (nullptr = not set) and the getter must return the expected value
template <typename Expected, typename Getter>
static void AddValueCases(
    std::vector<ConfigurationCase>& cases,
    const std::string& setting,
    const shared::WSTRING& variable,
    Getter getter,
    std::initializer_list<std::pair<const char*, Expected>> rows)
{
    for (auto const& [value, expected] : rows)
    {
        auto environment = (value == nullptr) ? Unset(variable) : Set(variable, shared::ToWSTRING(std::string(value)));
        cases.push_back({setting + "_" + ToTestNamePart(value), {environment}, Expect(getter, expected)});
    }
}

static std::string CaseName(const testing::TestParamInfo<ConfigurationCase>& info)
{
    return info.param.name;
}

class ConfigurationCaseTest : public ConfigurationTest, public testing::WithParamInterface<ConfigurationCase>
{
protected:
    void ApplyEnvironmentAndCheck()
    {
        std::vector<std::unique_ptr<ScopedEnvVar>> variables;
        for (auto const& setting : GetParam().environment)
        {
            if (setting.value.has_value())
            {
                variables.push_back(std::make_unique<ScopedEnvVar>(*setting.name, *setting.value));
            }
            else
            {
                variables.push_back(std::make_unique<ScopedEnvVar>(*setting.name));
            }
        }

        auto configuration = Configuration{};
        GetParam().check(configuration);
    }
};
} // namespace

// ---------------------------------------------------------------------------------------------------------------------
// Boolean settings: not set -> default, "1" -> enabled value, "0" -> false.
// ---------------------------------------------------------------------------------------------------------------------

namespace {
struct BoolSetting
{
    const char* name;
    const shared::WSTRING& variable;
    bool (Configuration::*getter)() const;
    bool defaultValue;
    bool enabledValue;
    // when not null, 'variable' takes over this internal variable
    const shared::WSTRING* internalVariable;
};
} // namespace

// clang-format off
static const BoolSetting BoolSettings[] = {
    {"DebugLog",                     EV::DebugLogEnabled,                &Configuration::IsDebugLogEnabled,                false,   true,    nullptr},
    {"NativeFrames",                 EV::NativeFramesEnabled,            &Configuration::IsNativeFramesEnabled,            false,   true,    nullptr},
    {"OperationalMetrics",           EV::OperationalMetricsEnabled,      &Configuration::IsOperationalMetricsEnabled,      false,   true,    nullptr},
    {"ExceptionProfiling",           EV::ExceptionProfilingEnabled,      &Configuration::IsExceptionProfilingEnabled,      true,    true,    nullptr},
    {"ContentionProfiling",          EV::LockContentionProfilingEnabled, &Configuration::IsContentionProfilingEnabled,     true,    true,    nullptr},
    {"CpuProfiling",                 EV::CpuProfilingEnabled,            &Configuration::IsCpuProfilingEnabled,            true,    true,    nullptr},
    {"AllocationProfiling",          EV::AllocationProfilingEnabled,     &Configuration::IsAllocationProfilingEnabled,     false,   true,    nullptr},
    {"TimestampAsLabel",             EV::TimestampsAsLabelEnabled,       &Configuration::IsTimestampsAsLabelEnabled,       true,    true,    nullptr},
    {"GarbageCollectionProfiling",   EV::GCProfilingEnabled,             &Configuration::IsGarbageCollectionProfilingEnabled, true, true,    nullptr},
    {"GcLifecycleEventsSkipped",     EV::GcLifecycleEventsSkipProcessing, &Configuration::IsGcLifecycleEventsProcessingSkipped, false, true, nullptr},
    {"HeapProfiling",                EV::HeapProfilingEnabled,           &Configuration::IsHeapProfilingEnabled,           false,   true,    nullptr},
    {"DebugInfo",                    EV::DebugInfoEnabled,               &Configuration::IsDebugInfoEnabled,               false,   true,    nullptr},
    {"GcThreadsCpuTime",             EV::GcThreadsCpuTimeEnabled,        &Configuration::IsGcThreadsCpuTimeEnabled,        true,    true,    &EV::GcThreadsCpuTimeInternalEnabled},
    {"ThreadLifetime",               EV::ThreadLifetimeEnabled,          &Configuration::IsThreadLifetimeEnabled,          true,    true,    &EV::ThreadLifetimeInternalEnabled},
    {"SystemCallsShield",            EV::SystemCallsShieldEnabled,       &Configuration::IsSystemCallsShieldEnabled,       IsLinux, IsLinux, nullptr}, // disabled on the other platforms, even when asked
    {"CIVisibility",                 EV::CIVisibilityEnabled,            &Configuration::IsCIVisibilityEnabled,            false,   true,    nullptr},
    {"Etw",                          EV::EtwEnabled,                     &Configuration::IsEtwEnabled,                     !IsLinux, !IsLinux, nullptr},
    {"EtwLogging",                   EV::EtwLoggingEnabled,              &Configuration::IsEtwLoggingEnabled,              false,   !IsLinux, nullptr},
    {"HttpProfiling",                EV::HttpProfilingEnabled,           &Configuration::IsHttpProfilingEnabled,           false,   true,    &EV::HttpProfilingInternalEnabled},
    {"ForceHttpSampling",            EV::ForceHttpSampling,              &Configuration::ForceHttpSampling,                false,   true,    nullptr},
    {"WaitHandleProfiling",          EV::WaitHandleProfilingEnabled,     &Configuration::IsWaitHandleProfilingEnabled,     false,   true,    nullptr},
    {"HeapSnapshot",                 EV::HeapSnapshotEnabled,            &Configuration::IsHeapSnapshotEnabled,            false,   true,    nullptr},
    {"HeapSnapshotSkipTraversal",    EV::HeapSnapshotSkipTraversal,      &Configuration::IsHeapSnapshotSkipTraversal,      false,   true,    nullptr},
    {"MemoryFootprint",              EV::MemoryFootprintEnabled,         &Configuration::IsMemoryFootprintEnabled,         false,   true,    nullptr},
    {"UseManagedCodeCache",          EV::UseManagedCodeCache,            &Configuration::UseManagedCodeCache,              IsArm64, true,    nullptr},
};
// clang-format on

static std::vector<ConfigurationCase> BoolCases()
{
    std::vector<ConfigurationCase> cases;

    for (auto const& setting : BoolSettings)
    {
        AddValueCases<bool>(cases, setting.name, setting.variable, setting.getter, {{nullptr, setting.defaultValue}, {"1", setting.enabledValue}, {"0", false}});

        if (setting.internalVariable != nullptr)
        {
            // the public variable takes over the internal one, which is used only when the public one is not set
            auto const name = std::string(setting.name);
            cases.push_back({name + "_EnabledTakesOverInternal", {Set(setting.variable, WStr("1")), Set(*setting.internalVariable, WStr("0"))}, Expect(setting.getter, true)});
            cases.push_back({name + "_DisabledTakesOverInternal", {Set(setting.variable, WStr("0")), Set(*setting.internalVariable, WStr("1"))}, Expect(setting.getter, false)});
            // Exercise both values: for settings whose default is true, "0" is the non-vacuous check
            cases.push_back({name + "_InternalEnabledWhenPublicUnset", {Unset(setting.variable), Set(*setting.internalVariable, WStr("1"))}, Expect(setting.getter, true)});
            cases.push_back({name + "_InternalDisabledWhenPublicUnset", {Unset(setting.variable), Set(*setting.internalVariable, WStr("0"))}, Expect(setting.getter, false)});
        }
    }

    // an empty value is not a valid boolean: the default value is used
    AddValueCases<bool>(cases, "DebugLog", EV::DebugLogEnabled, &Configuration::IsDebugLogEnabled, {{"", false}});
    AddValueCases<bool>(cases, "NativeFrames", EV::NativeFramesEnabled, &Configuration::IsNativeFramesEnabled, {{"", false}});
    AddValueCases<bool>(cases, "OperationalMetrics", EV::OperationalMetricsEnabled, &Configuration::IsOperationalMetricsEnabled, {{"", false}});
    AddValueCases<bool>(cases, "UseManagedCodeCache", EV::UseManagedCodeCache, &Configuration::UseManagedCodeCache, {{"", IsArm64}});

    // debug logs are enabled by default in development mode
    cases.push_back({"DebugLog_UnsetInDevelopmentMode", {Unset(EV::DebugLogEnabled), Set(EV::DevelopmentConfiguration, WStr("1"))}, Expect(&Configuration::IsDebugLogEnabled, true)});

    // deprecated variable name for the contention profiling, overridden by the new one
    cases.push_back({"DeprecatedContentionProfiling_One", {Unset(EV::LockContentionProfilingEnabled), Set(EV::DeprecatedContentionProfilingEnabled, WStr("1"))}, Expect(&Configuration::IsContentionProfilingEnabled, true)});
    cases.push_back({"DeprecatedContentionProfiling_Zero", {Unset(EV::LockContentionProfilingEnabled), Set(EV::DeprecatedContentionProfilingEnabled, WStr("0"))}, Expect(&Configuration::IsContentionProfilingEnabled, false)});
    cases.push_back({"ContentionProfiling_ZeroOverridesDeprecatedOne", {Set(EV::LockContentionProfilingEnabled, WStr("0")), Set(EV::DeprecatedContentionProfilingEnabled, WStr("1"))}, Expect(&Configuration::IsContentionProfilingEnabled, false)});
    cases.push_back({"ContentionProfiling_OneOverridesDeprecatedZero", {Set(EV::LockContentionProfilingEnabled, WStr("1")), Set(EV::DeprecatedContentionProfilingEnabled, WStr("0"))}, Expect(&Configuration::IsContentionProfilingEnabled, true)});

    return cases;
}

class ConfigurationBoolSettingTest : public ConfigurationCaseTest
{
};

TEST_P(ConfigurationBoolSettingTest, ReturnsExpectedValue)
{
    ApplyEnvironmentAndCheck();
}

INSTANTIATE_TEST_SUITE_P(Settings, ConfigurationBoolSettingTest, testing::ValuesIn(BoolCases()), CaseName);

// ---------------------------------------------------------------------------------------------------------------------
// Numeric settings (limits, thresholds, ids, flags).
// ---------------------------------------------------------------------------------------------------------------------

static std::vector<ConfigurationCase> NumericCases()
{
    std::vector<ConfigurationCase> cases;

    AddValueCases<int32_t>(cases, "AgentPort", EV::AgentPort, &Configuration::GetAgentPort, {{nullptr, 8126}, {"4242", 4242}});
    AddValueCases<double>(cases, "MinimumCores", EV::CoreMinimumOverride, &Configuration::MinimumCores, {{nullptr, 1.0}, {"invalid", 1.0}, {"0.5", 0.5}});

    AddValueCases<int32_t>(cases, "ContentionSampleLimit", EV::ContentionSampleLimit, &Configuration::ContentionSampleLimit, {{"123", 123}});
    AddValueCases<int32_t>(cases, "ContentionDurationThreshold", EV::ContentionDurationThreshold, &Configuration::ContentionDurationThreshold, {{"123", 123}});
    AddValueCases<int32_t>(cases, "AllocationSampleLimit", EV::AllocationSampleLimit, &Configuration::AllocationSampleLimit, {{"123", 123}});

    // too small and too large values are clamped
    AddValueCases<int32_t>(cases, "WalltimeThreadsThreshold", EV::WalltimeThreadsThreshold, &Configuration::WalltimeThreadsThreshold, {{nullptr, 5}, {"1", 5}, {"5000", 64}, {"16", 16}});
    AddValueCases<int32_t>(cases, "CpuThreadsThreshold", EV::CpuTimeThreadsThreshold, &Configuration::CpuThreadsThreshold, {{nullptr, 64}, {"1", 5}, {"5000", 128}, {"16", 16}});
    AddValueCases<uint32_t>(cases, "HeapHandleLimit", EV::HeapHandleLimit, &Configuration::GetHeapHandleLimit, {{nullptr, 4096}, {"1", 1024}, {"100000", 16000}, {"8000", 8000}});

    // any combination of the 3 bits (binary, json, benchmark diagnostics), binary being the fallback
    AddValueCases<uint32_t>(
        cases, "ReferenceTreeFormat", EV::HeapSnapshotReferenceTreeFormat, &Configuration::GetReferenceTreeFormat,
        {{nullptr, ReferenceTreeFormat_Binary},
         {"", ReferenceTreeFormat_Binary},
         {"0", ReferenceTreeFormat_Binary},
         {"1", ReferenceTreeFormat_Binary},
         {"2", ReferenceTreeFormat_Json},
         {"3", ReferenceTreeFormat_Binary | ReferenceTreeFormat_Json},
         {"4", ReferenceTreeFormat_Binary},
         {"5", ReferenceTreeFormat_Binary | ReferenceTreeFormat_BenchmarkDiagnostics},
         {"255", ReferenceTreeFormat_Binary}});

    // the span id is read only when CI Visibility is enabled
    cases.push_back({"CIVisibilitySpanId_Unset", {Unset(EV::CIVisibilityEnabled), Unset(EV::InternalCIVisibilitySpanId)}, Expect(&Configuration::GetCIVisibilitySpanId, 0ull)});
    cases.push_back({"CIVisibilitySpanId_Set", {Set(EV::CIVisibilityEnabled, WStr("1")), Set(EV::InternalCIVisibilitySpanId, WStr("12345678909"))}, Expect(&Configuration::GetCIVisibilitySpanId, 12345678909ull)});
    cases.push_back({"CIVisibilitySpanId_Zero", {Set(EV::CIVisibilityEnabled, WStr("1")), Set(EV::InternalCIVisibilitySpanId, WStr("0"))}, Expect(&Configuration::GetCIVisibilitySpanId, 0ull)});

    return cases;
}

class ConfigurationNumericSettingTest : public ConfigurationCaseTest
{
};

TEST_P(ConfigurationNumericSettingTest, ReturnsExpectedValue)
{
    ApplyEnvironmentAndCheck();
}

INSTANTIATE_TEST_SUITE_P(Settings, ConfigurationNumericSettingTest, testing::ValuesIn(NumericCases()), CaseName);

// ---------------------------------------------------------------------------------------------------------------------
// Duration settings.
// ---------------------------------------------------------------------------------------------------------------------

// Mirrors Configuration::DefaultLibrariesInfoCacheStartTimeout and Configuration::DefaultWatcherStartTimeout, which are private
#if defined(DD_SANITIZERS)
static constexpr auto ExpectedDefaultLibrariesInfoCacheStartTimeout = 10s;
static constexpr auto ExpectedDefaultWatcherStartTimeout = 10s;
#else
static constexpr auto ExpectedDefaultLibrariesInfoCacheStartTimeout = 2s;
static constexpr auto ExpectedDefaultWatcherStartTimeout = 2s;
#endif

static std::vector<ConfigurationCase> DurationCases()
{
    std::vector<ConfigurationCase> cases;
    using Seconds = std::chrono::seconds;
    using Milliseconds = std::chrono::milliseconds;
    using Nanoseconds = std::chrono::nanoseconds;

    // the upload interval depends on the development mode
    cases.push_back({"UploadInterval_UnsetInDevelopmentMode", {Unset(EV::UploadInterval), Set(EV::DevelopmentConfiguration, WStr("1"))}, Expect(&Configuration::GetUploadInterval, 20s)});
    cases.push_back({"UploadInterval_UnsetInNonDevelopmentMode", {Unset(EV::UploadInterval), Set(EV::DevelopmentConfiguration, WStr("0"))}, Expect(&Configuration::GetUploadInterval, 60s)});
    AddValueCases<Seconds>(cases, "UploadInterval", EV::UploadInterval, &Configuration::GetUploadInterval, {{"200", 200s}});

    // the sampling rates (in milliseconds) have a minimum value
    AddValueCases<Nanoseconds>(cases, "CpuWallTimeSamplingRate", EV::CpuWallTimeSamplingRate, &Configuration::CpuWallTimeSamplingRate, {{nullptr, 9ms}, {"123", 123ms}, {"1", 5ms}});
    AddValueCases<Milliseconds>(cases, "CpuProfilingInterval", EV::CpuProfilingInterval, &Configuration::GetCpuProfilingInterval, {{"", 9ms}, {"42", 42ms}, {"1", 9ms}});

    // not parsable and negative values are replaced by the default one
    AddValueCases<Milliseconds>(cases, "SsiLongLivedThreshold", EV::SsiLongLivedThreshold, &Configuration::GetSsiLongLivedThreshold, {{nullptr, 30'000ms}, {"not_an_int", 30'000ms}, {"42001", 42'001ms}, {"0", 0ms}, {"-1", 30'000ms}});
    AddValueCases<Milliseconds>(cases, "HttpRequestDurationThreshold", EV::HttpRequestDurationThreshold, &Configuration::GetHttpRequestDurationThreshold, {{nullptr, 50ms}, {"not_an_int", 50ms}, {"456", 456ms}, {"0", 0ms}, {"-1", 50ms}});

    // Deliberately not one of the defaults (4200), so the test fails if the env var is ignored
    AddValueCases<Milliseconds>(
        cases, "LibrariesInfoCacheStartTimeout", EV::LibrariesInfoCacheStartTimeout, &Configuration::GetLibrariesInfoCacheStartTimeout,
        {{nullptr, ExpectedDefaultLibrariesInfoCacheStartTimeout},
         {"4200", 4200ms},
         {"not_an_int", ExpectedDefaultLibrariesInfoCacheStartTimeout},
         {"0", ExpectedDefaultLibrariesInfoCacheStartTimeout},
         {"-5000", ExpectedDefaultLibrariesInfoCacheStartTimeout}});

    // 0 is meaningful for this timeout: it means "do not wait for the watcher thread", so it must be honored
    // rather than replaced by the default (see Configuration::ExtractWatcherStartTimeout).
    AddValueCases<Milliseconds>(
        cases, "WatcherStartTimeout", EV::WatcherStartTimeout, &Configuration::GetWatcherStartTimeout,
        {{nullptr, ExpectedDefaultWatcherStartTimeout},
         {"4200", 4200ms},
         {"not_an_int", ExpectedDefaultWatcherStartTimeout},
         {"0", 0ms},
         {"-5000", ExpectedDefaultWatcherStartTimeout}});

    return cases;
}

class ConfigurationDurationSettingTest : public ConfigurationCaseTest
{
};

TEST_P(ConfigurationDurationSettingTest, ReturnsExpectedValue)
{
    ApplyEnvironmentAndCheck();
}

INSTANTIATE_TEST_SUITE_P(Settings, ConfigurationDurationSettingTest, testing::ValuesIn(DurationCases()), CaseName);

// ---------------------------------------------------------------------------------------------------------------------
// String, path and tags settings.
// ---------------------------------------------------------------------------------------------------------------------

static std::vector<ConfigurationCase> StringCases()
{
    std::vector<ConfigurationCase> cases;
    auto const expectedDirectory = fs::path(std::string("MyFolder/WhereIWantIt/ToBe"));
    auto const directoryValue = shared::ToWSTRING(expectedDirectory.string());
    auto const defaultLogDirectory =
#ifdef _WINDOWS
        fs::path(std::string("C:\\ProgramData\\Datadog .NET Tracer\\logs"));
#else
        fs::path(std::string("/var/log/datadog/dotnet"));
#endif

    cases.push_back({"LogDirectory_Unset", {Unset(EV::LogDirectory)}, Expect(&Configuration::GetLogDirectory, defaultLogDirectory)});
    cases.push_back({"LogDirectory_Set", {Set(EV::LogDirectory, directoryValue)}, Expect(&Configuration::GetLogDirectory, expectedDirectory)});
    cases.push_back({"ProfilesOutputDirectory_Unset", {Unset(EV::ProfilesOutputDir)}, Expect(&Configuration::GetProfilesOutputDirectory, fs::path())});
    cases.push_back({"ProfilesOutputDirectory_Set", {Set(EV::ProfilesOutputDir, directoryValue)}, Expect(&Configuration::GetProfilesOutputDirectory, expectedDirectory)});

    // the site depends on the development mode
    cases.push_back({"Site_UnsetInDevelopmentMode", {Unset(EV::Site), Set(EV::DevelopmentConfiguration, WStr("1"))}, Expect(&Configuration::GetSite, "datad0g.com")});
    cases.push_back({"Site_UnsetInNonDevelopmentMode", {Unset(EV::Site), Set(EV::DevelopmentConfiguration, WStr("0"))}, Expect(&Configuration::GetSite, "datadoghq.com")});

    AddValueCases<const char*>(cases, "Site", EV::Site, &Configuration::GetSite, {{"MySite", "MySite"}});
    AddValueCases<const char*>(cases, "Version", EV::Version, &Configuration::GetVersion, {{nullptr, "Unspecified-Version"}, {"MyVersion", "MyVersion"}});
    AddValueCases<const char*>(cases, "Environment", EV::Environment, &Configuration::GetEnvironment, {{nullptr, "Unspecified-Environment"}, {"MyEnv", "MyEnv"}});
    AddValueCases<const char*>(cases, "AgentUrl", EV::AgentUrl, &Configuration::GetAgentUrl, {{nullptr, ""}, {"MyAgentUrl", "MyAgentUrl"}});
    AddValueCases<const char*>(cases, "AgentHost", EV::AgentHost, &Configuration::GetAgentHost, {{nullptr, "localhost"}, {"MyAgenthost", "MyAgenthost"}});
    AddValueCases<const char*>(cases, "ApiKey", EV::ApiKey, &Configuration::GetApiKey, {{nullptr, ""}, {"4242XXX", "4242XXX"}});
    AddValueCases<const char*>(cases, "Hostname", EV::Hostname, &Configuration::GetHostname, {{"Myhost", "Myhost"}});
    AddValueCases<const char*>(cases, "ServiceName", EV::ServiceName, &Configuration::GetServiceName, {{"MyApplication", "MyApplication"}});

    // the default values are computed from the running process
    cases.push_back({"Hostname_Unset", {Unset(EV::Hostname)}, [](const Configuration& configuration) { ASSERT_EQ(OpSysTools::GetHostname(), configuration.GetHostname()); }});
    cases.push_back({"ServiceName_Unset", {Unset(EV::ServiceName)}, [](const Configuration& configuration) { ASSERT_EQ(OpSysTools::GetProcessName(), configuration.GetServiceName()); }});

    AddValueCases<const char*>(cases, "NamedPipeName", EV::NamedPipeName, &Configuration::GetNamedPipeName, {{nullptr, ""}, {R"(\\.\mypipe\comeon)", R"(\\.\mypipe\comeon)"}});

    // Windows named pipe paths are not supported on Linux
    if (!IsLinux)
    {
        AddValueCases<const char*>(cases, "EtwReplayEndpoint", EV::EtwReplayEndpoint, &Configuration::GetEtwReplayEndpoint, {{R"(\\.\pipe\DD_ETW_FOR_TEST)", R"(\\.\pipe\DD_ETW_FOR_TEST)"}});
    }
    AddValueCases<const char*>(cases, "EtwReplayEndpoint", EV::EtwReplayEndpoint, &Configuration::GetEtwReplayEndpoint, {{nullptr, ""}});

    cases.push_back({"GitMetadata_Unset", {Unset(EV::GitRepositoryUrl), Unset(EV::GitCommitSha)}, [](const Configuration& configuration) {
                         ASSERT_THAT(configuration.GetGitRepositoryUrl(), "");
                         ASSERT_THAT(configuration.GetGitCommitSha(), "");
                     }});
    cases.push_back({"GitMetadata_Set", {Set(EV::GitRepositoryUrl, WStr("http://dotnet")), Set(EV::GitCommitSha, WStr("42"))}, [](const Configuration& configuration) {
                         ASSERT_THAT(configuration.GetGitRepositoryUrl(), "http://dotnet");
                         ASSERT_THAT(configuration.GetGitCommitSha(), "42");
                     }});

    cases.push_back({"UserTags_Unset", {Unset(EV::Tags)}, ExpectThat(&Configuration::GetUserTags, ::testing::IsEmpty())});
    cases.push_back({"UserTags_Set", {Set(EV::Tags, WStr("foo:bar,lab1:val1"))}, ExpectThat(&Configuration::GetUserTags, ::testing::ContainerEq(tags{{"foo", "bar"}, {"lab1", "val1"}}))});
    cases.push_back({"UserTags_SetWithIncompleteTag", {Set(EV::Tags, WStr("foo:bar,foobar:barbar,lab1:"))}, ExpectThat(&Configuration::GetUserTags, ::testing::ContainerEq(tags{{"foo", "bar"}, {"foobar", "barbar"}, {"lab1", ""}}))});

    return cases;
}

class ConfigurationStringSettingTest : public ConfigurationCaseTest
{
};

TEST_P(ConfigurationStringSettingTest, ReturnsExpectedValue)
{
    ApplyEnvironmentAndCheck();
}

INSTANTIATE_TEST_SUITE_P(Settings, ConfigurationStringSettingTest, testing::ValuesIn(StringCases()), CaseName);

// ---------------------------------------------------------------------------------------------------------------------
// Single Step Instrumentation and enablement status: several variables with precedence rules, kept as explicit tests.
// ---------------------------------------------------------------------------------------------------------------------

TEST_F(ConfigurationTest, CheckSsiNotDeployedByDefault)
{
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::Manual);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfEnvVarConstainsProfiler)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("tracer,profiler"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfEnvVarDoesNotContainProfiler)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("tracer"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfEnvVarIsEmpty)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr(""));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfProfilerEnabledVarIsSetToTrue)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("profiler,tracer"));
    ScopedEnvVar ar2(EV::ProfilerEnabled, WStr("1"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfProfilerEnabledVarIsEmpty)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("profiler,tracer"));
    ScopedEnvVar ar2(EV::ProfilerEnabled, WStr(""));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

TEST_F(ConfigurationTest, CheckSsiIsDeployedIfProfilerEnabledVarIsSetToFalse)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("profiler,tracer"));
    ScopedEnvVar ar2(EV::ProfilerEnabled, WStr("0"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetDeploymentMode(), DeploymentMode::SingleStepInstrumentation);
}

// with Stable Configuration, ALL enablement/SSI decisions are delayed at runtime so by default become disabled
// Use the DD_PROFILING_MANAGED_ACTIVATION_ENABLED kill switch to test per env vars configuration
TEST_F(ConfigurationTest, CheckStandbyIfSsiEnabledAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("tracer,profiler"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckStandbyIfSsiEnabledAndStableConfigurationEnabled)
{
    ScopedEnvVar ar(EV::ManagedActivationEnabled, WStr("1"));
    ScopedEnvVar ar2(EV::SsiDeployed, WStr("tracer,profiler"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckStandbyIfSsiEnvVarDoesNotContainProfilerAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr("tracer"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckStandbyIfSsiEnvVarEmptyAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::SsiDeployed, WStr(""));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckSsiIsActivatedIfProfilerEnvVarConstainsAutoAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("auto"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckProfilerEnablementIfEnvVarIsNotSetAndStableConfigurationByDefault)
{
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckProfilerIsDisabledIfEnvVarIsEmptyAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("  "));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckProfilerEnablementIfEnvVarIsToTrueAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("1 ")); // add a space on purpose to ensure that it's correctly parsed
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckProfilerEnablementIfEnvVarIsNotParsableAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("not_parsable_ "));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

TEST_F(ConfigurationTest, CheckProfilerEnablementIfEnvVarIsToFalseAndStableConfigurationByDefault)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("  0 ")); // add a space on purpose to ensure that it's correctly parsed
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Standby);
}

// use the Stable Configuration kill switch to validate per env vars enablement configuration
class ConfigurationEnablementTest : public ConfigurationTest
{
protected:
    ConfigurationEnablementTest() :
        _killSwitch{EV::ManagedActivationEnabled, WStr("0")}
    {
    }

    // the profiler is not enabled by default on ARM64: the architecture must be explicitly enabled
    void EnableArchitecture()
    {
        if constexpr (IsArm64)
        {
            _architecture.emplace(EV::EnableProfilerArchitectureArm64, WStr("1"));
        }
    }

private:
    ScopedEnvVar _killSwitch;
    std::optional<ScopedEnvVar> _architecture;
};

TEST_F(ConfigurationEnablementTest, CheckNoMoreSupportedSsiActivationModeIfEnvVarConstainsProfiler)
{
    EnableArchitecture();
    ScopedEnvVar ar(EV::SsiDeployed, WStr("profiler"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::NotSet);
}

TEST_F(ConfigurationEnablementTest, CheckSsiIsDisableddIfEnvVarDoesNotContainProfiler)
{
    EnableArchitecture();
    ScopedEnvVar ar(EV::SsiDeployed, WStr("tracer"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::NotSet);
}

TEST_F(ConfigurationEnablementTest, CheckSsiIsDisabledIfEnvVarIsEmpty)
{
    EnableArchitecture();
    ScopedEnvVar ar(EV::SsiDeployed, WStr(""));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::NotSet);
}

TEST_F(ConfigurationEnablementTest, CheckSsiIsActivatedIfProfilerEnvVarConstainsAuto)
{
    EnableArchitecture();
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("auto"));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::Auto);
}

TEST_F(ConfigurationEnablementTest, CheckProfilerEnablementIfEnvVarIsNotSet)
{
    EnableArchitecture();
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::NotSet) << "Env var is not set. Profiler enablement should be the default one.";
}

TEST_F(ConfigurationEnablementTest, CheckProfilerIsDisabledIfEnvVarIsEmpty)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("  "));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::ManuallyDisabled);
}

TEST_F(ConfigurationEnablementTest, CheckProfilerEnablementIfEnvVarIsToTrue)
{
    EnableArchitecture();
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("1 ")); // add a space on purpose to ensure that it's correctly parsed
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::ManuallyEnabled) << "Env var is to 1. Profiler must be enabled.";
}

TEST_F(ConfigurationEnablementTest, CheckProfilerEnablementIfEnvVarIsNotParsable)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("not_parsable_ "));
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::ManuallyDisabled) << "Profiler must disabled is value for DD_PROLIFER_ENABLED cannot be converted to bool.";
}

TEST_F(ConfigurationEnablementTest, CheckProfilerEnablementIfEnvVarIsToFalse)
{
    ScopedEnvVar ar(EV::ProfilerEnabled, WStr("  0 ")); // add a space on purpose to ensure that it's correctly parsed
    auto configuration = Configuration{};
    ASSERT_THAT(configuration.GetEnablementStatus(), EnablementStatus::ManuallyDisabled) << "Env var is to 0. Profiler must be disabled.";
}

// ---------------------------------------------------------------------------------------------------------------------
// CPU profiler type: depends on the platform and on the available slots of the signal queue.
// ---------------------------------------------------------------------------------------------------------------------

// The signal queue is a host-wide resource shared by every process of the same user, so the cases
// checking how the environment variable is parsed pass a headroom large enough to never trigger the
// fallback, whatever state the machine running the tests is in.
static constexpr std::optional<std::uint64_t> PlentyOfSignalQueueSlots = 10 * Configuration::MinimumFreeSignalQueueSlots;

#ifdef _WINDOWS
static constexpr auto DefaultCpuProfilerType = CpuProfilerType::ManualCpuTime;
#else
static constexpr auto DefaultCpuProfilerType = CpuProfilerType::TimerCreate;
#endif
#ifdef LINUX
static constexpr auto TimerCreateRequestedCpuProfilerType = CpuProfilerType::TimerCreate;
#else
static constexpr auto TimerCreateRequestedCpuProfilerType = CpuProfilerType::ManualCpuTime;
#endif

TEST_F(ConfigurationTest, CheckDefaultCpuProfilerType)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr(""));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, PlentyOfSignalQueueSlots), DefaultCpuProfilerType);
}

TEST_F(ConfigurationTest, CheckDefaultCpuProfilerTypeWhenEnvVarNotSet)
{
    ScopedEnvVar ar(EV::CpuProfilerType);
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, PlentyOfSignalQueueSlots), DefaultCpuProfilerType);
}

TEST_F(ConfigurationTest, CheckUnknownCpuProfilerType)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("UnknownCpuProfilerType"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, PlentyOfSignalQueueSlots), DefaultCpuProfilerType);
}

TEST_F(ConfigurationTest, CheckManualCpuProfilerType)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("ManualCpuTime"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, PlentyOfSignalQueueSlots), CpuProfilerType::ManualCpuTime);
}

TEST_F(ConfigurationTest, CheckTimerCreateCpuProfilerType)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, PlentyOfSignalQueueSlots), TimerCreateRequestedCpuProfilerType);
}

#ifdef LINUX
TEST_F(ConfigurationTest, CheckCpuProfilerTypeFallsBackWhenSignalQueueIsTooSmall)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    auto availableSlots = Configuration::MinimumFreeSignalQueueSlots - 1;
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, availableSlots), CpuProfilerType::ManualCpuTime);
}

TEST_F(ConfigurationTest, CheckCpuProfilerTypeFallsBackWhenSignalQueueIsExhausted)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, 0), CpuProfilerType::ManualCpuTime);
}

TEST_F(ConfigurationTest, CheckCpuProfilerTypeIsKeptWhenSignalQueueIsJustLargeEnough)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    auto availableSlots = Configuration::MinimumFreeSignalQueueSlots;
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, availableSlots), CpuProfilerType::TimerCreate);
}

TEST_F(ConfigurationTest, CheckCpuProfilerTypeToManualWhenSignalQueueIsUnknown)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, std::nullopt), CpuProfilerType::ManualCpuTime);
}

// No timer is ever created when CPU profiling is off, so there is nothing to fall back from.
TEST_F(ConfigurationTest, CheckCpuProfilerTypeIsKeptWhenCpuProfilingIsDisabled)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("TimerCreate"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(false, 0), CpuProfilerType::TimerCreate);
}

TEST_F(ConfigurationTest, CheckManualCpuProfilerTypeIsKeptWhenSignalQueueIsExhausted)
{
    ScopedEnvVar ar(EV::CpuProfilerType, WStr("ManualCpuTime"));
    ASSERT_THAT(Configuration::ExtractCpuProfilerType(true, 0), CpuProfilerType::ManualCpuTime);
}
#endif
