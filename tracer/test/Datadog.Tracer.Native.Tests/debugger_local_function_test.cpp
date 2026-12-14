#include "pch.h"

#include "../../src/Datadog.Tracer.Native/debugger_rejit_preprocessor.h"

#include <algorithm>
#include <tuple>
#include <vector>

using namespace debugger;

namespace
{
using Types = std::vector<shared::WSTRING>;

const shared::WSTRING Handlers = WStr("Samples.Handlers");

bool MatchesStatic(const Types& parameterTypes, const Types& expectedTypes)
{
    return DebuggerRejitPreprocessor::IsLocalFunctionSignatureMatch(parameterTypes, expectedTypes, {}, false);
}

// an instance local function emitted on the type declaring it
bool MatchesInstance(const Types& parameterTypes, const Types& expectedTypes)
{
    return DebuggerRejitPreprocessor::IsLocalFunctionSignatureMatch(parameterTypes, expectedTypes, Handlers, false);
}

// an instance local function emitted on a closure class nested in the type declaring it
bool MatchesClosureInstance(const Types& parameterTypes, const Types& expectedTypes)
{
    return DebuggerRejitPreprocessor::IsLocalFunctionSignatureMatch(parameterTypes, expectedTypes, Handlers, true);
}

std::shared_ptr<TypeInfo> MakeType(const WCHAR* name, std::shared_ptr<TypeInfo> enclosingType = nullptr)
{
    return std::make_shared<TypeInfo>(mdTypeDefNil, name, mdTypeSpecNil, 0, nullptr, false, false, false, false,
                                      enclosingType, mdTokenNil);
}
} // namespace

TEST(DebuggerLocalFunctionTest, MatchesCompilerEmittedLocalFunctionNames)
{
    // declared in top-level statements
    EXPECT_TRUE(
        DebuggerRejitPreprocessor::IsLocalFunctionNamed(WStr("<<Main>$>g__GetProduct|0_2"), WStr("GetProduct")));
    // the shortest containing member name
    EXPECT_TRUE(DebuggerRejitPreprocessor::IsLocalFunctionNamed(WStr("<M>g__X|0"), WStr("X")));
}

TEST(DebuggerLocalFunctionTest, DoesNotMatchOtherNames)
{
    const std::vector<std::tuple<shared::WSTRING, shared::WSTRING>> notLocalFunctions = {
        // a lambda: no '|' before its id
        {WStr("<<Main>$>b__0_0"), WStr("Main")},
        // no containing member name
        {WStr("<>g__GetProduct|0_2"), WStr("GetProduct")},
        // not a compiler-generated name
        {WStr("Main>g__GetProduct|0_2"), WStr("GetProduct")},
        // not the local function marker
        {WStr("<Main>x__GetProduct|0_2"), WStr("GetProduct")},
        // another local function with a name of the same length
        {WStr("<<Main>$>g__GetProduct|0_2"), WStr("SetProduct")},
        // no source name to look for
        {WStr("<Main>g__|0_2"), WStr("")},
    };

    for (const auto& [methodName, localFunctionName] : notLocalFunctions)
    {
        EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionNamed(methodName, localFunctionName))
            << shared::ToString(methodName) << " should not match " << shared::ToString(localFunctionName);
    }
}

TEST(DebuggerLocalFunctionTest, RejectsNamesThatAreNotSourceNames)
{
    EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionSourceName(WStr("")));
    EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionSourceName(WStr("*")));
    EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionSourceName(WStr("<Main")));
    EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionSourceName(WStr("Main>")));
    EXPECT_FALSE(DebuggerRejitPreprocessor::IsLocalFunctionSourceName(WStr("GetProduct|0_2")));
}

