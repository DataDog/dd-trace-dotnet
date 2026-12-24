#include "../../src/Datadog.Trace.ClrProfiler.Native/cor_profiler.h"
#include "environment_variable_wrapper.h"
#include "test_cor_profiler.h"
#include "test_dynamic_dispatcher.h"
#include "test_dynamic_instance.h"
#include "gtest/gtest.h"

#include <memory>

class CorProfilerCallbackTest : public ::testing::Test
{
protected:
    std::unique_ptr<TestCorProfiler> test_instance_profiler1;
    std::unique_ptr<TestCorProfiler> test_instance_profiler2;
    std::unique_ptr<TestCorProfiler> test_instance_profiler3;
    std::unique_ptr<TestDynamicDispatcherImpl> test_dispatcher;
    std::unique_ptr<CorProfiler> cor_profiler;
    HRESULT initialize_result = S_OK;

    void SetUp() override
    {
        test_dispatcher = std::make_unique<TestDynamicDispatcherImpl>();

        std::unique_ptr<TestDynamicInstanceImpl> test_instance1{CreateTestDynamicInstance()};
        test_instance_profiler1 = std::make_unique<TestCorProfiler>();
        test_instance1->SetProfilerCallback(test_instance_profiler1.get());
        test_dispatcher->SetContinuousProfilerInstance(std::move(test_instance1));

        auto test_instance2 = CreateTestDynamicInstance();
        test_instance_profiler2 = std::make_unique<TestCorProfiler>();
        test_instance2->SetProfilerCallback(test_instance_profiler2.get());
        test_dispatcher->SetTracerInstance(std::move(test_instance2));

        auto test_instance3 = CreateTestDynamicInstance();
        test_instance_profiler3 = std::make_unique<TestCorProfiler>();
        test_instance3->SetProfilerCallback(test_instance_profiler3.get());
        test_dispatcher->SetCustomInstance(std::move(test_instance3));

        cor_profiler = std::make_unique<CorProfiler>(test_dispatcher.get());

        // Expected not to be S_OK because we rely on the CLR runtime which is not present;
        // Initialize still wires the three child profiler pointers on CorProfiler.
        initialize_result = cor_profiler->Initialize(test_instance_profiler1.get());
        ASSERT_NE(S_OK, initialize_result);
    }

    void VerifyDispatched(HRESULT hr, ULONG TestCorProfiler::*counter, ULONG expected = 1) const
    {
        EXPECT_EQ(S_OK, hr);
        EXPECT_EQ(expected, test_instance_profiler1.get()->*counter);
        EXPECT_EQ(expected, test_instance_profiler2.get()->*counter);
        EXPECT_EQ(expected, test_instance_profiler3.get()->*counter);
    }
};

TEST_F(CorProfilerCallbackTest, LifecycleAndAppDomainCallbacks)
{
    EXPECT_NE(S_OK, initialize_result);
    EXPECT_EQ(ULONG{0}, test_instance_profiler1->m_Initialize);
    EXPECT_EQ(ULONG{0}, test_instance_profiler2->m_Initialize);
    EXPECT_EQ(ULONG{0}, test_instance_profiler3->m_Initialize);

    VerifyDispatched(cor_profiler->InitializeForAttach(nullptr, nullptr, 0), &TestCorProfiler::m_InitializeForAttach);
    VerifyDispatched(cor_profiler->ProfilerAttachComplete(), &TestCorProfiler::m_ProfilerAttachComplete);
    VerifyDispatched(cor_profiler->ProfilerDetachSucceeded(), &TestCorProfiler::m_ProfilerDetachSucceeded);
    VerifyDispatched(cor_profiler->Shutdown(), &TestCorProfiler::m_Shutdown);

    VerifyDispatched(cor_profiler->AppDomainCreationStarted(0), &TestCorProfiler::m_AppDomainCreationStarted);
    VerifyDispatched(cor_profiler->AppDomainCreationFinished(0, S_OK), &TestCorProfiler::m_AppDomainCreationFinished);
    VerifyDispatched(cor_profiler->AppDomainShutdownStarted(0), &TestCorProfiler::m_AppDomainShutdownStarted);
    VerifyDispatched(cor_profiler->AppDomainShutdownFinished(0, S_OK), &TestCorProfiler::m_AppDomainShutdownFinished);
}

