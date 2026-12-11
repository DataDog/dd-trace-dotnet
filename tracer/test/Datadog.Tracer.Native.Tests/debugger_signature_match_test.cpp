#include "pch.h"

#include "../../src/Datadog.Tracer.Native/debugger_rejit_preprocessor.h"
#include "../../src/Datadog.Tracer.Native/rejit_handler.h"
#include "mock_cor_profiler_info.h"
#include "signature_test_helpers.h"
#include "test_helpers.h"

#include <vector>

using namespace trace;

namespace
{
class SignatureMatchingPreprocessor : public debugger::DebuggerRejitPreprocessor
{
public:
    using DebuggerRejitPreprocessor::DebuggerRejitPreprocessor;
    using DebuggerRejitPreprocessor::CheckExactSignatureMatch;
};

const shared::WSTRING Cookie = WStr("Samples.ExampleLibrary.FakeClient.Biscuit+Cookie");
const shared::WSTRING Raisin = WStr("Samples.ExampleLibrary.FakeClient.Biscuit+Cookie+Raisin");
} // namespace

class DebuggerSignatureMatchTest : public CLRHelperTestBase
{
protected:
    MockCorProfilerInfo profilerInfo_;
    std::shared_ptr<RejitHandler> handler_;
    std::unique_ptr<SignatureMatchingPreprocessor> preprocessor_;

    void SetUp() override
    {
        CLRHelperTestBase::SetUp();
        handler_ = std::make_shared<RejitHandler>(static_cast<ICorProfilerInfo7*>(&profilerInfo_),
                                                  std::make_shared<RejitWorkOffloader>(&profilerInfo_));
        preprocessor_ = std::make_unique<SignatureMatchingPreprocessor>(nullptr, handler_);
    }

    // The handler shuts down the rejitters registered with it, so the preprocessor has to outlive Shutdown.
    void TearDown() override
    {
        handler_->Shutdown();
        preprocessor_.reset();
        CLRHelperTestBase::TearDown();
    }

    // DogClient<T1, T2>.TellMeIfTheCookieIsYummy(Biscuit.Cookie cookie, Biscuit.Cookie.Raisin raisin)
    FunctionInfo NestedTypeParametersMethod() const
    {
        return FunctionToTest(WStr("Samples.ExampleLibrary.FakeClient.DogClient`2"), WStr("TellMeIfTheCookieIsYummy"));
    }

    // An instance method's probe signature starts with the declaring type, which is not compared.
    bool Matches(const FunctionInfo& function, const std::vector<shared::WSTRING>& parameterTypes)
    {
        std::vector<shared::WSTRING> signature{function.type.name};
        signature.insert(signature.end(), parameterTypes.begin(), parameterTypes.end());
        const MethodReference target({}, function.type.name, function.name, min_ver_, max_ver_, signature);
        return preprocessor_->CheckExactSignatureMatch(metadata_import_, function, target);
    }

    mdTypeDef TypeDef(const shared::WSTRING& fullName) const
    {
        mdTypeDef typeDef = mdTypeDefNil;
        EXPECT_TRUE(FindTypeDefByName(fullName, WStr("Samples.ExampleLibrary"), metadata_import_, typeDef));
        return typeDef;
    }

    mdAssemblyRef AnyAssemblyRef() const
    {
        for (const auto reference : EnumAssemblyRefs(assembly_import_))
        {
            return reference;
        }

        ADD_FAILURE() << "Samples.ExampleLibrary.dll has no assembly references.";
        return mdAssemblyRefNil;
    }

    mdTypeRef TypeRef(mdToken resolutionScope, const shared::WSTRING& name) const
    {
        mdTypeRef typeRef = mdTypeRefNil;
        EXPECT_EQ(S_OK, metadata_emit_->DefineTypeRefByName(resolutionScope, name.c_str(), &typeRef));
        return typeRef;
    }

    shared::WSTRING FullName(const SigBuilder& signature)
    {
        return Sig(signature.Bytes()).GetTypeTokName(metadata_import_, debugger::GetTypeFullName);
    }
};

TEST_F(DebuggerSignatureMatchTest, MatchesNestedTypeParametersByFullName)
{
    auto function = NestedTypeParametersMethod();
    ASSERT_TRUE(function.IsValid());
    ASSERT_EQ(S_OK, function.method_signature.TryParse());

    EXPECT_TRUE(Matches(function, {Cookie, Raisin}));
}

