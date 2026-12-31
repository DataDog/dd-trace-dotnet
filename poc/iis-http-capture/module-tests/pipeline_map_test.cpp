#include <gtest/gtest.h>
#include "pipeline_map.h"

using capture::PipelineModeFromMap;

TEST(PipelineMap, ReadsThePoolsLine)
{
    std::string map = "# comment\r\ntester-fw=classic\r\ntester-fwi = Integrated \r\n";
    EXPECT_EQ(PipelineModeFromMap(map, "tester-fw"), "classic");
    EXPECT_EQ(PipelineModeFromMap(map, "TESTER-FWI"), "integrated");
}

TEST(PipelineMap, UnknownWhenMissingOrInvalid)
{
    EXPECT_EQ(PipelineModeFromMap("a=classic\n", "b"), "unknown");
    EXPECT_EQ(PipelineModeFromMap("a=bogus\n", "a"), "unknown");
    EXPECT_EQ(PipelineModeFromMap("", "a"), "unknown");
    EXPECT_EQ(PipelineModeFromMap("a=classic", ""), "unknown");
}

TEST(PipelineMap, LastLineWithoutNewlineIsRead)
{
    EXPECT_EQ(PipelineModeFromMap("x=integrated\na=classic", "a"), "classic");
}
