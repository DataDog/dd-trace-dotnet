#include "ProfilerMockedInterface.h"
#include "ScopedSampleValuesCount.h"

namespace
{
// Provide safe empty default values for const-reference return types on NiceMock<MockConfiguration>
// and NiceMock<MockMetadataProvider> without registering per-instance ON_CALL actions (which would
// enroll mock instances in GMock's leak detector and break death tests).
class MockDefaultValuesEnvironment : public testing::Environment
{
public:
    void SetUp() override
    {
        static const std::string emptyString;
        static const fs::path emptyPath;
        static const tags emptyTags;
        static const IMetadataProvider::metadata_t emptyMetadata;

        testing::DefaultValue<const std::string&>::Set(emptyString);
        testing::DefaultValue<const fs::path&>::Set(emptyPath);
        testing::DefaultValue<const tags&>::Set(emptyTags);
        testing::DefaultValue<const IMetadataProvider::metadata_t&>::Set(emptyMetadata);
    }

    void TearDown() override
    {
        testing::DefaultValue<const IMetadataProvider::metadata_t&>::Clear();
        testing::DefaultValue<const tags&>::Clear();
        testing::DefaultValue<const fs::path&>::Clear();
        testing::DefaultValue<const std::string&>::Clear();
    }
};

const testing::Environment* const kMockDefaultValuesEnv =
    testing::AddGlobalTestEnvironment(new MockDefaultValuesEnvironment());
} // namespace

std::vector<std::pair<std::string, std::string>> CreateCallstack(int depth)
{
    std::vector<std::pair<std::string, std::string>> result;

    for (auto i = 0; i < depth; i++)
    {
        std::ostringstream oss;
        oss << "frame_" << i;
        result.push_back(std::make_pair("module", oss.str()));
    }

    return result;
}

std::shared_ptr<Sample> CreateSample(std::string_view runtimeId, const std::vector<std::pair<std::string, std::string>>& callstack, const std::vector<std::pair<std::string, std::string>>& labels, std::int64_t value)
{
    // For now sample contains only one value `value`.
    // If we change the number of values, do not forget to change this.
    ScopedSampleValuesCount valuesCount(1);
    auto sample = std::make_shared<Sample>(runtimeId);

    for (auto& [module, frame] : callstack)
    {
        sample->AddFrame({module, frame, "", 0});
    }

    for (auto const& [name, value] : labels)
    {
        sample->AddLabel(StringLabel{name, value});
    }

    sample->SetValue(value);

    return sample;
}