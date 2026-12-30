#include <gtest/gtest.h>
#include "record.h"
#include "rf_status.h"
#include "rule.h"
#include "sha256.h"

using namespace capture;

static std::vector<std::string> kMask = Rule().mask_headers; // the default list

static CaptureSnapshot Sample()
{
    CaptureSnapshot s;
    s.timestamp_ms = *ParseIsoUtc("2026-12-30T10:00:00.123Z");
    s.rule_id = "poc-1";
    s.site_id = 1;
    s.app_pool = "CaptureTest";
    s.pipeline = "integrated";
    s.pid = 1234;
    s.request_id = "ABC";
    s.client_ip = "127.0.0.1";
    s.client_port = 50123;
    s.method = "POST";
    s.url = "/echo.ashx?x=1";
    s.version = "1.1";
    s.headers.push_back(MakeHeader("Host", "localhost", kMask));
    s.headers.push_back(MakeHeader("Authorization", "Bearer secret-token", kMask));
    s.headers_total_bytes = HeadersTotalBytes(s.method, s.url, s.version, s.headers);
    s.body = "{\"order\":42}";
    s.body_declared_size = 12;
    return s;
}

static bool Contains(const std::string& hay, const std::string& needle) { return hay.find(needle) != std::string::npos; }

TEST(Mask, ValueReplacedAndSizeKept)
{
    HeaderEntry a = MakeHeader("AUTHORIZATION", "Bearer abc", kMask);
    EXPECT_TRUE(a.masked);
    EXPECT_EQ(a.value, "<masked>");
    EXPECT_EQ(a.size, 10u);
    HeaderEntry c = MakeHeader("cookie", "a=b", kMask);
    EXPECT_TRUE(c.masked);
    EXPECT_EQ(c.size, 3u);
    HeaderEntry h = MakeHeader("Host", "localhost", kMask);
    EXPECT_FALSE(h.masked);
    EXPECT_EQ(h.value, "localhost");
    EXPECT_EQ(h.size, 9u);
    EXPECT_FALSE(MakeHeader("Authorization-X", "v", kMask).masked); // exact names only
}

TEST(HeadersTotal, KnownRequest)
{
    // "GET /a HTTP/1.1\r\n" = 17, "Host: x\r\n" = 9, "X-A: yz\r\n" = 9, final "\r\n" = 2
    std::vector<HeaderEntry> h = {MakeHeader("Host", "x", kMask), MakeHeader("X-A", "yz", kMask)};
    EXPECT_EQ(HeadersTotalBytes("GET", "/a", "1.1", h), 17u + 9u + 9u + 2u);
}

TEST(HeadersTotal, MaskedHeaderCountsItsOriginalSize)
{
    std::vector<HeaderEntry> h = {MakeHeader("Authorization", "0123456789", kMask)};
    EXPECT_EQ(HeadersTotalBytes("GET", "/", "1.1", h), 16u + (13u + 2u + 10u + 2u) + 2u);
}

