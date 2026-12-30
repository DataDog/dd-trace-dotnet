#include <gtest/gtest.h>
#include "json.h"

using capture::JsonEscape;

TEST(JsonEscape, QuoteAndBackslash)
{
    EXPECT_EQ(JsonEscape("a\"b\\c"), "a\\\"b\\\\c");
}

TEST(JsonEscape, EveryControlCharacterIsEscaped)
{
    for (int c = 0; c < 0x20; c++)
    {
        std::string in(1, static_cast<char>(c));
        std::string out = JsonEscape(in);
        ASSERT_GE(out.size(), 2u) << c;
        EXPECT_EQ(out[0], '\\') << c;
        // no raw control character survives
        for (unsigned char o : out) EXPECT_GE(o, 0x20) << c;
    }
    EXPECT_EQ(JsonEscape(std::string("\x01", 1)), "\\u0001");
    EXPECT_EQ(JsonEscape(std::string("\x1f", 1)), "\\u001f");
    EXPECT_EQ(JsonEscape("\n\r\t"), "\\n\\r\\t");
    EXPECT_EQ(JsonEscape(std::string("\0", 1)), "\\u0000");
}

TEST(JsonEscape, DelAndUtf8AreKept)
{
    EXPECT_EQ(JsonEscape("\x7f"), "\x7f");
    EXPECT_EQ(JsonEscape("caf\xC3\xA9"), "caf\xC3\xA9");
}
