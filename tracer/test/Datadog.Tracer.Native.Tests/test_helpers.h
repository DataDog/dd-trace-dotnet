
#pragma once
#include "../../../shared/src/native-src/com_ptr.h"
#include "../../../shared/src/native-src/string.h"
#include "../../src/Datadog.Tracer.Native/integration.h"


namespace trace {

using namespace shared;

class CLRHelperTestBase : public ::testing::Test {
 protected:
  IMetaDataDispenser* metadata_dispenser_ = nullptr;
  ComPtr<IMetaDataImport2> metadata_import_;
  ComPtr<IMetaDataEmit2> metadata_emit_;
  ComPtr<IMetaDataAssemblyImport> assembly_import_;
  ComPtr<IMetaDataAssemblyEmit> assembly_emit_;
  Version min_ver_ = Version(0, 0, 0, 0);
  Version max_ver_ = Version(USHRT_MAX, USHRT_MAX, USHRT_MAX, USHRT_MAX);
  std::vector<WSTRING> empty_sig_type_;

  void LoadMetadataDependencies() {
    ComPtr<ICLRMetaHost> metahost;
    HRESULT hr = CLRCreateInstance(CLSID_CLRMetaHost, IID_ICLRMetaHost,
                                   reinterpret_cast<void**>(metahost.GetAddressOf()));
    ASSERT_TRUE(SUCCEEDED(hr));

    ComPtr<IEnumUnknown> runtimes;
    hr = metahost->EnumerateInstalledRuntimes(runtimes.GetAddressOf());
    ASSERT_TRUE(SUCCEEDED(hr));

    ComPtr<ICLRRuntimeInfo> latest;
    while (true) {
      ComPtr<IUnknown> runtime;
      ULONG fetched = 0;
      hr = runtimes->Next(1, runtime.GetAddressOf(), &fetched);
      if (hr != S_OK || fetched == 0 || runtime.IsNull()) {
        break;
      }
      latest = runtime.As<ICLRRuntimeInfo>(IID_ICLRRuntimeInfo);
    }
    ASSERT_FALSE(latest.IsNull());

    if (metadata_dispenser_ != nullptr) {
      metadata_dispenser_->Release();
      metadata_dispenser_ = nullptr;
    }

    hr =
        latest->GetInterface(CLSID_CorMetaDataDispenser, IID_IMetaDataDispenser,
                             reinterpret_cast<void**>(&metadata_dispenser_));
    ASSERT_TRUE(SUCCEEDED(hr));

    ComPtr<IUnknown> metadataInterfaces;
    hr = metadata_dispenser_->OpenScope(WStr("Samples.ExampleLibrary.dll"),
                                        ofReadWriteMask, IID_IMetaDataImport2,
                                        metadataInterfaces.GetAddressOf());
    ASSERT_TRUE(SUCCEEDED(hr)) << "Samples.ExampleLibrary.dll was not found.";

    metadata_import_ =
        metadataInterfaces.As<IMetaDataImport2>(IID_IMetaDataImport2);
    metadata_emit_ =
        metadataInterfaces.As<IMetaDataEmit2>(IID_IMetaDataEmit);
    assembly_import_ =
        metadataInterfaces.As<IMetaDataAssemblyImport>(IID_IMetaDataAssemblyImport);
    assembly_emit_ =
        metadataInterfaces.As<IMetaDataAssemblyEmit>(IID_IMetaDataAssemblyEmit);
  }

  void SetUp() override { LoadMetadataDependencies(); }

  void TearDown() override {
    metadata_import_.Reset();
    metadata_emit_.Reset();
    assembly_import_.Reset();
    assembly_emit_.Reset();
    if (metadata_dispenser_ != nullptr) {
      metadata_dispenser_->Release();
      metadata_dispenser_ = nullptr;
    }
  }

  ~CLRHelperTestBase() override {
    if (metadata_dispenser_ != nullptr) {
      metadata_dispenser_->Release();
      metadata_dispenser_ = nullptr;
    }
  }

  static Enumerator<mdMethodDef> EnumMethods(const ComPtr<IMetaDataImport2>& metadata_import,
                                             const mdToken& parent_token)
  {
      return Enumerator<mdMethodDef>(
          [metadata_import, parent_token](HCORENUM* ptr, mdMethodDef arr[], ULONG max, ULONG* cnt) -> HRESULT {
              return metadata_import->EnumMethods(ptr, parent_token, arr, max, cnt);
          },
          [metadata_import](HCORENUM ptr) -> void { metadata_import->CloseEnum(ptr); });
  }


  FunctionInfo FunctionToTest(const WSTRING& type_name, const WSTRING& method_name) const {
    for (auto& type_def : EnumTypeDefs(metadata_import_)) {
      for (auto& method_def : EnumMethods(metadata_import_, type_def)) {
        auto target = GetFunctionInfo(metadata_import_, method_def);
        if (target.type.name != type_name) {
          continue;
        }
        if (target.name != method_name) {
          continue;
        }
        return target;
      }
    }

    return {};
  }
};
}  // namespace trace
