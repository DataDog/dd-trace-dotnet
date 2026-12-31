#include <gtest/gtest.h>
#include "filters.h"

using namespace capture;

TEST(Filters, PathPrefix)
{
    EXPECT_TRUE(PathMatches("/", "/anything?x=1"));
    EXPECT_TRUE(PathMatches("/api/", "/api/x"));
    EXPECT_TRUE(PathMatches("/API/", "/api/x"));          // case-insensitive
    EXPECT_FALSE(PathMatches("/api/", "/static/x"));
    EXPECT_FALSE(PathMatches("/api/", "/api"));           // shorter than the prefix
    EXPECT_FALSE(PathMatches("/api/", "/x?next=/api/y")); // the query string is not part of the path
    EXPECT_TRUE(PathMatches("/a", "/a?q"));
}

TEST(Filters, StatusMinimum)
{
    EXPECT_TRUE(StatusPasses(0, 200));
    EXPECT_FALSE(StatusPasses(400, 200));
    EXPECT_TRUE(StatusPasses(400, 400));
    EXPECT_TRUE(StatusPasses(400, 404));
    EXPECT_TRUE(StatusPasses(400, 413));
    EXPECT_FALSE(StatusPasses(400, 399));
}
