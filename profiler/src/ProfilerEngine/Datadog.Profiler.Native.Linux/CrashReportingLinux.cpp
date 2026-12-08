// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "CrashReportingLinux.h"

#include <algorithm>
#include <cstdint>
#include <dirent.h>
#include <memory>
#include <string>
#include <vector>

#include "FfiHelper.h"
#include <fstream>
#include <libunwind-ptrace.h>
#include <libunwind.h>
#include <map>
#include <sstream>
#include <string.h>
#include <sys/ptrace.h>
#include <sys/wait.h>

extern "C"
{
#include "datadog/common.h"
#include "datadog/crashtracker.h"
#include "datadog/profiling.h"
}

#include <shared/src/native-src/dd_filesystem.hpp>

CrashReporting* CrashReporting::Create(int32_t pid)
{
    auto crashReporting = new CrashReportingLinux(pid);
    return (CrashReporting*)crashReporting;
}

CrashReportingLinux::CrashReportingLinux(int32_t pid) :
    CrashReporting(pid)
{
}

CrashReportingLinux::~CrashReportingLinux()
{
    if (_addressSpace != nullptr)
    {
        unw_destroy_addr_space(_addressSpace);
    }
}

int32_t CrashReportingLinux::Initialize()
{
    auto result = CrashReporting::Initialize();

    if (result == 0)
    {
        _addressSpace = unw_create_addr_space(&_UPT_accessors, 0);

        if (_addressSpace == nullptr)
        {
            return 999;
        }

        auto mappings = GetMappings();
        _modules = GetModules(mappings);

        // Attach all the mappings, to find which one contains the fault address. Same file name and content as in
        // the libdatadog crashtracker reports: the backend crash diagnosis reads this file (libdatadog RFC 0014).
        // Best effort: the report is still sent without the mappings (for example if a path is not valid UTF-8).
        std::vector<ddog_CharSlice> lines;
        lines.reserve(mappings.size());
        for (auto const& mapping : mappings)
        {
            lines.push_back(libdatadog::to_char_slice(mapping));
        }

        // "/proc/self/maps" is only the name in the report: the lines come from /proc/<pid>/maps (GetMappings).
        auto attachResult = ddog_crasht_CrashInfoBuilder_with_file_and_contents(
            &_builder, libdatadog::to_char_slice("/proc/self/maps"), {lines.data(), lines.size()});

        if (attachResult.tag != DDOG_VOID_RESULT_OK)
        {
            ddog_Error_drop(&attachResult.err);
        }
    }

    return result;
}

int32_t CrashReportingLinux::CrashProcess()
{
    // A fault at a known unmapped address above 4 GiB: the NativeCrash artifact test checks sig_info.si_addr.
    // The address is canonical on x64: else the fault is a general protection fault, reported without address.
    // The fault happens on the calling thread, which must be a thread that the CLR knows: NativeCrash calls this from
    // managed code. On a thread that it does not know, .NET 6 and 7 crash again before they start createdump, because
    // EESocketCleanupHelper uses GetThread(), null there.
    *reinterpret_cast<volatile char*>(0x0000123456789000) = 0;
    return 0; // If we get there, we failed to crash
}

const ModuleInfo* CrashReportingLinux::FindModule(uintptr_t ip)
{
    for (auto const& module : _modules)
    {
        if (ip >= module.startAddress && ip < module.endAddress)
        {
            return &module;
        }
    }

    return nullptr;
}

// The lines of /proc/<pid>/maps
std::vector<std::string> CrashReportingLinux::GetMappings()
{
    std::vector<std::string> mappings;
    std::ifstream mapsFile("/proc/" + std::to_string(_pid) + "/maps", std::ifstream::in);
    std::string line;

    while (std::getline(mapsFile, line))
    {
        mappings.push_back(std::move(line));
    }

    return mappings;
}

std::vector<ModuleInfo> CrashReportingLinux::GetModules(std::vector<std::string> const& mappings)
{
    std::vector<ModuleInfo> modules;
    std::map<std::string, uintptr_t> moduleBaseAddresses;

    for (auto const& line : mappings)
    {
        std::istringstream iss(line);
        std::string addressRange, permissions, offset, dev, inode;
        std::string path;

        iss >> addressRange >> permissions >> offset >> dev >> inode;
        std::getline(iss, path); // Skip whitespace at the start

        // Trim path
        path.erase(path.begin(), std::find_if(path.begin(), path.end(), [](int ch) {
                       return !std::isspace(ch);
                   }));

        if (path.empty())
        {
            continue;
        }

        size_t dashPos = addressRange.find('-');

        if (dashPos == std::string::npos)
        {
            continue;
        }

        auto startStr = std::string_view(addressRange).substr(0, dashPos);
        auto endStr = std::string_view(addressRange).substr(dashPos + 1);
        uintptr_t start = std::stoull(startStr.data(), nullptr, 16);
        uintptr_t end = std::stoull(endStr.data(), nullptr, 16);

        // Get the base address of the module if we have it, otherwise add it
        auto it = moduleBaseAddresses.find(path);
        uintptr_t baseAddress;

        if (it != moduleBaseAddresses.end())
        {
            baseAddress = it->second;
        }
        else
        {
            baseAddress = start;
            moduleBaseAddresses[path] = baseAddress;
        }

        auto buildId = BuildId::From(path.data());
        modules.push_back(ModuleInfo{ start, end, baseAddress, std::move(path), std::move(buildId) });
    }

    return modules;
}

