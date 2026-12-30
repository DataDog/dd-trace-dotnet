#include "sha256.h"
#include <windows.h>
#include <bcrypt.h>
#include <vector>

#pragma comment(lib, "bcrypt.lib")

namespace capture
{
std::string Sha256Hex(std::string_view bytes)
{
    BCRYPT_ALG_HANDLE alg = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return {};
    std::string result;
    DWORD objLen = 0, got = 0;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&objLen), sizeof(objLen), &got, 0) == 0)
    {
        std::vector<unsigned char> obj(objLen);
        BCRYPT_HASH_HANDLE h = nullptr;
        if (BCryptCreateHash(alg, &h, obj.data(), objLen, nullptr, 0, 0) == 0)
        {
            // BCryptHashData takes a 32-bit length: feed in chunks.
            size_t off = 0;
            bool ok = true;
            while (ok && off < bytes.size())
            {
                ULONG chunk = static_cast<ULONG>(bytes.size() - off > 0x40000000u ? 0x40000000u : bytes.size() - off);
                ok = BCryptHashData(h, reinterpret_cast<PUCHAR>(const_cast<char*>(bytes.data() + off)), chunk, 0) == 0;
                off += chunk;
            }
            unsigned char digest[32];
            if (ok && BCryptFinishHash(h, digest, sizeof(digest), 0) == 0)
            {
                static const char* hex = "0123456789abcdef";
                for (unsigned char b : digest)
                {
                    result += hex[b >> 4];
                    result += hex[b & 0xF];
                }
            }
            BCryptDestroyHash(h);
        }
    }
    BCryptCloseAlgorithmProvider(alg, 0);
    return result;
}
}
