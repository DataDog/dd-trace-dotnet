// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "SamplesCollector.h"

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "Configuration.h"
#include "FakeSamples.h"
#include "IExporter.h"
#include "ISamplesProvider.h"
#include "ProfilerMockedInterface.h"
#include "Sample.h"
#include "SamplesEnumerator.h"
#include "ThreadsCpuManagerHelper.h"

#include <chrono>
#include <list>

using ::testing::_;
using ::testing::AtLeast;
using ::testing::ByMove;
using ::testing::Invoke;
using ::testing::InvokeWithoutArgs;
using ::testing::Return;
using ::testing::Throw;

using namespace std::chrono_literals;

namespace
{
std::unique_ptr<IExporter> CreateTransparentExporter(std::list<std::shared_ptr<Sample>>& pendingSamples, std::list<std::shared_ptr<Sample>>& exportedSamples)
{
    auto exporter = std::make_unique<testing::NiceMock<MockExporter>>();

    EXPECT_CALL(*exporter, Add(_))
        .WillRepeatedly(Invoke([&pendingSamples](std::shared_ptr<Sample> const& sample) {
            pendingSamples.push_back(sample);
        }));

    EXPECT_CALL(*exporter, Export(_))
        .WillRepeatedly(Invoke([&pendingSamples, &exportedSamples] {
            exportedSamples.splice(exportedSamples.end(), std::move(pendingSamples));
            return true;
        }));

    return exporter;
}

template <typename T>
class FakeSamplesProvider : public T
{
public:
    FakeSamplesProvider(std::string_view runtimeId, int nbSamples) :
        _calls{0},
        _runtimeId{runtimeId},
        _nbSamples{nbSamples}
    {
    }

    std::unique_ptr<SamplesEnumerator> GetSamples() override
    {
        _calls++;

        return std::make_unique<FakeSamples>(CreateSamples(_runtimeId, _nbSamples));
    }

    int GetNbCalls()
    {
        return _calls;
    }

    std::shared_ptr<Sample> CreateSample(std::string_view rid)
    {
        static std::string ModuleName = "My module";
        static std::string FunctionName = "My frame";

        auto s = std::make_shared<Sample>(rid);

        s->AddFrame({ModuleName, FunctionName, "", 0});

        return s;
    }

    std::list<std::shared_ptr<Sample>> CreateSamples(std::string_view runtimeId, int nbSamples)
    {
        std::list<std::shared_ptr<Sample>> samples;
        for (int i = 0; i < nbSamples; i++)
        {
            samples.push_back(CreateSample(runtimeId));
        }
        return samples;
    }

    const char* GetName() override
    {
        return "FakeSamplesProvider";
    }

private:
    std::string_view _runtimeId;
    int _nbSamples;
    int _calls;
};
} // namespace

TEST(SamplesCollectorTest, MustCollectSamplesFromTwoProviders)
{
    std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    std::string runtimeId2 = "MyRid2";
    FakeSamplesProvider<ISamplesProvider> samplesProvider2(runtimeId2, 2);

    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    std::list<std::shared_ptr<Sample>> pendingSamples;
    std::list<std::shared_ptr<Sample>> exportedSamples;

    auto exporter = CreateTransparentExporter(pendingSamples, exportedSamples);
    auto metricsSender = MockMetricsSender();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, exporter.get(), &metricsSender);
    collector.Register(&samplesProvider);
    collector.Register(&samplesProvider2);

    collector.Start();
    // wait for more than process interval so that ProcessSamples() is called multiple times
    std::this_thread::sleep_for(90ms);

    collector.Stop();

    auto exportsCount = samplesProvider.GetNbCalls();
    ASSERT_GE(exportsCount, 2);
    auto exportsCount2 = samplesProvider2.GetNbCalls();
    ASSERT_GE(exportsCount2, 2);

    uint32_t samplesCount1 = 0;
    uint32_t samplesCount2 = 0;

    for (auto const& sample : exportedSamples)
    {
        if (sample->GetRuntimeId() == runtimeId)
        {
            samplesCount1++;
        }
        else if (sample->GetRuntimeId() == runtimeId2)
        {
            samplesCount2++;
        }
        else
        {
            // unexpected
            ASSERT_TRUE(false);
        }
    }

    ASSERT_EQ(samplesCount1, exportsCount);
    ASSERT_EQ(samplesCount2, exportsCount2 * 2);

    exportedSamples.clear();

    collector.Export();

    ASSERT_EQ(exportedSamples.size(), 0);
    ASSERT_EQ(pendingSamples.size(), 0);
}