std::vector<StackFrame> CrashReportingLinux::GetThreadFrames(int32_t tid, ResolveManagedCallstack resolveManagedCallstack, void* context)
{
    std::vector<StackFrame> frames;

    auto libunwindContext = _UPT_create(tid);

    unw_cursor_t cursor;

    auto result = unw_init_remote(&cursor, _addressSpace, libunwindContext);

    if (result != 0)
    {
        return frames;
    }

    // Get the managed callstack
    ResolveMethodData* managedCallstack;
    int32_t numberOfManagedFrames;

    auto resolved = resolveManagedCallstack(tid, context, &managedCallstack, &numberOfManagedFrames);

    std::vector<StackFrame> managedFrames;

    if (resolved == 0 && numberOfManagedFrames > 0)
    {
        managedFrames.reserve(numberOfManagedFrames);

        for (int i = 0; i < numberOfManagedFrames; i++)
        {
            auto const& managedFrame = managedCallstack[i];

            StackFrame stackFrame;
            stackFrame.ip = managedFrame.ip;
            stackFrame.sp = managedFrame.sp;
            stackFrame.method = std::string(managedFrame.symbolName);
            stackFrame.moduleAddress = managedFrame.moduleAddress;
            stackFrame.symbolAddress = managedFrame.symbolAddress;
            stackFrame.isSuspicious = managedFrame.isSuspicious;

            managedFrames.push_back(std::move(stackFrame));
        }
    }

    unw_word_t ip;
    unw_word_t sp;

    // Walk the stack
    do
    {
        unw_get_reg(&cursor, UNW_REG_IP, &ip);
        unw_get_reg(&cursor, UNW_REG_SP, &sp);

        StackFrame stackFrame{};
        stackFrame.ip = ip;
        stackFrame.sp = sp;
        stackFrame.isSuspicious = false;


        auto* module = FindModule(ip);
        if (module != nullptr)
        {
            stackFrame.moduleAddress = module->baseAddress;

            bool hasName = false;

            unw_proc_info_t procInfo;
            result = unw_get_proc_info(&cursor, &procInfo);

            if (result == 0)
            {
                stackFrame.symbolAddress = procInfo.start_ip;

                ResolveMethodData methodData;
                unw_word_t offset;
                result = unw_get_proc_name(&cursor, methodData.symbolName, sizeof(methodData.symbolName), &offset);

                if (result == 0)
                {
                    stackFrame.method = std::string(methodData.symbolName);
                    hasName = true;

                    auto demangleResult = ddog_crasht_demangle(libdatadog::to_char_slice(stackFrame.method), DDOG_CRASHT_DEMANGLE_OPTIONS_COMPLETE);

                    if (demangleResult.tag == DDOG_STRING_WRAPPER_RESULT_OK)
                    {
                        auto stringWrapper = demangleResult.ok;

                        if (stringWrapper.message.len > 0)
                        {
                            stackFrame.method = std::string((char*)stringWrapper.message.ptr, stringWrapper.message.len);
                        }
                        ddog_StringWrapper_drop(&demangleResult.ok);
                    }
                    else
                    {
                        SetLastError(demangleResult.err);
                    }
                }
            }

            if (!hasName)
            {
                std::ostringstream unknownModule;
                unknownModule << module->path << "!<unknown>+" << std::hex << (ip - module->baseAddress);
                stackFrame.method = unknownModule.str();
            }

            stackFrame.isSuspicious = false;

            stackFrame.buildId = module->build_id;
            stackFrame.modulePath = module->path;

            fs::path modulePath(module->path);

            if (modulePath.has_filename())
            {
                const auto moduleFilename = modulePath.stem().string();

                if ((moduleFilename.rfind("Datadog", 0) == 0 && stackFrame.method != "dd_pthread_entry")
                    || moduleFilename == "libdatadog"
                    || moduleFilename == "datadog"
                    || moduleFilename == "libddwaf"
                    || moduleFilename == "ddwaf" )
                {
                    stackFrame.isSuspicious = true;
                }
            }
        }
        else
        {
            stackFrame.method = "<unknown>";
        }

        frames.push_back(std::move(stackFrame));

    } while (unw_step(&cursor) > 0);

    _UPT_destroy(libunwindContext);

    return MergeFrames(frames, managedFrames);
}

std::vector<std::pair<int32_t, std::string>> CrashReportingLinux::GetThreads()
{
    DIR* proc_dir;
    char dirname[256];

    std::string pidPath = (_pid == -1) ? "self" : std::to_string(_pid);
    snprintf(dirname, sizeof(dirname), "/proc/%s/task", pidPath.c_str());

    proc_dir = opendir(dirname);

    std::vector<std::pair<int32_t, std::string>> threads;

    if (proc_dir != nullptr)
    {
        threads.reserve(512);

        /* /proc available, iterate through tasks... */
        struct dirent* entry;
        while ((entry = readdir(proc_dir)) != nullptr)
        {
            if (entry->d_name[0] == '.')
                continue;
            auto threadId = atoi(entry->d_name);
            auto threadName = GetThreadName(threadId);
            threads.push_back(std::make_pair(threadId, std::move(threadName)));
        }

        closedir(proc_dir);
    }

    return threads;
}

std::string CrashReportingLinux::GetThreadName(int32_t tid)
{
    char path[256];
    snprintf(path, sizeof(path), "/proc/%d/task/%d/comm", _pid, tid);
    std::ifstream commFile(path);
    if (!commFile.is_open())
    {
        return "";
    }

    std::string threadName;
    std::getline(commFile, threadName);
    commFile.close();
    return threadName;
}