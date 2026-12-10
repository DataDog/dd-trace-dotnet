// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "EnabledProfilers.h"
#include "OpSysTools.h"
#include "ProfileExporter.h"

#include "FakeSamples.h"
#include "IMetadataProvider.h"
#include "MetadataProvider.h"
#include "MetricsRegistry.h"
#include "ProfilerMockedInterface.h"
#include "RuntimeInfoHelper.h"
#include "SamplesEnumerator.h"

#include "shared/src/native-src/dd_filesystem.hpp"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <optional>
#include <ostream>
#include <sstream>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

using ::testing::_;
using ::testing::Return;
using ::testing::ReturnRef;
using ::testing::Throw;

namespace {
class TempDirectory
{
public:
    TempDirectory()
    {
        static std::atomic<uint64_t> counter{0};
        auto ticks = std::chrono::steady_clock::now().time_since_epoch().count();
        std::ostringstream dirName;
        dirName << "dd_prof_test_" << OpSysTools::GetProcId()
                << "_" << counter.fetch_add(1, std::memory_order_relaxed)
                << "_" << ticks;
        _path = fs::temp_directory_path() / dirName.str();
        fs::create_directories(_path);
    }

    TempDirectory(const TempDirectory&) = delete;
    TempDirectory& operator=(const TempDirectory&) = delete;
    TempDirectory(TempDirectory&&) = delete;
    TempDirectory& operator=(TempDirectory&&) = delete;

    ~TempDirectory()
    {
        std::error_code ec;
        fs::remove_all(_path, ec);
    }

    const fs::path& Path() const
    {
        return _path;
    }

private:
    fs::path _path;
};

std::string ComputeExpectedFilePrefix(const std::string& applicationName)
{
    std::ostringstream expectedFilePrefix;
    expectedFilePrefix << applicationName << "_" << OpSysTools::GetProcId() << "_";
    return expectedFilePrefix.str();
}

std::vector<fs::directory_entry> GetDirectoryFiles(const fs::path& dir)
{
    std::vector<fs::directory_entry> files;
    for (auto const& file : fs::directory_iterator(dir))
    {
        files.push_back(file);
    }
    return files;
}
} // namespace

class ProfileExporterTestFixture : public ::testing::Test
{
protected:
    void SetUp() override
    {
        _savedValuesCount = Sample::ValuesCount;
    }

    void TearDown() override
    {
        Sample::ValuesCount = _savedValuesCount;
    }

    const fs::path& UseTempOutputDirectory()
    {
        tempDir.emplace();
        pprofDir = tempDir->Path() / "pprof"; // The exporter must create this directory.
        return pprofDir;
    }

    void SetupCommonExporterExpectations()
    {
        EXPECT_CALL(mockConfiguration, GetProfilesOutputDirectory()).WillRepeatedly(ReturnRef(pprofDir));
        EXPECT_CALL(mockConfiguration, GetHostname()).Times(1).WillOnce(ReturnRef(host));
        EXPECT_CALL(mockConfiguration, GetUserTags()).Times(1).WillOnce(ReturnRef(tags));
    }

    void SetupDefaultAgentExpectations()
    {
        SetupCommonExporterExpectations();
        EXPECT_CALL(mockConfiguration, IsAgentless()).Times(1).WillOnce(Return(false));
        EXPECT_CALL(mockConfiguration, GetAgentUrl()).Times(1).WillOnce(ReturnRef(agentUrl));
#if _WINDOWS
        EXPECT_CALL(mockConfiguration, GetNamedPipeName()).Times(1).WillOnce(ReturnRef(namedPipeName));
#endif
        EXPECT_CALL(mockConfiguration, GetAgentHost()).Times(1).WillOnce(ReturnRef(agentHost));
        EXPECT_CALL(mockConfiguration, GetAgentPort()).Times(1).WillOnce(Return(agentPort));
    }