TEST_F(CorProfilerCallbackTest, AssemblyModuleAndClassCallbacks)
{
    VerifyDispatched(cor_profiler->AssemblyLoadStarted(0), &TestCorProfiler::m_AssemblyLoadStarted);
    VerifyDispatched(cor_profiler->AssemblyLoadFinished(0, S_OK), &TestCorProfiler::m_AssemblyLoadFinished);
    VerifyDispatched(cor_profiler->AssemblyUnloadStarted(0), &TestCorProfiler::m_AssemblyUnloadStarted);
    VerifyDispatched(cor_profiler->AssemblyUnloadFinished(0, S_OK), &TestCorProfiler::m_AssemblyUnloadFinished);
    VerifyDispatched(cor_profiler->GetAssemblyReferences(nullptr, nullptr), &TestCorProfiler::m_GetAssemblyReferences);

    VerifyDispatched(cor_profiler->ModuleLoadStarted(0), &TestCorProfiler::m_ModuleLoadStarted);
    VerifyDispatched(cor_profiler->ModuleLoadFinished(0, S_OK), &TestCorProfiler::m_ModuleLoadFinished);
    VerifyDispatched(cor_profiler->ModuleUnloadStarted(0), &TestCorProfiler::m_ModuleUnloadStarted);
    VerifyDispatched(cor_profiler->ModuleUnloadFinished(0, S_OK), &TestCorProfiler::m_ModuleUnloadFinished);
    VerifyDispatched(cor_profiler->ModuleAttachedToAssembly(0, 0), &TestCorProfiler::m_ModuleAttachedToAssembly);
    VerifyDispatched(cor_profiler->ModuleInMemorySymbolsUpdated(0), &TestCorProfiler::m_ModuleInMemorySymbolsUpdated);

    VerifyDispatched(cor_profiler->ClassLoadStarted(0), &TestCorProfiler::m_ClassLoadStarted);
    VerifyDispatched(cor_profiler->ClassLoadFinished(0, S_OK), &TestCorProfiler::m_ClassLoadFinished);
    VerifyDispatched(cor_profiler->ClassUnloadStarted(0), &TestCorProfiler::m_ClassUnloadStarted);
    VerifyDispatched(cor_profiler->ClassUnloadFinished(0, S_OK), &TestCorProfiler::m_ClassUnloadFinished);

    VerifyDispatched(cor_profiler->COMClassicVTableCreated(0, datadog::shared::nativeloader::IID_IUnknown, nullptr, 0),
                     &TestCorProfiler::m_COMClassicVTableCreated);
    VerifyDispatched(cor_profiler->COMClassicVTableDestroyed(0, datadog::shared::nativeloader::IID_IUnknown, nullptr),
                     &TestCorProfiler::m_COMClassicVTableDestroyed);
}

TEST_F(CorProfilerCallbackTest, FunctionAndJitCallbacks)
{
    VerifyDispatched(cor_profiler->FunctionUnloadStarted(0), &TestCorProfiler::m_FunctionUnloadStarted);
    VerifyDispatched(cor_profiler->JITCompilationStarted(0, FALSE), &TestCorProfiler::m_JITCompilationStarted);
    VerifyDispatched(cor_profiler->JITCompilationFinished(0, S_OK, FALSE), &TestCorProfiler::m_JITCompilationFinished);
    VerifyDispatched(cor_profiler->JITCachedFunctionSearchStarted(0, nullptr),
                     &TestCorProfiler::m_JITCachedFunctionSearchStarted);
    VerifyDispatched(cor_profiler->JITCachedFunctionSearchFinished(0, COR_PRF_CACHED_FUNCTION_FOUND),
                     &TestCorProfiler::m_JITCachedFunctionSearchFinished);
    VerifyDispatched(cor_profiler->JITFunctionPitched(0), &TestCorProfiler::m_JITFunctionPitched);
    VerifyDispatched(cor_profiler->JITInlining(0, 0, nullptr), &TestCorProfiler::m_JITInlining);
}

