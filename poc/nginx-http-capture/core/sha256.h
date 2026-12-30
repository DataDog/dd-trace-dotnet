#pragma once
#include <string>
#include <string_view>

namespace capture
{
// Lower-case hex SHA-256 of the bytes (Windows CNG). Returns an empty string on failure.
std::string Sha256Hex(std::string_view bytes);
}