    void SetupAgentlessExpectations()
    {
        SetupCommonExporterExpectations();
        EXPECT_CALL(mockConfiguration, IsAgentless()).Times(1).WillOnce(Return(true));
        EXPECT_CALL(mockConfiguration, GetSite()).Times(1).WillOnce(ReturnRef(site));
        EXPECT_CALL(mockConfiguration, GetApiKey()).Times(1).WillOnce(ReturnRef(apiKey));
        EXPECT_CALL(mockConfiguration, GetAgentUrl()).Times(0);
        EXPECT_CALL(mockConfiguration, GetAgentHost()).Times(0);
        EXPECT_CALL(mockConfiguration, GetAgentPort()).Times(0);
    }

    void SetupTwoApplications()
    {
        EXPECT_CALL(applicationStore, GetApplicationInfo(firstRid)).WillRepeatedly(Return(firstApplicationInfo));
        EXPECT_CALL(applicationStore, GetApplicationInfo(secondRid)).WillRepeatedly(Return(secondApplicationInfo));
    }

    ProfileExporter CreateExporter(std::vector<SampleValueType> sampleTypeDefinitions = {{"exception", "count"}})
    {
        return ProfileExporter(
            std::move(sampleTypeDefinitions),
            &mockConfiguration,
            &applicationStore,
            runtimeInfoHelper.GetRuntimeInfo(),
            &enabledProfilers,
            metricsRegistry,
            nullptr,
            nullptr,
            nullptr,
            nullptr);
    }

    // Backing ReturnRef fields must be declared before mockConfiguration so they outlive it during teardown.
    std::optional<TempDirectory> tempDir;
    fs::path pprofDir;
    std::string agentUrl;
#if _WINDOWS
    std::string namedPipeName;
#endif
    std::string agentHost = "localhost";
    int agentPort = 8126;
    std::string host = "localhost";
    std::string site = "test_site";
    std::string apiKey = "4224";
    std::vector<std::pair<std::string, std::string>> tags;

    std::string firstRid = "MyRid";
    ApplicationInfo firstApplicationInfo{"MyApp", "myenv", "1.0.2"};
    std::string secondRid = "MyRid2";
    ApplicationInfo secondApplicationInfo{"OtherApplication", "myenv", "1.0.2"};

    testing::NiceMock<MockConfiguration> mockConfiguration;
    testing::NiceMock<MockApplicationStore> applicationStore;
    RuntimeInfoHelper runtimeInfoHelper{6, 0, false};
    EnabledProfilers enabledProfilers{&mockConfiguration, false, false};
    MetricsRegistry metricsRegistry;

private:
    size_t _savedValuesCount = 0;
};

TEST_F(ProfileExporterTestFixture, CheckProfileIsWrittenToDisk)
{
    const auto& pprofTempDir = UseTempOutputDirectory();
    SetupDefaultAgentExpectations();
    SetupTwoApplications();

    auto exporter = CreateExporter();

    // Add samples to only one application
    auto callstack1 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}});
    auto labels1 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}};
    auto sample1 = CreateSample(firstRid, callstack1, labels1, 21);

    auto callstack2 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}, {"module", "frame4"}});
    auto labels2 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}, {"label3", "value3"}};
    auto sample2 = CreateSample(firstRid, callstack2, labels2, 42);

    auto callstack3 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}});
    auto labels3 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}};
    auto sample3 = CreateSample(firstRid, callstack3, labels3, 84);

    exporter.Add(sample1);
    exporter.Add(sample2);
    exporter.Add(sample3);

    exporter.Export();

    std::string expectedPrefix = ComputeExpectedFilePrefix(firstApplicationInfo.ServiceName);
    auto pprofFiles = GetDirectoryFiles(pprofTempDir);

    ASSERT_EQ(pprofFiles.size(), 1);
    ASSERT_TRUE(pprofFiles[0].is_regular_file());

    std::string filename = pprofFiles[0].path().filename().string();
    ASSERT_THAT(filename, ::testing::StartsWith(expectedPrefix));
}