TEST(SamplesCollectorTest, MustCollectSamplesFromProviderAndBatchedProvider)
{
    std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    std::string runtimeId2 = "MyRid2";
    FakeSamplesProvider<IBatchedSamplesProvider> batchedSamplesProvider(runtimeId2, 2);

    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    std::list<std::shared_ptr<Sample>> pendingSamples;
    std::list<std::shared_ptr<Sample>> exportedSamples;

    auto exporter = CreateTransparentExporter(pendingSamples, exportedSamples);
    auto metricsSender = MockMetricsSender();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, exporter.get(), &metricsSender);
    collector.Register(&samplesProvider);
    collector.RegisterBatchedProvider(&batchedSamplesProvider);

    collector.Start();

    // wait for more than process interval so that ProcessSamples() is called at least once for the SamplesProvider
    std::this_thread::sleep_for(90ms);

    collector.Stop();

    auto exportsCount = samplesProvider.GetNbCalls();
    ASSERT_EQ(exportsCount, 2); // 1 at work time + 1 at stop time
    auto exportsCount2 = batchedSamplesProvider.GetNbCalls();
    ASSERT_EQ(exportsCount2, 1); // 1 at export time

    uint32_t samplesCount1 = 0;
    uint32_t samplesCount2 = 0;

    for (auto& sample : exportedSamples)
    {
        if (sample->GetRuntimeId() == runtimeId)
        {
            samplesCount1++;
        }
        else if (sample->GetRuntimeId() == runtimeId2)
        {
            samplesCount2++;
        }
        else
        {
            // unexpected
            ASSERT_TRUE(false);
        }
    }

    ASSERT_EQ(samplesCount1, exportsCount);
    ASSERT_EQ(samplesCount2, exportsCount2 * 2);

    exportedSamples.clear();

    collector.Export();

    ASSERT_EQ(exportedSamples.size(), 2); // the BatchedSamplesProvider is called once in export
    ASSERT_EQ(pendingSamples.size(), 0);
}

TEST(SamplesCollectorTest, MustStopCollectingSamples)
{
    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    testing::NiceMock<MockExporter> mockExporter;
    auto metricsSender = MockMetricsSender();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);
    collector.Register(&samplesProvider);

    collector.Start();
    // wait for more than upload interval so that ProcessSamples() is called multiple times
    std::this_thread::sleep_for(90ms);

    collector.Stop();

    auto exportsCount = samplesProvider.GetNbCalls();

    ASSERT_GE(exportsCount, 2);

    std::this_thread::sleep_for(200ms);

    auto newExportsCount = samplesProvider.GetNbCalls();

    ASSERT_EQ(newExportsCount, exportsCount);
}

TEST(SamplesCollectorTest, MustNotFailWhenSendingProfileThrows)
{
    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1s));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_)).Times(AtLeast(1));
    EXPECT_CALL(mockExporter, Export(_)).Times(AtLeast(1)).WillRepeatedly(Throw(std::exception()));

    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    auto metricsSender = MockMetricsSender();
    ASSERT_FALSE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 0u);
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&samplesProvider);

    collector.Start();
    std::this_thread::sleep_for(1s);
    collector.Export();
    collector.Stop();

    ASSERT_TRUE(metricsSender.WasCounterCalled());
}

