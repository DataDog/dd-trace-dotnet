#include <gtest/gtest.h>
#include "rule.h"

using namespace capture;

static const char* kFull = R"({"rule_id":"poc-1","enabled":true,"expires_at":"2026-12-31T23:59:59Z",
 "path_prefix":"/api/","status_min":400,"max_body_bytes":1024,"max_records":50,"mask_headers":["Authorization","X-Secret"]})";

TEST(Rule, ParsesAFullRule)
{
    std::string err;
    auto r = ParseRule(kFull, &err);
    ASSERT_TRUE(r) << err;
    EXPECT_EQ(r->rule_id, "poc-1");
    EXPECT_TRUE(r->enabled);
    EXPECT_EQ(r->path_prefix, "/api/");
    EXPECT_EQ(r->status_min, 400);
    EXPECT_EQ(r->max_body_bytes, 1024u);
    EXPECT_EQ(r->max_records, 50u);
    ASSERT_EQ(r->mask_headers.size(), 2u);
    EXPECT_EQ(r->mask_headers[0], "authorization"); // lower-cased
    ASSERT_TRUE(r->expires_at_ms);
    EXPECT_EQ(*r->expires_at_ms, *ParseIsoUtc("2026-12-31T23:59:59Z"));
}

TEST(Rule, DefaultsApplyToAMinimalRule)
{
    auto r = ParseRule(R"({"rule_id":"x"})", nullptr);
    ASSERT_TRUE(r);
    EXPECT_TRUE(r->enabled);
    EXPECT_EQ(r->path_prefix, "/");
    EXPECT_EQ(r->max_body_bytes, 65536u);
    EXPECT_EQ(r->mask_headers, (std::vector<std::string>{"authorization", "cookie", "set-cookie", "proxy-authorization"}));
    EXPECT_FALSE(r->expires_at_ms);
}

TEST(Rule, BodyCapIsClampedTo64KiB)
{
    auto r = ParseRule(R"({"rule_id":"x","max_body_bytes":10000000})", nullptr);
    ASSERT_TRUE(r);
    EXPECT_EQ(r->max_body_bytes, 65536u);
}

TEST(Rule, InvalidInputIsRejectedWithAMessage)
{
    const char* bad[] = {
        "", "not json", "[]", R"({"rule_id":"x")", R"({"rule_id":"x"} trailing)", R"({"enabled":true})",
        R"({"rule_id":""})", R"({"rule_id":"x","enabled":"yes"})", R"({"rule_id":"x","expires_at":"tomorrow"})",
        R"({"rule_id":"x","expires_at":"2026-02-30T00:00:00Z"})", R"({"rule_id":"x","path_prefix":"api"})",
        R"({"rule_id":"x","status_min":-1})", R"({"rule_id":"x","status_min":4.5})", R"({"rule_id":"x","max_records":0})",
        R"({"rule_id":"x","mask_headers":"cookie"})", R"({"rule_id":"x","nested":{"a":1}})"};
    for (const char* b : bad)
    {
        std::string err;
        EXPECT_FALSE(ParseRule(b, &err)) << b;
        EXPECT_FALSE(err.empty()) << b;
    }
}

TEST(Rule, ActiveOnlyWhenEnabledAndNotExpired)
{
    Rule r;
    r.rule_id = "x";
    EXPECT_TRUE(RuleActive(r, 1000));
    r.enabled = false;
    EXPECT_FALSE(RuleActive(r, 1000));
    r.enabled = true;
    r.expires_at_ms = 5000;
    EXPECT_TRUE(RuleActive(r, 4999));
    EXPECT_FALSE(RuleActive(r, 5000)); // expired at the expiry instant
    EXPECT_FALSE(RuleActive(r, 9000));
}

TEST(Rule, ReloadDecisionOnModificationTime)
{
    EXPECT_FALSE(ShouldCheckRuleFile(1999, 0));
    EXPECT_TRUE(ShouldCheckRuleFile(2000, 0));
    EXPECT_FALSE(ShouldReloadRule(100, 100));
    EXPECT_TRUE(ShouldReloadRule(101, 100));
}

TEST(Rule, IsoTimeRoundTrips)
{
    EXPECT_EQ(*ParseIsoUtc("1970-01-01T00:00:00Z"), 0);
    EXPECT_EQ(*ParseIsoUtc("2000-03-01T00:00:00Z"), 951868800000LL);
    EXPECT_EQ(*ParseIsoUtc("2026-12-30T10:00:00.123Z"), *ParseIsoUtc("2026-12-30T10:00:00Z") + 123);
    EXPECT_EQ(FormatIsoUtc(*ParseIsoUtc("2026-12-30T10:00:00.123Z")), "2026-12-30T10:00:00.123Z");
    EXPECT_EQ(FormatIsoUtc(0), "1970-01-01T00:00:00.000Z");
    EXPECT_FALSE(ParseIsoUtc("2026-12-30 10:00:00Z"));
}