// ----------------------------------------------------------------------------------------------
// This test is done in 2 steps:
// - Initialize the exporter internal data structure by adding samples for 2 different applications,
//   exporting them to disk, deleting the pprof files.
// - Adding a sample to only one application and doing the checks
TEST_F(ProfileExporterTestFixture, EnsureOnlyProfileWithSamplesIsWrittenToDisk)
{
    const auto& pprofTempDir = UseTempOutputDirectory();
    SetupDefaultAgentExpectations();
    SetupTwoApplications();

    auto exporter = CreateExporter();

    auto callstack1 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}});
    auto labels1 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}};
    auto sample1 = CreateSample(firstRid, callstack1, labels1, 21);

    auto callstack2 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}, {"module", "frame4"}});
    auto labels2 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}, {"label3", "value3"}};
    auto sample2 = CreateSample(secondRid, callstack2, labels2, 42);

    exporter.Add(sample1);
    exporter.Add(sample2);

    exporter.Export();

    for (auto const& file : fs::directory_iterator(pprofTempDir))
    {
        fs::remove(file.path());
    }

    // Second step: add a sample for only the first application
    exporter.Add(sample1);
    exporter.Export();

    std::string expectedPrefix = ComputeExpectedFilePrefix(firstApplicationInfo.ServiceName);
    auto pprofFiles = GetDirectoryFiles(pprofTempDir);

    ASSERT_EQ(pprofFiles.size(), 1);
    ASSERT_TRUE(pprofFiles[0].is_regular_file());

    std::string filename = pprofFiles[0].path().filename().string();
    ASSERT_THAT(filename, ::testing::StartsWith(expectedPrefix));
}

TEST_F(ProfileExporterTestFixture, EnsureTwoPprofFilesAreWrittenToDiskForTwoApplications)
{
    const auto& pprofTempDir = UseTempOutputDirectory();
    SetupDefaultAgentExpectations();
    SetupTwoApplications();

    auto exporter = CreateExporter();

    auto callstack1 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}});
    auto labels1 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}};
    auto sample1 = CreateSample(firstRid, callstack1, labels1, 21);

    auto callstack2 = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}, {"module", "frame3"}});
    auto labels2 = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}};
    auto sample2 = CreateSample(secondRid, callstack2, labels2, 42);

    exporter.Add(sample1);
    exporter.Add(sample2);

    exporter.Export();

    std::string expectFirstFilePrefix = ComputeExpectedFilePrefix(firstApplicationInfo.ServiceName);
    std::string expectedSecondFilePrefix = ComputeExpectedFilePrefix(secondApplicationInfo.ServiceName);

    auto pprofFiles = GetDirectoryFiles(pprofTempDir);
    ASSERT_EQ(pprofFiles.size(), 2);
    ASSERT_TRUE(pprofFiles[0].is_regular_file());
    ASSERT_TRUE(pprofFiles[1].is_regular_file());

    std::string firstFilename = pprofFiles[0].path().filename().string();
    std::string secondFilename = pprofFiles[1].path().filename().string();

    if (firstFilename.rfind(expectFirstFilePrefix) != 0)
    {
        ASSERT_THAT(firstFilename, ::testing::StartsWith(expectedSecondFilePrefix));
        ASSERT_THAT(secondFilename, ::testing::StartsWith(expectFirstFilePrefix));
    }
    else
    {
        ASSERT_THAT(secondFilename, ::testing::StartsWith(expectedSecondFilePrefix));
    }
}

TEST_F(ProfileExporterTestFixture, MustCreateAgentBasedExporterIfAgentUrlIsSet)
{
    agentUrl = "http://host::port";
    SetupCommonExporterExpectations();
    EXPECT_CALL(mockConfiguration, IsAgentless()).Times(1).WillOnce(Return(false));
    EXPECT_CALL(mockConfiguration, GetAgentUrl()).Times(1).WillOnce(ReturnRef(agentUrl));
    EXPECT_CALL(mockConfiguration, GetAgentHost()).Times(0);
    EXPECT_CALL(mockConfiguration, GetAgentPort()).Times(0);
    EXPECT_CALL(mockConfiguration, GetSite()).Times(0);
    EXPECT_CALL(mockConfiguration, GetApiKey()).Times(0);

    auto exporter = CreateExporter();
}

TEST_F(ProfileExporterTestFixture, MustCreateAgentBasedExporterIfAgentUrlIsNotSet)
{
    SetupDefaultAgentExpectations();
    EXPECT_CALL(mockConfiguration, GetSite()).Times(0);
    EXPECT_CALL(mockConfiguration, GetApiKey()).Times(0);

    auto exporter = CreateExporter();
}

