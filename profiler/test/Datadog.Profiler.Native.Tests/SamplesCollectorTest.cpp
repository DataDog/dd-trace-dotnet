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
#include "ScopedSampleValuesCount.h"
#include "ThreadsCpuManagerHelper.h"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <list>
#include <mutex>
#include <thread>

using ::testing::_;
using ::testing::AtLeast;
using ::testing::Invoke;
using ::testing::InvokeWithoutArgs;
using ::testing::Return;
using ::testing::Throw;

using namespace std::chrono_literals;

namespace {
constexpr auto DefaultWaitTimeout = 5s;

std::unique_ptr<IExporter> CreateTransparentExporter(
    std::list<std::shared_ptr<Sample>>& pendingSamples,
    std::list<std::shared_ptr<Sample>>& exportedSamples)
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
        _runtimeId{runtimeId},
        _nbSamples{nbSamples}
    {
    }

    std::unique_ptr<SamplesEnumerator> GetSamples() override
    {
        auto samples = std::make_unique<FakeSamples>(CreateSamples(_runtimeId, _nbSamples));
        {
            std::lock_guard<std::mutex> lock(_mutex);
            _lastCallerThreadId = std::this_thread::get_id();
            _calls.fetch_add(1, std::memory_order_release);
        }
        _cv.notify_all();

        return samples;
    }

    int GetNbCalls() const
    {
        return _calls.load(std::memory_order_acquire);
    }

    std::thread::id GetLastCallerThreadId() const
    {
        std::lock_guard<std::mutex> lock(_mutex);
        return _lastCallerThreadId;
    }

    bool WaitForCalls(int minCalls, std::chrono::nanoseconds timeout = DefaultWaitTimeout)
    {
        std::unique_lock<std::mutex> lock(_mutex);
        return _cv.wait_for(lock, timeout, [this, minCalls] {
            return _calls.load(std::memory_order_acquire) >= minCalls;
        });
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
    std::atomic<int> _calls{0};
    mutable std::mutex _mutex;
    std::condition_variable _cv;
    std::thread::id _lastCallerThreadId{};
};

class ScopedCollectorStop
{
public:
    explicit ScopedCollectorStop(SamplesCollector& collector) :
        _collector{collector}
    {
    }

    ~ScopedCollectorStop()
    {
        if (_collector.IsStarted())
        {
            _collector.Stop();
        }
    }

    ScopedCollectorStop(const ScopedCollectorStop&) = delete;
    ScopedCollectorStop& operator=(const ScopedCollectorStop&) = delete;

private:
    SamplesCollector& _collector;
};
} // namespace

TEST(SamplesCollectorTest, MustCollectSamplesFromTwoProviders)
{
    ScopedSampleValuesCount valuesCount(1);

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
    ScopedCollectorStop stopCollector(collector);
    ASSERT_TRUE(samplesProvider.WaitForCalls(1));
    ASSERT_TRUE(samplesProvider2.WaitForCalls(1));

    collector.Stop();

    auto exportsCount = samplesProvider.GetNbCalls();
    ASSERT_GE(exportsCount, 2);
    ASSERT_EQ(samplesProvider.GetLastCallerThreadId(), std::this_thread::get_id());
    auto exportsCount2 = samplesProvider2.GetNbCalls();
    ASSERT_GE(exportsCount2, 2);
    ASSERT_EQ(samplesProvider2.GetLastCallerThreadId(), std::this_thread::get_id());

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
            FAIL() << "Unexpected runtimeId: " << sample->GetRuntimeId();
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
    ScopedSampleValuesCount valuesCount(1);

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
    ScopedCollectorStop stopCollector(collector);
    ASSERT_TRUE(samplesProvider.WaitForCalls(1));

    collector.Stop();

    auto exportsCount = samplesProvider.GetNbCalls();
    ASSERT_GE(exportsCount, 2); // at least 1 at work time + 1 at stop time
    ASSERT_EQ(samplesProvider.GetLastCallerThreadId(), std::this_thread::get_id());
    auto exportsCount2 = batchedSamplesProvider.GetNbCalls();
    ASSERT_EQ(exportsCount2, 1); // 1 at export time
    ASSERT_EQ(batchedSamplesProvider.GetLastCallerThreadId(), std::this_thread::get_id());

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
            FAIL() << "Unexpected runtimeId: " << sample->GetRuntimeId();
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
    ScopedSampleValuesCount valuesCount(1);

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
    ScopedCollectorStop stopCollector(collector);
    ASSERT_TRUE(samplesProvider.WaitForCalls(1));

    ASSERT_TRUE(collector.Stop());

    auto exportsCount = samplesProvider.GetNbCalls();
    ASSERT_GE(exportsCount, 2);
    ASSERT_EQ(samplesProvider.GetLastCallerThreadId(), std::this_thread::get_id());

    // Stop() joins both background threads synchronously; calling Stop() again is a no-op,
    // and waiting past several collection periods confirms no background worker is still polling.
    ASSERT_FALSE(collector.Stop());
    ASSERT_FALSE(samplesProvider.WaitForCalls(exportsCount + 1, 3 * SamplesCollector::CollectingPeriod));
    ASSERT_EQ(samplesProvider.GetNbCalls(), exportsCount);
}