TEST(Sha256, KnownVectors)
{
    EXPECT_EQ(Sha256Hex(""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    EXPECT_EQ(Sha256Hex("abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
}

TEST(RequestFilteringReason, MapsKnownStatusesOnly)
{
    for (auto sub : {5, 6, 7, 8, 14, 15, 19}) EXPECT_TRUE(RequestFilteringReason(404, static_cast<unsigned short>(sub))) << sub;
    EXPECT_EQ(*RequestFilteringReason(404, 7), "file_extension_denied");
    EXPECT_EQ(*RequestFilteringReason(404, 6), "verb_denied");
    EXPECT_EQ(*RequestFilteringReason(413, 1), "content_length_too_large");
    EXPECT_EQ(*RequestFilteringReason(431, 0), "header_too_large"); // headerLimits, observed live
    EXPECT_EQ(*RequestFilteringReason(431, 7), "header_too_large"); // any substatus
    EXPECT_FALSE(RequestFilteringReason(404, 10)); // not the header-limit status
    EXPECT_FALSE(RequestFilteringReason(404, 0)); // plain 404
    EXPECT_FALSE(RequestFilteringReason(404, 3));
    EXPECT_FALSE(RequestFilteringReason(200, 0));
    EXPECT_FALSE(RequestFilteringReason(413, 0));
    EXPECT_FALSE(RequestFilteringReason(500, 19));
}

TEST(Record, AcceptedRequestHasAllFields)
{
    CaptureOutcome o;
    o.status = 200;
    o.response_headers.push_back(MakeHeader("Content-Type", "text/plain", kMask));
    std::string line = BuildRecordLine(Sample(), o, kMaxLineBytes);
    ASSERT_FALSE(line.empty());
    EXPECT_EQ(line.back(), '\n');
    EXPECT_EQ(line.find('\n'), line.size() - 1); // exactly one line
    for (const char* f : {"\"message\":\"http capture: POST /echo.ashx -> 200\"", "\"timestamp\":\"2026-12-30T10:00:00.123Z\"",
                          "\"schema\":\"poc.v3\"", "\"source\":\"iis-module\"", "\"rule_id\":\"poc-1\"", "\"site_id\":1",
                          "\"app_pool\":\"CaptureTest\"", "\"pipeline\":\"integrated\"", "\"pid\":1234", "\"request_id\":\"ABC\"",
                          "\"rejected_by\":null,\"reason\":null", "\"ip\":\"127.0.0.1\"", "\"port\":50123", "\"method\":\"POST\"",
                          "\"url\":\"/echo.ashx?x=1\"", "\"version\":\"1.1\"", "\"tls\":false", "\"status_code\":200", "\"substatus\":0",
                          "\"headers_total_bytes\":", "\"headers_truncated\":false", "\"body\":\"{\\\"order\\\":42}\"",
                          "\"body_declared_size\":12", "\"body_captured_size\":12", "\"body_truncated\":false",
                          "\"body_lossy_utf8\":false", "\"body_sha256\":\"", "\"name\":\"Content-Type\""})
        EXPECT_TRUE(Contains(line, f)) << f << "\n" << line;
    EXPECT_TRUE(Contains(line, "\"name\":\"Authorization\",\"value\":\"<masked>\",\"size\":19,\"masked\":true"));
    EXPECT_FALSE(Contains(line, "secret-token"));
    EXPECT_TRUE(Contains(line, Sha256Hex(Sample().body)));
}

TEST(Record, RequestFilteringRejectionIsMarked)
{
    CaptureOutcome o;
    o.status = 404;
    o.substatus = 7;
    std::string line = BuildRecordLine(Sample(), o, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"rejected_by\":\"request_filtering\",\"reason\":\"file_extension_denied\"")) << line;
    EXPECT_TRUE(Contains(line, "\"substatus\":7"));
}

TEST(Record, ChunkedBodyHasNullDeclaredSize)
{
    auto s = Sample();
    s.body_declared_size = std::nullopt;
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"body_declared_size\":null")) << line;
    EXPECT_TRUE(Contains(line, "\"body_truncated\":false"));
}

TEST(Record, BodyCutAtTheCapIsTruncatedAndLossyWhenACharacterIsCut)
{
    auto s = Sample();
    s.body = std::string(kMaxBodyBytes - 1, 'a') + "\xC3"; // 'Ã©' cut after its first byte
    s.body_declared_size = static_cast<int64_t>(kMaxBodyBytes) + 100;
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"body_captured_size\":65536")) << line.substr(0, 200);
    EXPECT_TRUE(Contains(line, "\"body_truncated\":true"));
    EXPECT_TRUE(Contains(line, "\"body_lossy_utf8\":true"));
    EXPECT_TRUE(Contains(line, Sha256Hex(s.body))); // hash of the raw bytes
}

TEST(Record, NonUtf8BodyIsLossyWithHashOfRawBytes)
{
    auto s = Sample();
    s.body.clear();
    for (int i = 0; i < 1024; i++) s.body.push_back(static_cast<char>((i * 131 + 7) & 0xFF));
    s.body_declared_size = 1024;
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"body_lossy_utf8\":true"));
    EXPECT_TRUE(Contains(line, Sha256Hex(s.body)));
}

