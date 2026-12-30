#include "utf8.h"

namespace capture
{
namespace
{
const char kReplacement[] = "\xEF\xBF\xBD";

// Returns the length of the valid sequence starting at p (1..4), or 0 if invalid.
// *truncated is set when the sequence is a valid prefix cut by the end of the input.
size_t SequenceLength(const unsigned char* p, size_t left, bool* truncated)
{
    *truncated = false;
    unsigned char c = p[0];
    if (c < 0x80) return 1;
    size_t need;
    unsigned lo = 0x80, hi = 0xBF;
    if (c >= 0xC2 && c <= 0xDF) need = 2;
    else if (c == 0xE0) { need = 3; lo = 0xA0; }
    else if (c >= 0xE1 && c <= 0xEC) need = 3;
    else if (c == 0xED) { need = 3; hi = 0x9F; }
    else if (c >= 0xEE && c <= 0xEF) need = 3;
    else if (c == 0xF0) { need = 4; lo = 0x90; }
    else if (c >= 0xF1 && c <= 0xF3) need = 4;
    else if (c == 0xF4) { need = 4; hi = 0x8F; }
    else return 0;

    for (size_t i = 1; i < need; i++)
    {
        if (i >= left) { *truncated = true; return 0; }
        unsigned char n = p[i];
        unsigned l = (i == 1) ? lo : 0x80, h = (i == 1) ? hi : 0xBF;
        if (n < l || n > h) return 0;
    }
    return need;
}
}

std::string DecodeUtf8Lossy(std::string_view bytes, bool* lossy)
{
    if (lossy) *lossy = false;
    std::string out;
    out.reserve(bytes.size());
    const unsigned char* p = reinterpret_cast<const unsigned char*>(bytes.data());
    size_t n = bytes.size(), i = 0;
    while (i < n)
    {
        bool truncated = false;
        size_t len = SequenceLength(p + i, n - i, &truncated);
        if (len > 0)
        {
            out.append(bytes.data() + i, len);
            i += len;
            continue;
        }
        if (lossy) *lossy = true;
        out += kReplacement;
        if (truncated)
        {
            i = n; // the cut character: one replacement for the whole incomplete prefix
        }
        else
        {
            i++;
            // collapse a run of stray continuation bytes into one replacement
            while (i < n && p[i] >= 0x80 && p[i] <= 0xBF) i++;
        }
    }
    return out;
}
}