TEST(SamplesCollectorTest, MustExportAfterStop)
{
    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(2s));

    testing::NiceMock<MockExporter> mockExporter;

    // The worker can collect more than once before Stop, so Add has no fixed count.
    int addCount = 0;
    int exportCount = 0;
    EXPECT_CALL(mockExporter, Add(_))
        .WillRepeatedly(Invoke([&addCount](std::shared_ptr<Sample> const&) {
            ++addCount;
        }));
    // The exporter thread waits out the upload interval, so only Stop exports.
    EXPECT_CALL(mockExporter, Export(false)).Times(0);
    EXPECT_CALL(mockExporter, Export(true))
        .WillRepeatedly(Invoke([&exportCount](bool) {
            ++exportCount;
            return true;
        }));

    auto metricsSender = MockMetricsSender();
    ASSERT_FALSE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 0u);
    ASSERT_FALSE(metricsSender.WasGaugeCalled());
    ASSERT_EQ(metricsSender.GetGaugeCallCount(), 0u);
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&samplesProvider);

    collector.Start();

    std::this_thread::sleep_for(100ms);
    ASSERT_FALSE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 0u);

    collector.Stop();

    ASSERT_EQ(exportCount, 1);
    ASSERT_TRUE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 1u);
    ASSERT_FALSE(metricsSender.WasGaugeCalled());
    ASSERT_EQ(metricsSender.GetGaugeCallCount(), 0u);

    auto addCountAfterStop = addCount;
    auto exportCountAfterStop = exportCount;

    // Nothing signals "no further calls"; wait longer than CollectingPeriod.
    std::this_thread::sleep_for(200ms);

    ASSERT_EQ(addCount, addCountAfterStop);
    ASSERT_EQ(exportCount, exportCountAfterStop);
}

TEST(SamplesCollectorTest, MustNotFailWhenAddingSampleThrows)
{
    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1s));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_)).Times(AtLeast(3)).WillOnce(Return()).WillRepeatedly(Throw(std::exception()));
    EXPECT_CALL(mockExporter, Export(_)).Times(1); // Called once when stopping

    auto metricsSender = MockMetricsSender();
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&samplesProvider);

    collector.Start();
    std::this_thread::sleep_for(200ms);
    collector.Stop();

    ASSERT_GT(samplesProvider.GetNbCalls(), 1);
}

TEST(SamplesCollectorTest, MustdNotAddSampleInExporterIfEmptyCallstack)
{
    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(10s));

    std::string runtimeId = "MyRid";

    testing::NiceMock<MockSampleProvider> mockSamplesProvider;

    EXPECT_CALL(mockSamplesProvider, GetSamples())
        .Times(AtLeast(1))
        .WillRepeatedly(
            [runtimeId]() {
                // process sample with empty callstack
                return std::make_unique<FakeSamples>(std::make_shared<Sample>(runtimeId.c_str()));
            });

    EXPECT_CALL(mockSamplesProvider, GetName())
        .Times(AtLeast(1))
        .WillRepeatedly(InvokeWithoutArgs([runtimeId] {
            return "MockedProvider";
        }));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_)).Times(0);

    auto metricsSender = MockMetricsSender();
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&mockSamplesProvider);

    collector.Start();
    std::this_thread::sleep_for(100ms);
    collector.Stop();
}

namespace {
class SpyMetricsSender : public IMetricsSender
{
public:
    struct CounterCall
    {
        std::string Name;
        std::uint64_t Value;
        Tags AdditionalTags;
    };

    bool Gauge(const std::string& /*name*/, double /*value*/) override
    {
        return true;
    }

    bool Counter(const std::string& name, std::uint64_t value, const Tags& additionalTags = {}) override
    {
        CounterCalls.push_back({name, value, additionalTags});
        return true;
    }

    std::vector<CounterCall> CounterCalls;
};
} // namespace

TEST(SamplesCollectorTest, ExportSendsSingleFailureHeartbeatMetricWhenExporterThrows)
{
    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1s));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Export(false)).Times(1).WillOnce(Throw(std::exception()));

    SpyMetricsSender metricsSender;
    ThreadsCpuManagerHelper threadsCpuManagerHelper;

    SamplesCollector collector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);
    collector.Export();

    ASSERT_EQ(metricsSender.CounterCalls.size(), 1u);
    EXPECT_EQ(metricsSender.CounterCalls[0].Name, "datadog.profiling.dotnet.operational.exports");
    EXPECT_EQ(metricsSender.CounterCalls[0].Value, 1u);
    IMetricsSender::Tags expectedTags = {{"success", "0"}};
    EXPECT_EQ(metricsSender.CounterCalls[0].AdditionalTags, expectedTags);
}
