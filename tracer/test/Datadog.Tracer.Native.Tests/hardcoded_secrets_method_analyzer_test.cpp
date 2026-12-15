#include "pch.h"

#include "../../src/Datadog.Tracer.Native/iast/hardcoded_secrets_method_analyzer.h"

#include <algorithm>
#include <vector>

using namespace iast;

namespace
{
std::vector<UserString> MakeUserStrings(size_t count, size_t offset = 0)
{
    std::vector<UserString> res;
    for (size_t x = 0; x < count; x++)
    {
        auto id = shared::ToWSTRING(std::to_string(offset + x));
        res.push_back({WStr("M") + id, WStr("V") + id});
    }
    return res;
}

int DrainUserStrings(HardcodedSecretsMethodAnalyzer& analyzer)
{
    UserStringInterop arr[100];
    int total = 0;
    int read;
    while ((read = analyzer.GetUserStrings(100, arr)) > 0)
    {
        total += read;
    }
    return total;
}
} // namespace

TEST(HardcodedSecretsMethodAnalyzerTests, AddedUserStringsAreDelivered)
{
    HardcodedSecretsMethodAnalyzer analyzer;
    analyzer.AddUserStrings(MakeUserStrings(3));

    UserStringInterop arr[10];
    ASSERT_EQ(3, analyzer.GetUserStrings(10, arr));

    // Delivered pointers must stay valid after the call returns: managed code reads them outside the lock.
    std::vector<shared::WSTRING> values;
    for (int x = 0; x < 3; x++)
    {
        values.push_back(arr[x].value);
        EXPECT_EQ(WStr("M") + shared::WSTRING(arr[x].value).substr(1), shared::WSTRING(arr[x].location));
    }
    EXPECT_NE(values.end(), std::find(values.begin(), values.end(), WStr("V0")));
    EXPECT_NE(values.end(), std::find(values.begin(), values.end(), WStr("V1")));
    EXPECT_NE(values.end(), std::find(values.begin(), values.end(), WStr("V2")));

    EXPECT_EQ(0, analyzer.GetUserStrings(10, arr));
}

TEST(HardcodedSecretsMethodAnalyzerTests, PendingUserStringsAreCapped)
{
    HardcodedSecretsMethodAnalyzer analyzer;
    const auto max = HardcodedSecretsMethodAnalyzer::MaxPendingUserStrings;

    analyzer.AddUserStrings(MakeUserStrings(max - 2));
    EXPECT_FALSE(analyzer.IsFull());
    analyzer.AddUserStrings(MakeUserStrings(5, max));
    EXPECT_TRUE(analyzer.IsFull());
    analyzer.AddUserStrings(MakeUserStrings(5, max + 5));

    EXPECT_EQ((int) max, DrainUserStrings(analyzer));
    EXPECT_FALSE(analyzer.IsFull());
}

TEST(HardcodedSecretsMethodAnalyzerTests, IsNotFullAfterPartialDrain)
{
    HardcodedSecretsMethodAnalyzer analyzer;
    analyzer.AddUserStrings(MakeUserStrings(HardcodedSecretsMethodAnalyzer::MaxPendingUserStrings));
    EXPECT_TRUE(analyzer.IsFull());

    UserStringInterop arr[1];
    EXPECT_EQ(1, analyzer.GetUserStrings(1, arr));
    EXPECT_FALSE(analyzer.IsFull());
}

TEST(HardcodedSecretsMethodAnalyzerTests, UserStringsAreAcceptedAgainAfterDraining)
{
    HardcodedSecretsMethodAnalyzer analyzer;
    const auto max = HardcodedSecretsMethodAnalyzer::MaxPendingUserStrings;

    analyzer.AddUserStrings(MakeUserStrings(max + 10));
    EXPECT_EQ((int) max, DrainUserStrings(analyzer));

    analyzer.AddUserStrings(MakeUserStrings(7));
    EXPECT_EQ(7, DrainUserStrings(analyzer));
}
