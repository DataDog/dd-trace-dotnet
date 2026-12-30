// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gmock/gmock.h"
#include "gtest/gtest.h"

#include "Configuration.h"
#include "DeploymentMode.h"
#include "EnablementStatus.h"
#include "EnvironmentHelper.h"
#include "EnvironmentVariables.h"
#include "IConfiguration.h"
#include "ProfilerMockedInterface.h"
#include "SkipProfileHeuristicType.h"

#include "SsiManager.h"

#include <atomic>
#include <chrono>
#include <thread>

using ::testing::Return;
using namespace std::chrono_literals;

namespace {
void WaitForLongLived(const SsiManager& manager, std::chrono::milliseconds timeout = 2000ms)
{
    auto const deadline = std::chrono::steady_clock::now() + timeout;
    while (!manager.IsLongLived() && std::chrono::steady_clock::now() < deadline)
    {
        std::this_thread::sleep_for(2ms);
    }

    ASSERT_TRUE(manager.IsLongLived());
}

const char* EnablementStatusName(EnablementStatus status)
{
    switch (status)
    {
        case EnablementStatus::NotSet:
            return "NotSet";
        case EnablementStatus::ManuallyEnabled:
            return "ManuallyEnabled";
        case EnablementStatus::ManuallyDisabled:
            return "ManuallyDisabled";
        case EnablementStatus::Auto:
            return "Auto";
        case EnablementStatus::Standby:
            return "Standby";
        default:
            return "Unknown";
    }
}

// With Stable Configuration, enablement starts in Standby until the managed layer sets it.
class SsiManagerTestFixture : public ::testing::Test
{
protected:
    SsiManager CreateManager(
        DeploymentMode deploymentMode,
        EnablementStatus enablementStatus = EnablementStatus::NotSet,
        std::chrono::milliseconds longLivedThreshold = 25s)
    {
        SetEnablementStatus(enablementStatus);
        EXPECT_CALL(_mockConfiguration, GetDeploymentMode()).WillRepeatedly(Return(deploymentMode));
        EXPECT_CALL(_mockConfiguration, GetEnablementStatus()).WillRepeatedly([this]() {
            return _enablementStatus.load(std::memory_order_relaxed);
        });
        EXPECT_CALL(_mockConfiguration, GetSsiLongLivedThreshold()).WillRepeatedly(Return(longLivedThreshold));

        return SsiManager(&_mockConfiguration, &_lifetime);
    }

    void SetEnablementStatus(EnablementStatus enablementStatus)
    {
        _enablementStatus.store(enablementStatus, std::memory_order_relaxed);
    }

    testing::NiceMock<MockConfiguration> _mockConfiguration;
    SsiLifetimeForTest _lifetime;

private:
    std::atomic<EnablementStatus> _enablementStatus{EnablementStatus::NotSet};
};

struct ActivationScenario
{
    const char* Name;
    DeploymentMode Mode;
    EnablementStatus Status;
    bool CallProcessStart;
    bool CallOnSpanCreated;
    bool ExpectedEnabled;
    bool ExpectedStarted;
};

class SsiManagerActivationScenarioTest
    : public SsiManagerTestFixture,
      public ::testing::WithParamInterface<ActivationScenario>
{
};

TEST_P(SsiManagerActivationScenarioTest, Should_MatchExpectedEnablementAndActivationState)
{
    auto const& scenario = GetParam();
    auto manager = CreateManager(scenario.Mode, scenario.Status);

    if (scenario.CallProcessStart)
    {
        manager.ProcessStart();
    }

    if (scenario.CallOnSpanCreated)
    {
        manager.OnSpanCreated();
    }

    ASSERT_EQ(manager.IsProfilerEnabled(), scenario.ExpectedEnabled);
    ASSERT_EQ(manager.IsProfilerStarted(), scenario.ExpectedStarted);
}

INSTANTIATE_TEST_SUITE_P(
    NonTimerScenarios,
    SsiManagerActivationScenarioTest,
    ::testing::Values(
        ActivationScenario{"Manual_ManuallyEnabled", DeploymentMode::Manual, EnablementStatus::ManuallyEnabled, true, false, true, true},
        ActivationScenario{"Manual_Standby", DeploymentMode::Manual, EnablementStatus::Standby, true, false, false, false},
        ActivationScenario{"Manual_ManuallyDisabled", DeploymentMode::Manual, EnablementStatus::ManuallyDisabled, false, false, false, false},
        ActivationScenario{"Ssi_NotSet", DeploymentMode::SingleStepInstrumentation, EnablementStatus::NotSet, false, false, false, false},
        ActivationScenario{"Ssi_Standby", DeploymentMode::SingleStepInstrumentation, EnablementStatus::Standby, false, false, false, false},
        ActivationScenario{"Ssi_ManuallyDisabled", DeploymentMode::SingleStepInstrumentation, EnablementStatus::ManuallyDisabled, false, false, false, false},
        ActivationScenario{"Ssi_Auto_NotStarted", DeploymentMode::SingleStepInstrumentation, EnablementStatus::Auto, false, false, true, false},
        ActivationScenario{"Ssi_Auto_SpanOnly", DeploymentMode::SingleStepInstrumentation, EnablementStatus::Auto, true, true, true, false},
        ActivationScenario{"Ssi_Standby_SpanOnly", DeploymentMode::SingleStepInstrumentation, EnablementStatus::Standby, true, true, false, false}),
    [](const ::testing::TestParamInfo<ActivationScenario>& info) { return info.param.Name; });

class SsiManagerDelayedStartFailureTest
    : public SsiManagerTestFixture,
      public ::testing::WithParamInterface<EnablementStatus>
{
};

// Whatever the reason the profiler was considered started, a failed delayed start means the services
// are stopped for good: IsProfilerStarted() must never return true again.
TEST_P(SsiManagerDelayedStartFailureTest, Should_NotBeStarted_When_DelayedStartFailed)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, GetParam(), 1ms);
    manager.ProcessStart();
    manager.OnSpanCreated();

    WaitForLongLived(manager);

    manager.OnDelayedStartFailed();

    ASSERT_TRUE(manager.IsProfilingPermanentlyDisabled());
    ASSERT_FALSE(manager.IsProfilerStarted());
}