TEST_F(ProfileExporterTestFixture, MustCreateAgentLessExporterIfAgentless)
{
    SetupAgentlessExpectations();

    auto exporter = CreateExporter();
}

TEST_F(ProfileExporterTestFixture, MustCollectSamplesFromProcessProvider)
{
    SetupAgentlessExpectations();

    testing::NiceMock<MockSampleProvider> processSamplesProvider;
    EXPECT_CALL(processSamplesProvider, GetSamples()).Times(1).WillOnce(Return(::testing::ByMove(std::make_unique<FakeSamples>())));

    auto exporter = CreateExporter();
    exporter.RegisterProcessSamplesProvider(static_cast<ISamplesProvider*>(&processSamplesProvider));
    exporter.Export();
}

TEST_F(ProfileExporterTestFixture, MakeSureNoCrashForReallyLongCallstack)
{
    SetupDefaultAgentExpectations();
    auto exporter = CreateExporter();

    auto callstack = CreateCallstack(2048);
    auto labels = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}, {"label2", "value2"}};
    auto sample1 = CreateSample(firstRid, callstack, labels, 42);

    EXPECT_NO_THROW(exporter.Add(sample1));
}

TEST_F(ProfileExporterTestFixture, CheckNoCrashWhenProfileCreationFails)
{
    SetupDefaultAgentExpectations();
    EXPECT_CALL(applicationStore, GetApplicationInfo(firstRid)).WillRepeatedly(Return(firstApplicationInfo));

    // Empty sample type definitions will cause Profile::Create to return nullptr
    auto exporter = CreateExporter({});

    auto callstack = std::vector<std::pair<std::string, std::string>>({{"module", "frame1"}, {"module", "frame2"}});
    auto labels = std::vector<std::pair<std::string, std::string>>{{"label1", "value1"}};
    auto sample = CreateSample(firstRid, callstack, labels, 42);

    ASSERT_NO_FATAL_FAILURE(exporter.Add(sample)) << "Adding a sample when profile creation fails must not crash";

    auto exported = exporter.Export();
    ASSERT_FALSE(exported) << "Export must return false when profile creation failed";
}

// ----- GetEnabledProfilers parameterized tests -----

struct EnabledProfilersTestCase
{
    const char* name;
    bool wallTime = false;
    bool cpu = false;
    bool exceptions = false;
    bool allocations = false;
    bool contention = false;
    bool gc = false;
    bool isListeningToClrEvents = false;
    bool isHeapProfilingEnabled = false;
    const char* expectedTag = "";

    friend void PrintTo(const EnabledProfilersTestCase& testCase, std::ostream* os)
    {
        *os << testCase.name << " (expectedTag=\"" << testCase.expectedTag << "\")";
    }
};

class ProfileExporterEnabledProfilersTest : public ::testing::TestWithParam<EnabledProfilersTestCase>
{
};

TEST_P(ProfileExporterEnabledProfilersTest, GetEnabledProfilers)
{
    const auto& param = GetParam();

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, IsWallTimeProfilingEnabled()).Times(1).WillOnce(Return(param.wallTime));
    EXPECT_CALL(mockConfiguration, IsCpuProfilingEnabled()).Times(1).WillOnce(Return(param.cpu));
    EXPECT_CALL(mockConfiguration, IsExceptionProfilingEnabled()).Times(1).WillOnce(Return(param.exceptions));

    if (param.isListeningToClrEvents)
    {
        EXPECT_CALL(mockConfiguration, IsAllocationProfilingEnabled()).Times(1).WillOnce(Return(param.allocations));
        EXPECT_CALL(mockConfiguration, IsContentionProfilingEnabled()).Times(1).WillOnce(Return(param.contention));
        EXPECT_CALL(mockConfiguration, IsGarbageCollectionProfilingEnabled()).Times(1).WillOnce(Return(param.gc));
    }
    else
    {
        EXPECT_CALL(mockConfiguration, IsAllocationProfilingEnabled()).Times(0);
        EXPECT_CALL(mockConfiguration, IsContentionProfilingEnabled()).Times(0);
        EXPECT_CALL(mockConfiguration, IsGarbageCollectionProfilingEnabled()).Times(0);
    }
    EXPECT_CALL(mockConfiguration, IsHeapProfilingEnabled()).Times(0);

    EnabledProfilers enabledProfilers(&mockConfiguration, param.isListeningToClrEvents, param.isHeapProfilingEnabled);

    std::string tag = ProfileExporter::GetEnabledProfilers(&enabledProfilers);

    ASSERT_EQ(tag, param.expectedTag);
}

