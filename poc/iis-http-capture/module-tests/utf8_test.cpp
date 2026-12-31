#include <gtest/gtest.h>
#include "utf8.h"

using capture::DecodeUtf8Lossy;
static const char* R = "\xEF\xBF\xBD";

TEST(Utf8, ValidTextIsUnchanged)
{
    bool lossy = true;
    EXPECT_EQ(DecodeUtf8Lossy("plain \xC3\xA9 \xE2\x82\xAC \xF0\x9F\x98\x80", &lossy), "plain \xC3\xA9 \xE2\x82\xAC \xF0\x9F\x98\x80");
    EXPECT_FALSE(lossy);
}

TEST(Utf8, InvalidByteBecomesReplacement)
{
    bool lossy = false;
    EXPECT_EQ(DecodeUtf8Lossy("a\xFF" "b", &lossy), std::string("a") + R + "b");
    EXPECT_TRUE(lossy);
}

TEST(Utf8, CharacterCutAtTheCapBecomesOneReplacement)
{
    bool lossy = false;
    // Euro sign E2 82 AC cut after two bytes
    EXPECT_EQ(DecodeUtf8Lossy("ab\xE2\x82", &lossy), std::string("ab") + R);
    EXPECT_TRUE(lossy);
    lossy = false;
    EXPECT_EQ(DecodeUtf8Lossy("\xF0\x9F", &lossy), std::string(R));
    EXPECT_TRUE(lossy);
}

TEST(Utf8, OverlongSurrogateAndTooLargeAreRejected)
{
    bool lossy = false;
    EXPECT_EQ(DecodeUtf8Lossy("\xC0\x80", &lossy), std::string(R)); // overlong NUL: one replacement for the whole run
    EXPECT_TRUE(lossy);
    lossy = false;
    EXPECT_NE(DecodeUtf8Lossy("\xED\xA0\x80", &lossy).find(R), std::string::npos); // surrogate
    EXPECT_TRUE(lossy);
    lossy = false;
    EXPECT_NE(DecodeUtf8Lossy("\xF4\x90\x80\x80", &lossy).find(R), std::string::npos); // > U+10FFFF
    EXPECT_TRUE(lossy);
}

TEST(Utf8, RandomBytesGiveValidUtf8)
{
    std::string in;
    for (int i = 0; i < 1024; i++) in.push_back(static_cast<char>((i * 73 + 41) & 0xFF));
    bool lossy = false;
    std::string out = DecodeUtf8Lossy(in, &lossy);
    EXPECT_TRUE(lossy);
    bool again = true;
    EXPECT_EQ(DecodeUtf8Lossy(out, &again), out); // output is valid: decoding it again changes nothing
    EXPECT_FALSE(again);
}