TEST(DebuggerLocalFunctionTest, MatchesTheSignatureShownToTheUser)
{
    // the parameters as declared
    EXPECT_TRUE(MatchesStatic(Types{WStr("System.String"), WStr("System.Int32")},
                              Types{WStr("System.String"), WStr("System.Int32")}));

    // instance local function: '_' for 'this'
    EXPECT_TRUE(MatchesInstance(Types{WStr("System.String")}, Types{WStr("_"), WStr("System.String")}));

    // closure class instance method: with or without the declaring type for 'this'
    EXPECT_TRUE(MatchesClosureInstance(Types{WStr("System.String")}, Types{Handlers, WStr("System.String")}));
    EXPECT_TRUE(MatchesClosureInstance(Types{WStr("System.String")}, Types{WStr("System.String")}));

    // locals captured in a struct closure are passed as trailing by-ref parameters the user never sees
    EXPECT_TRUE(MatchesStatic(Types{WStr("System.Int32"), WStr("<>c__DisplayClass0_1&"), WStr("<>c__DisplayClass0_0&")},
                              Types{WStr("System.Int32")}));
    EXPECT_TRUE(
        MatchesStatic(Types{WStr("System.Int32"), WStr("Samples.Handlers+<>c__DisplayClass1_0`1[System.Int32]&")},
                      Types{WStr("System.Int32")}));
    // even when they are the only parameters, e.g. of an instance local function that also captures 'this'
    EXPECT_TRUE(MatchesInstance(Types{WStr("<>c__DisplayClass0_0&")}, Types{Handlers}));

    // '_' matches any type
    EXPECT_TRUE(MatchesStatic(Types{WStr("System.String")}, Types{WStr("_")}));
}

TEST(DebuggerLocalFunctionTest, DoesNotMatchAnotherSignature)
{
    EXPECT_FALSE(MatchesStatic(Types{WStr("System.String")}, Types{WStr("System.Int32")}));

    // 'this' is only skipped when it is the declaring type, e.g. a probe on a static X(int, string) does not match
    // an instance X(string) declared in the same type
    EXPECT_FALSE(MatchesInstance(Types{WStr("System.String")}, Types{WStr("System.Int32"), WStr("System.String")}));

    // an instance local function emitted on the type declaring it always shows 'this', e.g. a probe on a static
    // X(string) does not match an instance X(string), and a probe on X() does not match X(Samples.Handlers)
    EXPECT_FALSE(MatchesInstance(Types{WStr("System.String")}, Types{WStr("System.String")}));
    EXPECT_FALSE(MatchesInstance(Types{Handlers}, Types{Handlers}));

    // a static method has no 'this' to skip, even for '_'
    EXPECT_FALSE(MatchesStatic(Types{WStr("System.String")}, Types{WStr("_"), WStr("System.String")}));

    // only compiler-generated by-ref parameters are hidden from the user
    EXPECT_FALSE(MatchesStatic(Types{WStr("System.Int32"), WStr("System.Int32&")}, Types{WStr("System.Int32")}));
    EXPECT_FALSE(MatchesStatic(Types{WStr("System.Int32"), WStr("<>c__DisplayClass0_0")}, Types{WStr("System.Int32")}));
}

TEST(DebuggerLocalFunctionTest, NamesNestedTypesLikeSymbolDatabase)
{
    const auto inner = MakeType(WStr("Inner"), MakeType(WStr("Nested"), MakeType(WStr("Samples.Handlers"))));

    EXPECT_EQ(DebuggerRejitPreprocessor::GetSymbolDatabaseTypeName(*inner), WStr("Samples.Handlers+Nested+Inner"));
}

TEST(DebuggerLocalFunctionTest, BoundsTheEnclosingTypesOfANestedTypeName)
{
    auto type = MakeType(WStr("T"));
    for (auto i = 0; i < DebuggerRejitPreprocessor::kMaxEnclosingTypes + 10; i++)
    {
        type = MakeType(WStr("T"), type);
    }

    const auto name = DebuggerRejitPreprocessor::GetSymbolDatabaseTypeName(*type);
    EXPECT_EQ(std::count(name.begin(), name.end(), WStr('+')), DebuggerRejitPreprocessor::kMaxEnclosingTypes);
}