TEST(SamplesCollectorTest, MustNotFailWhenSendingProfileThrows)
{
    ScopedSampleValuesCount valuesCount(1);

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_)).Times(AtLeast(1));
    EXPECT_CALL(mockExporter, Export(false)).WillOnce(Throw(std::exception()));
    EXPECT_CALL(mockExporter, Export(true)).WillOnce(Return(true));

    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    auto metricsSender = MockMetricsSender();
    ASSERT_FALSE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 0u);
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&samplesProvider);

    collector.Start();
    ScopedCollectorStop stopCollector(collector);
    // Wait for the worker's first collection so Export(false) fails with a pending sample,
    // not an empty export that Stop()'s final heartbeat could alone satisfy.
    ASSERT_TRUE(samplesProvider.WaitForCalls(1));

    collector.Export();
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 1u);
    collector.Stop();

    ASSERT_TRUE(metricsSender.WasCounterCalled());
}

TEST(SamplesCollectorTest, MustExportAfterStop)
{
    ScopedSampleValuesCount valuesCount(1);

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    testing::NiceMock<MockExporter> mockExporter;

    // The worker can collect more than once before Stop, so Add has no fixed count.
    std::mutex mutex;
    std::condition_variable cv;
    int addCount = 0;
    int exportCount = 0;
    EXPECT_CALL(mockExporter, Add(_))
        .WillRepeatedly(Invoke([&mutex, &cv, &addCount](std::shared_ptr<Sample> const&) {
            {
                std::lock_guard<std::mutex> lock(mutex);
                ++addCount;
            }
            cv.notify_one();
        }));
    // The exporter thread waits out the upload interval, so only Stop exports.
    EXPECT_CALL(mockExporter, Export(false)).Times(0);
    EXPECT_CALL(mockExporter, Export(true))
        .WillRepeatedly(Invoke([&mutex, &cv, &exportCount](bool) {
            {
                std::lock_guard<std::mutex> lock(mutex);
                ++exportCount;
            }
            cv.notify_one();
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
    ScopedCollectorStop stopCollector(collector);

    {
        std::unique_lock<std::mutex> lock(mutex);
        ASSERT_TRUE(cv.wait_for(lock, DefaultWaitTimeout, [&addCount] { return addCount >= 1; }));
    }
    ASSERT_FALSE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 0u);

    ASSERT_TRUE(collector.Stop());

    int addCountAfterStop = 0;
    int exportCountAfterStop = 0;
    {
        std::lock_guard<std::mutex> lock(mutex);
        addCountAfterStop = addCount;
        exportCountAfterStop = exportCount;
    }

    ASSERT_EQ(exportCountAfterStop, 1);
    ASSERT_TRUE(metricsSender.WasCounterCalled());
    ASSERT_EQ(metricsSender.GetCounterCallCount(), 1u);
    ASSERT_FALSE(metricsSender.WasGaugeCalled());
    ASSERT_EQ(metricsSender.GetGaugeCallCount(), 0u);

    // Stop() joins both background threads synchronously; calling Stop() again is a no-op,
    // and waiting past several collection periods confirms no further Add/Export calls occur.
    ASSERT_FALSE(collector.Stop());

    {
        std::unique_lock<std::mutex> lock(mutex);
        ASSERT_FALSE(cv.wait_for(
            lock,
            3 * SamplesCollector::CollectingPeriod,
            [&addCount, &exportCount, addCountAfterStop, exportCountAfterStop] {
                return addCount > addCountAfterStop || exportCount > exportCountAfterStop;
            }));
        ASSERT_EQ(addCount, addCountAfterStop);
        ASSERT_EQ(exportCount, exportCountAfterStop);
    }
}

TEST(SamplesCollectorTest, MustNotFailWhenAddingSampleThrows)
{
    ScopedSampleValuesCount valuesCount(1);

    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    std::mutex mutex;
    std::condition_variable cv;
    int addAttempts = 0;

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_))
        .Times(AtLeast(3))
        .WillRepeatedly(Invoke([&mutex, &cv, &addAttempts](std::shared_ptr<Sample> const&) {
            int attempt = 0;
            {
                std::lock_guard<std::mutex> lock(mutex);
                attempt = ++addAttempts;
            }
            cv.notify_one();
            if (attempt > 1)
            {
                throw std::exception();
            }
        }));
    EXPECT_CALL(mockExporter, Export(_)).Times(1); // Called once when stopping

    auto metricsSender = MockMetricsSender();
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&samplesProvider);

    collector.Start();
    ScopedCollectorStop stopCollector(collector);
    {
        std::unique_lock<std::mutex> lock(mutex);
        ASSERT_TRUE(cv.wait_for(lock, DefaultWaitTimeout, [&addAttempts] { return addAttempts >= 3; }));
    }
    collector.Stop();

    ASSERT_GT(samplesProvider.GetNbCalls(), 1);
}

