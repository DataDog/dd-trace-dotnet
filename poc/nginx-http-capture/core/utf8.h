#pragma once
#include <string>
#include <string_view>

namespace capture
{
// Decodes bytes as UTF-8. Every invalid or incomplete sequence (overlong forms, surrogates,
// code points above U+10FFFF, a character cut at the end of the input) is replaced by one
// U+FFFD per offending byte run; *lossy is set when at least one replacement was made.
// The result is always valid UTF-8.
std::string DecodeUtf8Lossy(std::string_view bytes, bool* lossy);
}
