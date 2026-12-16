// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "gtest/gtest.h"

#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <link.h>
#include <pthread.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/socket.h>
#include <unistd.h>

#include <cstdlib>

#include "shared/src/native-src/dd_filesystem.hpp"

namespace WrappedFunctionsTest {
class WrappedFunctionsParametersTests : public ::testing::TestWithParam<void*>
{
};

TEST_P(WrappedFunctionsParametersTests, CheckIfFirstResolvedByDynamicLoader)
{
    auto* fn = GetParam();
    Dl_info info;
    ASSERT_NE(0, dladdr(fn, &info));
    auto filePath = fs::path(info.dli_fname);
    ASSERT_STREQ("Datadog.Linux.ApiWrapper.x64.so", filePath.filename().c_str());
}

INSTANTIATE_TEST_SUITE_P(
    WrappedFunctionsTest,
    WrappedFunctionsParametersTests,
    ::testing::Values(
#ifdef DD_ALPINE
        (void*)::pthread_create,
        (void*)::pthread_attr_init,
        (void*)::pthread_getattr_default_np,
        (void*)::pthread_setattr_default_np,
        // Remove the wrapping around fork because in Universal this cause deadlock on 
        // debian stretch slim
        // In debian stretch slim, it's impossible to install gdb and other tools to
        // investigate the deadlock.
        // Since this wrapping was done for safety but no actual issue, we remove it for now.
        // But we leave the code for documentation or if we need to reactivate it.
        // (void*)::fork,
#endif
        (void*)::dl_iterate_phdr,
        (void*)::dlopen,
        (void*)::dladdr,
        (void*)::accept,
        (void*)::accept4,
        (void*)::recv,
        (void*)::recvfrom,
        (void*)::recvmsg,
        (void*)::recvmmsg,
        (void*)::connect,
        (void*)::send,
        (void*)::sendto,
        (void*)::sendmsg,
        (void*)::open,
        (void*)::openat,
        (void*)::read,
        (void*)::write,
        (void*)::pread,
        (void*)::pwrite,
        // Use dlsym instead of (void*)::symbol because on glibc < 2.33,
        // stat/lstat/fstatat are inline functions (calling __xstat etc.),
        // so (void*)::stat would resolve to a local inline, not our wrapper.
        dlsym(RTLD_DEFAULT, "stat"),
        dlsym(RTLD_DEFAULT, "lstat"),
        dlsym(RTLD_DEFAULT, "fstat"),
        dlsym(RTLD_DEFAULT, "fstatat"),
        dlsym(RTLD_DEFAULT, "__xstat"),
        dlsym(RTLD_DEFAULT, "__lxstat"),
        dlsym(RTLD_DEFAULT, "__fxstat"),
        dlsym(RTLD_DEFAULT, "__fxstatat"),
        // Large-file (*64) variants: the .NET runtime is compiled with
        // _FILE_OFFSET_BITS=64, so it references these symbols rather than the
        // un-suffixed ones. They are exported unconditionally (the universal
        // binary is built on musl but must cover glibc consumers), so they are
        // verified on every platform.
        dlsym(RTLD_DEFAULT, "open64"),
        dlsym(RTLD_DEFAULT, "openat64"),
        dlsym(RTLD_DEFAULT, "pread64"),
        dlsym(RTLD_DEFAULT, "pwrite64"),
        dlsym(RTLD_DEFAULT, "__xstat64"),
        dlsym(RTLD_DEFAULT, "__lxstat64"),
        dlsym(RTLD_DEFAULT, "__fxstat64"),
        dlsym(RTLD_DEFAULT, "__fxstatat64"),
        // Fortified (_FORTIFY_SOURCE) entry points. Applications compiled with
        // -D_FORTIFY_SOURCE bind read/pread/open/openat to these instead of the
        // plain symbols. Exported unconditionally for the same universal-binary
        // reason as the *64 variants above.
        dlsym(RTLD_DEFAULT, "__read_chk"),
        dlsym(RTLD_DEFAULT, "__pread_chk"),
        dlsym(RTLD_DEFAULT, "__pread64_chk"),
        dlsym(RTLD_DEFAULT, "__open_2"),
        dlsym(RTLD_DEFAULT, "__open64_2"),
        dlsym(RTLD_DEFAULT, "__openat_2"),
        dlsym(RTLD_DEFAULT, "__openat64_2")));

// glibc-built libraries call the *64 symbols, also on musl, where recent
// versions do not export them: the wrapper must still reach the real function.
TEST(WrappedFunctionsTest, CallLargeFileFunctions)
{
    using open64_t = int (*)(const char*, int, ...);
    auto open64Fn = (open64_t)dlsym(RTLD_DEFAULT, "open64");
    ASSERT_NE(nullptr, open64Fn);
    int fd = open64Fn("/proc/self/exe", O_RDONLY);
    ASSERT_GE(fd, 0);
    close(fd);

    using xstat64_t = int (*)(int, const char*, struct stat*);
    auto xstat64Fn = (xstat64_t)dlsym(RTLD_DEFAULT, "__xstat64");
    ASSERT_NE(nullptr, xstat64Fn);
#if defined(__x86_64__)
    int statVersion = 1; // glibc _STAT_VER_LINUX on x86_64 (musl ignores it)
#else
    int statVersion = 0;
#endif
    struct stat buf = {};
    ASSERT_EQ(0, xstat64Fn(statVersion, "/proc/self/exe", &buf));
    ASSERT_TRUE(S_ISREG(buf.st_mode));
}

// getFolder is the wrapper helper used to locate dd-dotnet next to the wrapper library.
// Its result is freed by the caller, so it must be NULL or heap memory.
using getFolder_t = char* (*)(const char*);

TEST(WrappedFunctionsTest, GetFolderReturnsNullForBareFilename)
{
    auto getFolderFn = (getFolder_t)dlsym(RTLD_DEFAULT, "getFolder");
    ASSERT_NE(nullptr, getFolderFn);
    ASSERT_EQ(nullptr, getFolderFn("Datadog.Linux.ApiWrapper.x64.so"));
}

TEST(WrappedFunctionsTest, GetFolderReturnsCallerOwnedFolder)
{
    auto getFolderFn = (getFolder_t)dlsym(RTLD_DEFAULT, "getFolder");
    ASSERT_NE(nullptr, getFolderFn);

    const char* path = "/opt/datadog/linux-x64/Datadog.Linux.ApiWrapper.x64.so";
    char* folder = getFolderFn(path);
    ASSERT_NE(nullptr, folder);
    ASSERT_NE(path, folder);
    ASSERT_STREQ("/opt/datadog/linux-x64", folder);
    free(folder);

    folder = getFolderFn("/Datadog.Linux.ApiWrapper.x64.so");
    ASSERT_NE(nullptr, folder);
    ASSERT_STREQ("", folder);
    free(folder);
}

} // namespace WrappedFunctionsTest