TEST_F(DebuggerSignatureMatchTest, StillMatchesNestedTypeParametersByLeafName)
{
    auto function = NestedTypeParametersMethod();
    ASSERT_TRUE(function.IsValid());
    ASSERT_EQ(S_OK, function.method_signature.TryParse());

    EXPECT_TRUE(Matches(function, {WStr("Cookie"), WStr("Raisin")}));
}

TEST_F(DebuggerSignatureMatchTest, DoesNotMatchNestedTypeInAnotherEnclosingType)
{
    auto function = NestedTypeParametersMethod();
    ASSERT_TRUE(function.IsValid());
    ASSERT_EQ(S_OK, function.method_signature.TryParse());

    EXPECT_FALSE(Matches(function, {WStr("Samples.ExampleLibrary.FakeClient.StructBiscuit+Cookie"), Raisin}));
}

TEST_F(DebuggerSignatureMatchTest, NamesNestedTypeDefsWithTheirEnclosingTypes)
{
    const auto cookie = TypeDef(Cookie);

    EXPECT_EQ(Cookie, FullName(SigBuilder().Byte(ELEMENT_TYPE_CLASS).Token(cookie)));
    EXPECT_EQ(Raisin, FullName(SigBuilder().Byte(ELEMENT_TYPE_CLASS).Token(TypeDef(Raisin))));
    EXPECT_EQ(WStr("Samples.ExampleLibrary.FakeClient.StructBiscuit+Cookie"),
              FullName(SigBuilder()
                           .Byte(ELEMENT_TYPE_VALUETYPE)
                           .Token(TypeDef(WStr("Samples.ExampleLibrary.FakeClient.StructBiscuit+Cookie")))));
    EXPECT_EQ(WStr("Samples.ExampleLibrary.FakeClient.Biscuit"),
              FullName(SigBuilder()
                           .Byte(ELEMENT_TYPE_CLASS)
                           .Token(TypeDef(WStr("Samples.ExampleLibrary.FakeClient.Biscuit")))));

    // The tracer's integration matching keeps the leaf name.
    const SigBuilder cookieSignature = SigBuilder().Byte(ELEMENT_TYPE_CLASS).Token(cookie);
    EXPECT_EQ(WStr("Cookie"), Sig(cookieSignature.Bytes()).GetTypeTokName(metadata_import_));
}

TEST_F(DebuggerSignatureMatchTest, NamesNestedTypeRefsWithTheirEnclosingTypes)
{
    const auto inner = TypeRef(TypeRef(AnyAssemblyRef(), WStr("Other.Outer")), WStr("Inner"));

    EXPECT_EQ(WStr("Other.Outer+Inner"), FullName(SigBuilder().Byte(ELEMENT_TYPE_CLASS).Token(inner)));
    EXPECT_EQ(WStr("Other.Outer+Inner+Deeper"),
              FullName(SigBuilder().Byte(ELEMENT_TYPE_VALUETYPE).Token(TypeRef(inner, WStr("Deeper")))));
}

TEST_F(DebuggerSignatureMatchTest, NamesNestedTypesInsideGenericArgumentsArraysAndByRefs)
{
    const auto cookie = TypeDef(Cookie);
    const auto list = TypeRef(AnyAssemblyRef(), WStr("System.Collections.Generic.List`1"));

    EXPECT_EQ(WStr("System.Collections.Generic.List`1[") + Cookie + WStr("]"),
              FullName(SigBuilder()
                           .Byte(ELEMENT_TYPE_GENERICINST)
                           .Byte(ELEMENT_TYPE_CLASS)
                           .Token(list)
                           .Byte(1)
                           .Byte(ELEMENT_TYPE_CLASS)
                           .Token(cookie)));
    EXPECT_EQ(Cookie + WStr("[]"),
              FullName(SigBuilder().Byte(ELEMENT_TYPE_SZARRAY).Byte(ELEMENT_TYPE_CLASS).Token(cookie)));
    EXPECT_EQ(Cookie + WStr("&"),
              FullName(SigBuilder().Byte(ELEMENT_TYPE_BYREF).Byte(ELEMENT_TYPE_CLASS).Token(cookie)));
}