INSTANTIATE_TEST_SUITE_P(
    EnabledProfilers,
    ProfileExporterEnabledProfilersTest,
    ::testing::Values(
        EnabledProfilersTestCase{.name = "CheckNoEnabledProfilers", .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckAllEnabledProfilers",
            .wallTime = true,
            .cpu = true,
            .exceptions = true,
            .allocations = true,
            .contention = true,
            .gc = true,
            .isListeningToClrEvents = true,
            .isHeapProfilingEnabled = true,
            .expectedTag = "walltime_cpu_exceptions_allocations_lock_gc_heap"},
        EnabledProfilersTestCase{.name = "CheckCpuIsEnabled", .cpu = true, .expectedTag = "cpu"},
        EnabledProfilersTestCase{.name = "CheckWalltimeIsEnabled", .wallTime = true, .expectedTag = "walltime"},
        EnabledProfilersTestCase{.name = "CheckExceptionIsEnabled", .exceptions = true, .expectedTag = "exceptions"},
        EnabledProfilersTestCase{
            .name = "CheckAllocationIsEnabledWhenEvents",
            .allocations = true,
            .isListeningToClrEvents = true,
            .expectedTag = "allocations"},
        EnabledProfilersTestCase{
            .name = "CheckAllocationIsDisabledWhenNoEvents",
            .allocations = true,
            .isListeningToClrEvents = false,
            .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckLockContentionIsEnabledWhenEvents",
            .contention = true,
            .isListeningToClrEvents = true,
            .expectedTag = "lock"},
        EnabledProfilersTestCase{
            .name = "CheckLockContentionIsDisabledWhenNoEvents",
            .contention = true,
            .isListeningToClrEvents = false,
            .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckGarbageCollectionIsEnabledWhenEvents",
            .gc = true,
            .isListeningToClrEvents = true,
            .expectedTag = "gc"},
        EnabledProfilersTestCase{
            .name = "CheckGarbageCollectionIsDisabledWhenNoEvents",
            .gc = true,
            .isListeningToClrEvents = false,
            .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckHeapIsEnabledWhenEvents",
            .isListeningToClrEvents = true,
            .isHeapProfilingEnabled = true,
            .expectedTag = "allocations_heap"},
        EnabledProfilersTestCase{
            .name = "CheckHeapIsDisabledWhenNoEvents",
            .isListeningToClrEvents = false,
            .isHeapProfilingEnabled = true,
            .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckHeapIsDisabledWhenHeapIsNotEnabled",
            .isListeningToClrEvents = true,
            .isHeapProfilingEnabled = false,
            .expectedTag = ""},
        EnabledProfilersTestCase{
            .name = "CheckAllocationIsEnabledWhenHeapIsEnabled",
            .allocations = false,
            .isListeningToClrEvents = true,
            .isHeapProfilingEnabled = true,
            .expectedTag = "allocations_heap"}),
    [](const ::testing::TestParamInfo<EnabledProfilersTestCase>& info) { return std::string(info.param.name); });

// ----- GetInfoJson tests -----

struct InfoJsonTestComponents
{
    fs::path pprofDir;
    std::string agentUrl = "http://localhost:8126";
    std::string host = "localhost";
    std::vector<std::pair<std::string, std::string>> tags;

    testing::NiceMock<MockConfiguration> mockConfiguration;
    testing::NiceMock<MockApplicationStore> applicationStore;
    std::unique_ptr<RuntimeInfoHelper> runtimeInfoHelper;
    std::unique_ptr<EnabledProfilers> enabledProfilers;
    MetricsRegistry metricsRegistry;
    std::optional<testing::NiceMock<MockMetadataProvider>> mockMetadataProvider;
    std::optional<testing::NiceMock<MockSsiManager>> mockSsiManager;
    testing::NiceMock<MockGcSettingsProvider> gcSettingsProvider;
};

