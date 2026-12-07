#include "pch.h"

#include "../../src/Datadog.Tracer.Native/integration.h"

#include <ostream>
#include <string>

#ifndef INSTANTIATE_TEST_SUITE_P
#define INSTANTIATE_TEST_SUITE_P INSTANTIATE_TEST_CASE_P
#endif

using namespace trace;

namespace
{
struct VersionComparisonCase
{
    const char* name;
    Version lhs;
    Version rhs;
    bool expected_eq;
    bool expected_ne;
    bool expected_lt;
    bool expected_le;
    bool expected_gt;
    bool expected_ge;
};

std::ostream& operator<<(std::ostream& os, const VersionComparisonCase& test_case)
{
    return os << test_case.name << " (" << shared::ToString(test_case.lhs.str()) << " vs "
              << shared::ToString(test_case.rhs.str()) << ")";
}

class VersionComparisonTest : public ::testing::TestWithParam<VersionComparisonCase>
{
};
} // namespace

TEST_P(VersionComparisonTest, ComparesVersions)
{
    const auto& param = GetParam();

    EXPECT_EQ(param.expected_eq, param.lhs == param.rhs);
    EXPECT_EQ(param.expected_ne, param.lhs != param.rhs);
    EXPECT_EQ(param.expected_lt, param.lhs < param.rhs);
    EXPECT_EQ(param.expected_le, param.lhs <= param.rhs);
    EXPECT_EQ(param.expected_gt, param.lhs > param.rhs);
    EXPECT_EQ(param.expected_ge, param.lhs >= param.rhs);
}

INSTANTIATE_TEST_SUITE_P(
    VersionStructTest,
    VersionComparisonTest,
    ::testing::Values(
        VersionComparisonCase{"Major2VsMajor1", Version(2, 0, 0, 0), Version(1, 0, 0, 0), false, true, false, false, true, true},
        VersionComparisonCase{"Major1VsMajor2", Version(1, 0, 0, 0), Version(2, 0, 0, 0), false, true, true, true, false, false},
        VersionComparisonCase{"Minor2VsMinor1", Version(0, 2, 0, 0), Version(0, 1, 0, 0), false, true, false, false, true, true},
        VersionComparisonCase{"Minor1VsMinor2", Version(0, 1, 0, 0), Version(0, 2, 0, 0), false, true, true, true, false, false},
        VersionComparisonCase{"Build1VsBuild0", Version(0, 0, 1, 0), Version(0, 0, 0, 0), false, true, false, false, true, true},
        VersionComparisonCase{"Build0VsBuild1", Version(0, 0, 0, 0), Version(0, 0, 1, 0), false, true, true, true, false, false},
        VersionComparisonCase{"Revision5VsRevision4", Version(1, 2, 3, 5), Version(1, 2, 3, 4), false, true, false, true, false, true},
        VersionComparisonCase{"Revision4VsRevision5", Version(1, 2, 3, 4), Version(1, 2, 3, 5), false, true, false, true, false, true},
        VersionComparisonCase{"EqualVersions", Version(1, 2, 3, 4), Version(1, 2, 3, 4), true, false, false, true, false, true}),
    [](const ::testing::TestParamInfo<VersionComparisonCase>& info) { return std::string(info.param.name); });

TEST(VersionStructTest, ToString)
{
    EXPECT_EQ(WStr("0.0.0.0"), Version().str());
    EXPECT_EQ(WStr("1.2.3.4"), Version(1, 2, 3, 4).str());
}
