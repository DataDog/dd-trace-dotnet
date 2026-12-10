#pragma once
#include "../../../../shared/src/native-src/pal.h"
#include "method_analyzer.h"
#include <atomic>
#include <map>
#include <set>
#include "method_analyzer.h"
#include "iast_util.h"

using namespace shared;

namespace iast
{
    struct UserString
    {
        shared::WSTRING location;
        shared::WSTRING value;
    };

    struct UserStringInterop
    {
        const WCHAR* location;
        const WCHAR* value;
    };

    class HardcodedSecretsMethodAnalyzer : public MethodAnalyzer
    {
    private:
        CS _cs;
        std::vector<UserString> _userStrings;
        std::vector<UserString> _deliveredUserStrings;
        bool _maxPendingUserStringsReached = false;
        std::atomic<bool> _isFull{false};
    public:
        // Bounds memory when managed code does not drain the buffer (e.g. HardcodedSecret integration disabled)
        static constexpr size_t MaxPendingUserStrings = 20000;
        static HardcodedSecretsMethodAnalyzer* Instance;

        HardcodedSecretsMethodAnalyzer();
        virtual ~HardcodedSecretsMethodAnalyzer();

        bool ProcessMethod(MethodInfo* method) override;
        void AddUserStrings(std::vector<UserString>&& userStrings);
        bool IsFull() const { return _isFull.load(std::memory_order_relaxed); }
        int GetUserStrings(int arrSize, UserStringInterop* arr);
    };

} // namespace iast