TEST(Record, BodySkippedOverCap)
{
    auto s = Sample();
    s.body.clear();
    s.body_skipped_over_cap = true;
    s.body_declared_size = 200000;
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"body_skipped\":\"over_cap\"")) << line;
    EXPECT_TRUE(Contains(line, "\"body_declared_size\":200000"));
    EXPECT_TRUE(Contains(line, "\"body_captured_size\":0"));
}

TEST(Record, LineOverTheLimitDropsTheBody)
{
    auto s = Sample();
    s.body = std::string(20000, '\x01'); // each byte escapes to 6 characters: 120,000 bytes of JSON
    s.body_declared_size = 20000;
    std::string full = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    ASSERT_GT(full.size(), 100000u);
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, 100000);
    ASSERT_FALSE(line.empty());
    EXPECT_LE(line.size(), 100000u);
    EXPECT_TRUE(Contains(line, "\"body_dropped\":\"line_too_large\"")) << line;
    EXPECT_TRUE(Contains(line, "\"body\":\"\""));
    EXPECT_EQ(line.back(), '\n');
}

TEST(Record, SpecialCharactersAreEscapedSoEveryLineStaysOneLine)
{
    auto s = Sample();
    s.body = "line1\nline2\r\n\"q\"\\ \x01";
    s.body_declared_size = static_cast<int64_t>(s.body.size());
    s.url = "/a\"b";
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_EQ(line.find('\n'), line.size() - 1);
    EXPECT_EQ(line.find('\r'), std::string::npos);
    EXPECT_TRUE(Contains(line, "line1\\nline2\\r\\n\\\"q\\\"\\\\ \\u0001"));
}

TEST(Record, HeaderListIsCutAt64KiB)
{
    auto s = Sample();
    s.headers.clear();
    for (int i = 0; i < 10; i++) s.headers.push_back(MakeHeader("X-H" + std::to_string(i), std::string(10000, 'v'), kMask));
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"headers_truncated\":true"));
    EXPECT_TRUE(Contains(line, "\"name\":\"X-H5\""));
    EXPECT_FALSE(Contains(line, "\"name\":\"X-H6\"")); // 6 x 10,003 bytes fit, the 7th does not
}

TEST(Record, BodyCutAtTheCapWithUnknownSizeIsTruncated)
{
    auto s = Sample();
    s.body = std::string(kMaxBodyBytes, 'a');
    s.body_declared_size = std::nullopt; // chunked
    s.body_cut_at_cap = true;
    std::string line = BuildRecordLine(s, CaptureOutcome{200, 0, {}}, kMaxLineBytes);
    EXPECT_TRUE(Contains(line, "\"body_declared_size\":null")) << line.substr(0, 300);
    EXPECT_TRUE(Contains(line, "\"body_captured_size\":65536"));
    EXPECT_TRUE(Contains(line, "\"body_truncated\":true"));
    EXPECT_FALSE(Contains(line, "body_skipped"));
}

TEST(Mask, DefaultListCoversRequestAndResponseCredentials)
{
    for (const char* n : {"Authorization", "Cookie", "Set-Cookie", "Proxy-Authorization"})
    {
        HeaderEntry h = MakeHeader(n, "secret-value", kMask);
        EXPECT_TRUE(h.masked) << n;
        EXPECT_EQ(h.value, "<masked>") << n;
        EXPECT_EQ(h.size, 12u) << n;
    }
    CaptureOutcome o;
    o.status = 200;
    o.response_headers.push_back(MakeHeader("Set-Cookie", "sid=topsecret; HttpOnly", kMask));
    std::string line = BuildRecordLine(Sample(), o, kMaxLineBytes);
    EXPECT_FALSE(Contains(line, "topsecret"));
    EXPECT_TRUE(Contains(line, "\"name\":\"Set-Cookie\",\"value\":\"<masked>\",\"size\":23,\"masked\":true"));
}
