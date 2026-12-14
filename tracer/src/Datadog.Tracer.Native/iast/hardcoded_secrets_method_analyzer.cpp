#include "hardcoded_secrets_method_analyzer.h"
#include "dataflow_il_rewriter.h"
#include "iast_util.h"
#include "method_info.h"
#include "module_info.h"
#include <iterator>

namespace iast
{
namespace
{
// Logging allocates and can throw again under memory exhaustion; nothing may escape the JIT callback
template <typename... Args>
void SafeLogError(const Args&... args) noexcept
{
    try
    {
        trace::Logger::Error(args...);
    }
    catch (...)
    {
    }
}
} // namespace

HardcodedSecretsMethodAnalyzer* HardcodedSecretsMethodAnalyzer::Instance = nullptr;

HardcodedSecretsMethodAnalyzer::HardcodedSecretsMethodAnalyzer()
{
    Instance = this;
}
HardcodedSecretsMethodAnalyzer::~HardcodedSecretsMethodAnalyzer()
{
    Instance = nullptr;
}

bool HardcodedSecretsMethodAnalyzer::ProcessMethod(MethodInfo* method)
{
    if (IsFull())
    {
        return false;
    }

    try
    {
        std::vector<UserString> userStrings;
        ILRewriter* rewriter;
        HRESULT hr = method->GetILRewriter(&rewriter);
        if (SUCCEEDED(hr))
        {
            shared::WSTRING methodName;
            auto module = method->GetModuleInfo();
            for (ILInstr* pInstr = rewriter->GetILList()->m_pNext; pInstr != rewriter->GetILList();
                 pInstr = pInstr->m_pNext)
            {
                if (pInstr->m_opcode == CEE_LDSTR)
                {
                    // Retrieve String
                    auto userString = module->GetUserString(pInstr->m_Arg32);
                    if (userString.size() < 10)
                    {
                        continue;
                    }
                    if (methodName.size() == 0)
                    {
                        methodName = method->GetFullName();
                    }
                    userStrings.push_back({methodName, std::move(userString)});
                }
            }
            hr = method->CommitILRewriter(true);
        }

        AddUserStrings(std::move(userStrings));
    }
    catch (const std::exception& e)
    {
        method->CommitILRewriter(true);
        SafeLogError("HardcodedSecretsMethodAnalyzer::ProcessMethod -> Exception: ", e.what());
    }
    catch (...)
    {
        method->CommitILRewriter(true);
        SafeLogError("HardcodedSecretsMethodAnalyzer::ProcessMethod -> Unknown exception");
    }

    return false;
}

void HardcodedSecretsMethodAnalyzer::AddUserStrings(std::vector<UserString>&& userStrings)
{
    if (userStrings.empty())
    {
        return;
    }

    CSGUARD(_cs);
    size_t available = _userStrings.size() < MaxPendingUserStrings ? MaxPendingUserStrings - _userStrings.size() : 0;
    size_t count = userStrings.size() < available ? userStrings.size() : available;
    _userStrings.insert(_userStrings.end(), std::make_move_iterator(userStrings.begin()),
                        std::make_move_iterator(userStrings.begin() + count));
    bool isFull = _userStrings.size() >= MaxPendingUserStrings;
    _isFull.store(isFull, std::memory_order_relaxed);

    if (isFull && !_maxPendingUserStringsReached)
    {
        _maxPendingUserStringsReached = true;
        trace::Logger::Warn("HardcodedSecretsMethodAnalyzer -> Pending user strings limit reached (",
                            MaxPendingUserStrings, "). New strings will be discarded until they are consumed.");
    }
}

int HardcodedSecretsMethodAnalyzer::GetUserStrings(int arrSize, UserStringInterop* arr)
{
    CSGUARD(_cs);
    _deliveredUserStrings.clear();
    _deliveredUserStrings.reserve((size_t)fmin(arrSize, _userStrings.size()));
    int x = 0;
    while (x < arrSize && _userStrings.size() > 0)
    {
        _deliveredUserStrings.push_back(_userStrings.back());
        _userStrings.pop_back();
        UserString* str = &(_deliveredUserStrings[x]);
        arr[x].location = str->location.c_str();
        arr[x].value = str->value.c_str();
        x++;
    }
    _isFull.store(_userStrings.size() >= MaxPendingUserStrings, std::memory_order_relaxed);

    return x;
}

} // namespace iast