std::unique_ptr<InfoJsonTestComponents> CreateInfoJsonTestComponents(bool withSsiManager, bool withMetadataProvider)
{
    auto c = std::make_unique<InfoJsonTestComponents>();

    EXPECT_CALL(c->mockConfiguration, GetProfilesOutputDirectory()).WillRepeatedly(ReturnRef(c->pprofDir));
    EXPECT_CALL(c->mockConfiguration, GetAgentUrl()).WillRepeatedly(ReturnRef(c->agentUrl));
    EXPECT_CALL(c->mockConfiguration, GetHostname()).WillRepeatedly(ReturnRef(c->host));
    EXPECT_CALL(c->mockConfiguration, IsAgentless()).WillRepeatedly(Return(false));
    EXPECT_CALL(c->mockConfiguration, GetUserTags()).WillRepeatedly(ReturnRef(c->tags));

    EXPECT_CALL(c->mockConfiguration, IsWallTimeProfilingEnabled()).WillRepeatedly(Return(true));
    EXPECT_CALL(c->mockConfiguration, IsCpuProfilingEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(c->mockConfiguration, IsExceptionProfilingEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(c->mockConfiguration, IsGcThreadsCpuTimeEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(c->mockConfiguration, IsThreadLifetimeEnabled()).WillRepeatedly(Return(false));
    EXPECT_CALL(c->mockConfiguration, GetEnablementStatus()).WillRepeatedly(Return(EnablementStatus::Auto));

    c->runtimeInfoHelper = std::make_unique<RuntimeInfoHelper>(4, 8, true);
    c->enabledProfilers = std::make_unique<EnabledProfilers>(&c->mockConfiguration, false, false);

    if (withMetadataProvider)
    {
        c->mockMetadataProvider.emplace();
    }

    if (withSsiManager)
    {
        c->mockSsiManager.emplace();
        EXPECT_CALL(*c->mockSsiManager, GetDeploymentMode()).WillRepeatedly(Return(DeploymentMode::SingleStepInstrumentation));
    }

    EXPECT_CALL(c->gcSettingsProvider, GetMode()).WillRepeatedly(Return(GCMode::Workstation));

    return c;
}

std::unique_ptr<ProfileExporter> CreateExporterForInfoJsonTest(InfoJsonTestComponents& c)
{
    std::vector<SampleValueType> sampleTypeDefinitions({{"walltime", "nanoseconds"}});
    auto exporter = std::make_unique<ProfileExporter>(
        std::move(sampleTypeDefinitions),
        &c.mockConfiguration,
        &c.applicationStore,
        c.runtimeInfoHelper->GetRuntimeInfo(),
        c.enabledProfilers.get(),
        c.metricsRegistry,
        c.mockMetadataProvider ? &*c.mockMetadataProvider : nullptr,
        c.mockSsiManager ? &*c.mockSsiManager : nullptr,
        nullptr,
        nullptr);
    exporter->RegisterGcSettingsProvider(&c.gcSettingsProvider);
    return exporter;
}

void AssertValidInfoJsonStructure(const std::string& json)
{
    ASSERT_FALSE(json.empty());
    ASSERT_EQ(json.front(), '{');
    ASSERT_EQ(json.back(), '}');
    ASSERT_EQ(json.find(",}"), std::string::npos) << "Trailing comma found in: " << json;
    ASSERT_EQ(json.find(",,"), std::string::npos) << "Double comma found in: " << json;
    ASSERT_NE(json.find("\"profiler\""), std::string::npos) << "Missing profiler section in: " << json;
    ASSERT_NE(json.find("\"GC Config\""), std::string::npos) << "Missing GC Config section in: " << json;
}

TEST(ProfileExporterTest, InfoJsonIsEmptyWhenNoSsiManager)
{
    auto c = CreateInfoJsonTestComponents(false, false);
    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    ASSERT_TRUE(result.empty());
}

TEST(ProfileExporterTest, InfoJsonIsEmptyWhenMetadataIsEmpty)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t emptyMetadata;
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(emptyMetadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    ASSERT_TRUE(result.empty());
}

TEST(ProfileExporterTest, InfoJsonHasNoTrailingCommaWhenNoEnvVarsSection)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {"Unknown Section", {{"key1", "value1"}}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_EQ(result.find("\"System Properties\""), std::string::npos);
    ASSERT_EQ(result.find("\"System Overrides\""), std::string::npos);
}

TEST(ProfileExporterTest, InfoJsonHasNoTrailingCommaWhenOnlyRuntimeSettings)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {MetadataProvider::SectionRuntimeSettings, {{"Start Time", "2026-05-05T17:18:21Z"}}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_EQ(result.find("\"System Properties\""), std::string::npos);
    ASSERT_EQ(result.find("\"System Overrides\""), std::string::npos);
    ASSERT_EQ(result.find("\"Runtime Settings\""), std::string::npos) << "Runtime Settings should not appear in info JSON";
}

TEST(ProfileExporterTest, InfoJsonContainsSystemPropertiesWhenEnvVarsExist)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {MetadataProvider::SectionEnvVars, {{"DD_TRACE_DEBUG", "1"}}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_NE(result.find("\"System Properties\""), std::string::npos);
    ASSERT_NE(result.find("\"DD_TRACE_DEBUG\""), std::string::npos);
}

TEST(ProfileExporterTest, InfoJsonContainsSystemOverridesWhenOverridesExist)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {MetadataProvider::SectionOverrides, {{"DD_PROFILING_ENABLED", "true"}}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_NE(result.find("\"System Overrides\""), std::string::npos);
    ASSERT_NE(result.find("\"DD_PROFILING_ENABLED\""), std::string::npos);
}

TEST(ProfileExporterTest, InfoJsonContainsBothSectionsWhenBothExist)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {MetadataProvider::SectionEnvVars, {{"DD_TRACE_DEBUG", "1"}}},
        {MetadataProvider::SectionOverrides, {{"DD_PROFILING_ENABLED", "true"}}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_NE(result.find("\"System Properties\""), std::string::npos);
    ASSERT_NE(result.find("\"System Overrides\""), std::string::npos);

    auto propsPos = result.find("\"System Properties\"");
    auto overridesPos = result.find("\"System Overrides\"");
    ASSERT_LT(propsPos, overridesPos) << "System Properties should appear before System Overrides";
}

TEST(ProfileExporterTest, InfoJsonHandlesEmptyKeyValueList)
{
    auto c = CreateInfoJsonTestComponents(true, true);

    IMetadataProvider::metadata_t metadata = {
        {MetadataProvider::SectionEnvVars, {}}
    };
    EXPECT_CALL(*c->mockMetadataProvider, Get()).WillRepeatedly(ReturnRef(metadata));

    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    AssertValidInfoJsonStructure(result);
    ASSERT_NE(result.find("\"System Properties\": {}"), std::string::npos)
        << "Expected empty System Properties object in: " << result;
}

TEST(ProfileExporterTest, InfoJsonIsEmptyWhenNoMetadataProvider)
{
    auto c = CreateInfoJsonTestComponents(true, false);
    auto exporter = CreateExporterForInfoJsonTest(*c);

    std::string runtimeId = "test-rid";
    auto result = exporter->GetInfoJson(runtimeId);

    ASSERT_TRUE(result.empty());
}

TEST(ProfileExporterTest, InfoJsonIsEmptyWhenNoSsiManagerButMetadataProvider)
{
    auto c = CreateInfoJsonTestComponents(false, true);
    auto exporter = CreateExporterForInfoJsonTest(*c);

    IMetadataProvider::metadata_t emptyMetadata;
    ON_CALL(*c->mockMetadataProvider, Get()).WillByDefault(ReturnRef(emptyMetadata));
    EXPECT_CALL(*c->mockMetadataProvider, Get()).Times(0);

    std::string runtimeId = "test-rid";
    ASSERT_TRUE(exporter->GetInfoJson(runtimeId).empty());
}