TEST_F(CorProfilerCallbackTest, ThreadAndStackSnapshotCallbacks)
{
    VerifyDispatched(cor_profiler->ThreadCreated(0), &TestCorProfiler::m_ThreadCreated);
    VerifyDispatched(cor_profiler->ThreadDestroyed(0), &TestCorProfiler::m_ThreadDestroyed);
    VerifyDispatched(cor_profiler->ThreadAssignedToOSThread(0, 0), &TestCorProfiler::m_ThreadAssignedToOSThread);
    VerifyDispatched(cor_profiler->ThreadNameChanged(0, 0, nullptr), &TestCorProfiler::m_ThreadNameChanged);
    VerifyDispatched(cor_profiler->UnmanagedToManagedTransition(0, COR_PRF_TRANSITION_CALL),
                     &TestCorProfiler::m_UnmanagedToManagedTransition);
    VerifyDispatched(cor_profiler->ManagedToUnmanagedTransition(0, COR_PRF_TRANSITION_CALL),
                     &TestCorProfiler::m_ManagedToUnmanagedTransition);
}

TEST_F(CorProfilerCallbackTest, GarbageCollectionCallbacks)
{
    VerifyDispatched(cor_profiler->GarbageCollectionStarted(0, nullptr, COR_PRF_GC_INDUCED),
                     &TestCorProfiler::m_GarbageCollectionStarted);
    VerifyDispatched(cor_profiler->GarbageCollectionFinished(), &TestCorProfiler::m_GarbageCollectionFinished);
    VerifyDispatched(cor_profiler->MovedReferences(0, nullptr, nullptr, nullptr), &TestCorProfiler::m_MovedReferences);
    VerifyDispatched(cor_profiler->MovedReferences2(0, nullptr, nullptr, nullptr),
                     &TestCorProfiler::m_MovedReferences2);
    VerifyDispatched(cor_profiler->SurvivingReferences(0, nullptr, nullptr), &TestCorProfiler::m_SurvivingReferences);
    VerifyDispatched(cor_profiler->SurvivingReferences2(0, nullptr, nullptr), &TestCorProfiler::m_SurvivingReferences2);
    VerifyDispatched(cor_profiler->ObjectAllocated(0, 0), &TestCorProfiler::m_ObjectAllocated);
    VerifyDispatched(cor_profiler->ObjectsAllocatedByClass(0, nullptr, nullptr),
                     &TestCorProfiler::m_ObjectsAllocatedByClass);
    VerifyDispatched(cor_profiler->ObjectReferences(0, 0, 0, nullptr), &TestCorProfiler::m_ObjectReferences);
    VerifyDispatched(cor_profiler->RootReferences(0, nullptr), &TestCorProfiler::m_RootReferences);
    VerifyDispatched(cor_profiler->RootReferences2(0, nullptr, nullptr, nullptr, nullptr),
                     &TestCorProfiler::m_RootReferences2);
    VerifyDispatched(cor_profiler->ConditionalWeakTableElementReferences(0, nullptr, nullptr, nullptr),
                     &TestCorProfiler::m_ConditionalWeakTableElementReferences);
    VerifyDispatched(cor_profiler->FinalizeableObjectQueued(0, 0), &TestCorProfiler::m_FinalizeableObjectQueued);
    VerifyDispatched(cor_profiler->HandleCreated(0, 0), &TestCorProfiler::m_HandleCreated);
    VerifyDispatched(cor_profiler->HandleDestroyed(0), &TestCorProfiler::m_HandleDestroyed);
}