TEST(SamplesCollectorTest, MustdNotAddSampleInExporterIfEmptyCallstack)
{
    ScopedSampleValuesCount valuesCount(1);

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    std::string runtimeId = "MyRid";
    std::mutex mutex;
    std::condition_variable cv;
    int getSamplesCalls = 0;

    testing::NiceMock<MockSampleProvider> mockSamplesProvider;

    EXPECT_CALL(mockSamplesProvider, GetSamples())
        .Times(AtLeast(1))
        .WillRepeatedly(
            [&mutex, &cv, &getSamplesCalls, &runtimeId]() {
                // process sample with empty callstack
                auto samples = std::make_unique<FakeSamples>(std::make_shared<Sample>(runtimeId));
                {
                    std::lock_guard<std::mutex> lock(mutex);
                    ++getSamplesCalls;
                }
                cv.notify_one();
                return samples;
            });

    EXPECT_CALL(mockSamplesProvider, GetName())
        .Times(AtLeast(1))
        .WillRepeatedly(InvokeWithoutArgs([] {
            return "MockedProvider";
        }));

    testing::NiceMock<MockExporter> mockExporter;
    EXPECT_CALL(mockExporter, Add(_)).Times(0);

    auto metricsSender = MockMetricsSender();
    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);

    collector.Register(&mockSamplesProvider);

    collector.Start();
    ScopedCollectorStop stopCollector(collector);
    {
        std::unique_lock<std::mutex> lock(mutex);
        ASSERT_TRUE(cv.wait_for(lock, DefaultWaitTimeout, [&getSamplesCalls] { return getSamplesCalls >= 1; }));
    }
    collector.Stop();
}

TEST(SamplesCollectorTest, MustStopStartedCollectorOnScopeExit)
{
    ScopedSampleValuesCount valuesCount(1);

    const std::string runtimeId = "MyRid";
    FakeSamplesProvider<ISamplesProvider> samplesProvider(runtimeId, 1);

    auto threadsCpuManagerHelper = ThreadsCpuManagerHelper();

    testing::NiceMock<MockConfiguration> mockConfiguration;
    EXPECT_CALL(mockConfiguration, GetUploadInterval()).Times(1).WillOnce(Return(1000s));

    testing::NiceMock<MockExporter> mockExporter;
    auto metricsSender = MockMetricsSender();

    auto collector = SamplesCollector(&mockConfiguration, &threadsCpuManagerHelper, &mockExporter, &metricsSender);
    collector.Register(&samplesProvider);

    {
        collector.Start();
        ScopedCollectorStop stopCollector(collector);
        ASSERT_TRUE(samplesProvider.WaitForCalls(1));
    }

    ASSERT_FALSE(collector.IsStarted());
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
