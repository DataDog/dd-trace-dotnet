#pragma once
#include <string>
#include <string_view>

namespace capture
{
// Escapes bytes for use inside a JSON string (without the surrounding quotes).
// Quote and backslash get a backslash, \b \f \n \r \t use their short form, every other
// control character below 0x20 becomes \u00XX. Bytes >= 0x80 are copied unchanged (the
// input must already be valid UTF-8, see DecodeUtf8Lossy).
std::string JsonEscape(std::string_view bytes);
}