TEST_F(CorProfilerCallbackTest, ExceptionAndRuntimeCallbacks)
{
    VerifyDispatched(cor_profiler->ExceptionThrown(0), &TestCorProfiler::m_ExceptionThrown);
    VerifyDispatched(cor_profiler->ExceptionSearchFunctionEnter(0), &TestCorProfiler::m_ExceptionSearchFunctionEnter);
    VerifyDispatched(cor_profiler->ExceptionSearchFunctionLeave(), &TestCorProfiler::m_ExceptionSearchFunctionLeave);
    VerifyDispatched(cor_profiler->ExceptionSearchFilterEnter(0), &TestCorProfiler::m_ExceptionSearchFilterEnter);
    VerifyDispatched(cor_profiler->ExceptionSearchFilterLeave(), &TestCorProfiler::m_ExceptionSearchFilterLeave);
    VerifyDispatched(cor_profiler->ExceptionSearchCatcherFound(0), &TestCorProfiler::m_ExceptionSearchCatcherFound);
    VerifyDispatched(cor_profiler->ExceptionOSHandlerEnter(0), &TestCorProfiler::m_ExceptionOSHandlerEnter);
    VerifyDispatched(cor_profiler->ExceptionOSHandlerLeave(0), &TestCorProfiler::m_ExceptionOSHandlerLeave);
    VerifyDispatched(cor_profiler->ExceptionUnwindFunctionEnter(0), &TestCorProfiler::m_ExceptionUnwindFunctionEnter);
    VerifyDispatched(cor_profiler->ExceptionUnwindFunctionLeave(), &TestCorProfiler::m_ExceptionUnwindFunctionLeave);
    VerifyDispatched(cor_profiler->ExceptionUnwindFinallyEnter(0), &TestCorProfiler::m_ExceptionUnwindFinallyEnter);
    VerifyDispatched(cor_profiler->ExceptionUnwindFinallyLeave(), &TestCorProfiler::m_ExceptionUnwindFinallyLeave);
    VerifyDispatched(cor_profiler->ExceptionCatcherEnter(0, 0), &TestCorProfiler::m_ExceptionCatcherEnter);
    VerifyDispatched(cor_profiler->ExceptionCatcherLeave(), &TestCorProfiler::m_ExceptionCatcherLeave);
    VerifyDispatched(cor_profiler->ExceptionCLRCatcherFound(), &TestCorProfiler::m_ExceptionCLRCatcherFound);
    VerifyDispatched(cor_profiler->ExceptionCLRCatcherExecute(), &TestCorProfiler::m_ExceptionCLRCatcherExecute);

    VerifyDispatched(cor_profiler->RuntimeSuspendStarted(COR_PRF_SUSPEND_FOR_PROFILER),
                     &TestCorProfiler::m_RuntimeSuspendStarted);
    VerifyDispatched(cor_profiler->RuntimeSuspendFinished(), &TestCorProfiler::m_RuntimeSuspendFinished);
    VerifyDispatched(cor_profiler->RuntimeSuspendAborted(), &TestCorProfiler::m_RuntimeSuspendAborted);
    VerifyDispatched(cor_profiler->RuntimeResumeStarted(), &TestCorProfiler::m_RuntimeResumeStarted);
    VerifyDispatched(cor_profiler->RuntimeResumeFinished(), &TestCorProfiler::m_RuntimeResumeFinished);
    VerifyDispatched(cor_profiler->RuntimeThreadSuspended(0), &TestCorProfiler::m_RuntimeThreadSuspended);
    VerifyDispatched(cor_profiler->RuntimeThreadResumed(0), &TestCorProfiler::m_RuntimeThreadResumed);

    VerifyDispatched(cor_profiler->RemotingClientInvocationStarted(),
                     &TestCorProfiler::m_RemotingClientInvocationStarted);
    VerifyDispatched(cor_profiler->RemotingClientSendingMessage(nullptr, FALSE),
                     &TestCorProfiler::m_RemotingClientSendingMessage);
    VerifyDispatched(cor_profiler->RemotingClientReceivingReply(nullptr, FALSE),
                     &TestCorProfiler::m_RemotingClientReceivingReply);
    VerifyDispatched(cor_profiler->RemotingClientInvocationFinished(),
                     &TestCorProfiler::m_RemotingClientInvocationFinished);
    VerifyDispatched(cor_profiler->RemotingServerReceivingMessage(nullptr, FALSE),
                     &TestCorProfiler::m_RemotingServerReceivingMessage);
    VerifyDispatched(cor_profiler->RemotingServerInvocationStarted(),
                     &TestCorProfiler::m_RemotingServerInvocationStarted);
    VerifyDispatched(cor_profiler->RemotingServerInvocationReturned(),
                     &TestCorProfiler::m_RemotingServerInvocationReturned);
    VerifyDispatched(cor_profiler->RemotingServerSendingReply(nullptr, FALSE),
                     &TestCorProfiler::m_RemotingServerSendingReply);

    VerifyDispatched(cor_profiler->EventPipeProviderCreated(0), &TestCorProfiler::m_EventPipeProviderCreated);
    VerifyDispatched(cor_profiler->EventPipeEventDelivered(0, 0, 0, 0, NULL, 0, NULL, NULL, NULL, 0, 0, nullptr),
                     &TestCorProfiler::m_EventPipeEventDelivered);
}