INSTANTIATE_TEST_SUITE_P(
    AllEnablementStatuses,
    SsiManagerDelayedStartFailureTest,
    ::testing::Values(
        EnablementStatus::NotSet,
        EnablementStatus::ManuallyEnabled,
        EnablementStatus::ManuallyDisabled,
        EnablementStatus::Auto,
        EnablementStatus::Standby),
    [](const ::testing::TestParamInfo<EnablementStatus>& info) { return EnablementStatusName(info.param); });

TEST_F(SsiManagerTestFixture, Should_NotSendProfile_When_ShortLived)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::ManuallyDisabled);
    manager.ProcessStart();
    manager.OnSpanCreated();
    manager.ProcessEnd();

    ASSERT_EQ(manager.GetSkipProfileHeuristic(), SkipProfileHeuristicType::ShortLived);
}

TEST_F(SsiManagerTestFixture, Should_NotSendProfile_When_NoSpan_And_Auto_Enabled)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::Auto, 1ms);
    manager.ProcessStart();

    WaitForLongLived(manager);
    manager.ProcessEnd();

    ASSERT_EQ(manager.GetSkipProfileHeuristic(), SkipProfileHeuristicType::NoSpan);
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_StartAsSSI_When_DeployedAsSSI)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::NotSet, 1ms);
    manager.ProcessStart();

    WaitForLongLived(manager);

    ASSERT_EQ(manager.GetSkipProfileHeuristic(), SkipProfileHeuristicType::NoSpan);
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_StartAsSSI_When_DeployedAsSSI_WithStableConfiguration)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::Standby, 1ms);
    manager.ProcessStart();

    WaitForLongLived(manager);

    ASSERT_EQ(manager.GetSkipProfileHeuristic(), SkipProfileHeuristicType::NoSpan);
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_NotBeStarted_When_DelayedStartFailed_And_ManuallyEnabled)
{
    auto manager = CreateManager(DeploymentMode::Manual, EnablementStatus::ManuallyEnabled, 1ms);
    manager.ProcessStart();
    ASSERT_TRUE(manager.IsProfilerStarted());
    ASSERT_FALSE(manager.IsProfilingPermanentlyDisabled());

    manager.OnDelayedStartFailed();

    ASSERT_TRUE(manager.IsProfilingPermanentlyDisabled());

    // Still enabled by configuration, but the services are stopped: no sample must be created anymore.
    ASSERT_TRUE(manager.IsProfilerEnabled());
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_NotBeStarted_When_DelayedStartFailed_And_HeuristicsTriggered)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::Auto, 1ms);
    manager.ProcessStart();
    manager.OnSpanCreated();

    WaitForLongLived(manager);
    ASSERT_TRUE(manager.IsProfilerStarted());
    ASSERT_FALSE(manager.IsProfilingPermanentlyDisabled());

    manager.OnDelayedStartFailed();

    ASSERT_TRUE(manager.IsProfilingPermanentlyDisabled());

    // The heuristics are still triggered, but the services are stopped: no sample must be created anymore.
    ASSERT_EQ(manager.GetSkipProfileHeuristic(), SkipProfileHeuristicType::AllTriggered);
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_StayNotStarted_When_OnDelayedStartFailed_IsCalledSeveralTimes)
{
    auto manager = CreateManager(DeploymentMode::Manual, EnablementStatus::ManuallyEnabled, 1ms);
    manager.ProcessStart();

    // The latch is one-way: no later event can ever bring the profiler back to "started".
    manager.OnDelayedStartFailed();
    manager.OnDelayedStartFailed();
    manager.OnSpanCreated();

    ASSERT_TRUE(manager.IsProfilingPermanentlyDisabled());
    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerBeActivated_When_DeployedAsSSIAndSpanAndLongLived_AndAutoEnabled)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::Auto, 1ms);
    manager.OnSpanCreated();
    manager.ProcessStart();

    WaitForLongLived(manager);

    ASSERT_TRUE(manager.IsProfilerStarted());
    ASSERT_TRUE(manager.IsProfilerEnabled());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerBeNotActivated_When_DeployedAsSSIAndSpanAndLongLived_AndAutoEnabled_WithStableConfiguration)
{
    auto manager = CreateManager(DeploymentMode::SingleStepInstrumentation, EnablementStatus::Standby, 1ms);
    manager.OnSpanCreated();
    manager.ProcessStart();

    WaitForLongLived(manager);

    ASSERT_FALSE(manager.IsProfilerStarted());
    ASSERT_FALSE(manager.IsProfilerEnabled());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerNotBeActivated_When_DeployedAsSSIAndEvenWithInjectionContainsProfiler)
{
    EnvironmentHelper::EnvironmentVariable ar(EnvironmentVariables::SsiDeployed, WStr("profiler"));
    EnvironmentHelper::EnvironmentVariable ar2(EnvironmentVariables::ManagedActivationEnabled, WStr("0"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_FALSE(manager.IsProfilerEnabled());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerNotBeActivated_When_DeployedAsSSIAndEvenWithInjectionContainsProfiler_WithStableConfiguration)
{
    EnvironmentHelper::EnvironmentVariable ar(EnvironmentVariables::SsiDeployed, WStr("profiler"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_FALSE(manager.IsProfilerEnabled());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerBeActivated_When_NotDeployedAsSSIAndEnabled)
{
#ifdef ARM64
    EnvironmentHelper::EnvironmentVariable arArm64(EnvironmentVariables::EnableProfilerArchitectureArm64, WStr("1"));
#endif
    EnvironmentHelper::EnvironmentVariable ar(EnvironmentVariables::ProfilerEnabled, WStr("1"));
    EnvironmentHelper::EnvironmentVariable ar2(EnvironmentVariables::ManagedActivationEnabled, WStr("0"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_TRUE(manager.IsProfilerStarted());
}

#ifdef ARM64
TEST_F(SsiManagerTestFixture, Should_ProfilerNotBeActivated_When_EnableProfilerArchitectureArm64IsZero)
{
    EnvironmentHelper::EnvironmentVariable arArm64(EnvironmentVariables::EnableProfilerArchitectureArm64, WStr("0"));
    EnvironmentHelper::EnvironmentVariable arProfiler(EnvironmentVariables::ProfilerEnabled, WStr("1"));
    EnvironmentHelper::EnvironmentVariable ar2(EnvironmentVariables::ManagedActivationEnabled, WStr("0"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_FALSE(manager.IsProfilerStarted());
}

TEST_F(SsiManagerTestFixture, Should_ProfilerNotBeActivated_When_EnableProfilerArchitectureArm64NotSet)
{
    EnvironmentHelper::EnvironmentVariable ar(EnvironmentVariables::ProfilerEnabled, WStr("1"));
    EnvironmentHelper::EnvironmentVariable ar2(EnvironmentVariables::ManagedActivationEnabled, WStr("0"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_FALSE(manager.IsProfilerStarted());
}
#endif

TEST_F(SsiManagerTestFixture, Should_ProfilerBeNotActivated_When_NotDeployedAsSSIAndEnabled_WithStableConfiguration)
{
    EnvironmentHelper::EnvironmentVariable ar(EnvironmentVariables::ProfilerEnabled, WStr("1"));
    auto configuration = Configuration{};

    SsiManager manager(&configuration, &_lifetime);

    ASSERT_FALSE(manager.IsProfilerStarted());
}
} // namespace