TEST_F(CorProfilerCallbackTest, ReJitAndDynamicMethodCallbacks)
{
    VerifyDispatched(cor_profiler->ReJITCompilationStarted(0, 0, FALSE), &TestCorProfiler::m_ReJITCompilationStarted);
    VerifyDispatched(cor_profiler->GetReJITParameters(0, mdMethodDefNil, nullptr),
                     &TestCorProfiler::m_GetReJITParameters);
    VerifyDispatched(cor_profiler->ReJITCompilationFinished(0, 0, S_OK, FALSE),
                     &TestCorProfiler::m_ReJITCompilationFinished);
    VerifyDispatched(cor_profiler->ReJITError(0, mdMethodDefNil, 0, S_OK), &TestCorProfiler::m_ReJITError);

    VerifyDispatched(cor_profiler->DynamicMethodJITCompilationStarted(0, true, NULL, 0),
                     &TestCorProfiler::m_DynamicMethodJITCompilationStarted);
    VerifyDispatched(cor_profiler->DynamicMethodJITCompilationFinished(0, S_OK, false),
                     &TestCorProfiler::m_DynamicMethodJITCompilationFinished);
    VerifyDispatched(cor_profiler->DynamicMethodUnloaded(0), &TestCorProfiler::m_DynamicMethodUnloaded);
}

#ifdef _WIN32 // Instrumentation Verification is only supported on Windows

class RuntimeCorProfilerInfo : public TestCorProfilerInfo
{
public:
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override
    {
        if (riid != __uuidof(ICorProfilerInfo4))
        {
            return E_NOINTERFACE;
        }

        *ppvObject = this;
        AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetEventMask(DWORD* pdwEvents) override
    {
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetEventMask(DWORD dwEvents) override
    {
        return S_OK;
    }
};

class RuntimeFunctionControl : public ICorProfilerFunctionControl
{
public:
    ULONG m_Ref = 1;

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override
    {
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override
    {
        return ++m_Ref;
    }
    ULONG STDMETHODCALLTYPE Release() override
    {
        return --m_Ref;
    }
    HRESULT STDMETHODCALLTYPE SetCodegenFlags(DWORD flags) override
    {
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetILFunctionBody(ULONG cbNewILMethodHeader, LPCBYTE pbNewILMethodHeader) override
    {
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetILInstrumentedCodeMap(ULONG cILMapEntries, COR_IL_MAP rgILMapEntries[]) override
    {
        return S_OK;
    }
};

TEST_F(CorProfilerCallbackTest, InstrumentationVerificationKeepsInterfacesAlive)
{
    EnvironmentVariable write_to_disk(WStr("DD_WRITE_INSTRUMENTATION_TO_DISK"), WStr("1"));
    EnvironmentVariable log_directory(WStr("DD_TRACE_LOG_DIRECTORY"),
                                      ::shared::ToWSTRING(::testing::TempDir() + "InstrumentationVerificationTest"));

    RuntimeCorProfilerInfo runtime_info;
    ASSERT_EQ(S_OK, cor_profiler->Initialize(&runtime_info));

    IUnknown* tracer_info = test_instance_profiler2->m_InitializeCorProfilerInfo;
    EXPECT_EQ(&runtime_info, test_instance_profiler1->m_InitializeCorProfilerInfo);

    // The wrapper isn't initialized until a profiler queries it, which the Continuous Profiler never does
    EXPECT_EQ(S_OK, cor_profiler->ModuleLoadFinished(0, S_OK));

    // Probing for an interface must not destroy the wrapper
    IUnknown* probe = nullptr;
    ASSERT_EQ(S_OK, tracer_info->QueryInterface(__uuidof(ICorProfilerInfo4), (void**) &probe));
    ASSERT_EQ(ULONG{1}, probe->Release());

    // The runtime still uses its function control after GetReJITParameters returns
    RuntimeFunctionControl function_control;
    EXPECT_EQ(S_OK, cor_profiler->GetReJITParameters(0, mdMethodDefNil, &function_control));
    EXPECT_EQ(ULONG{1}, function_control.m_Ref);

    // What remains is the runtime's own reference and the ICorProfilerInfo4 that the loader never releases
    cor_profiler.reset();
    EXPECT_EQ(ULONG{2}, runtime_info.m_Ref);
}

#endif
