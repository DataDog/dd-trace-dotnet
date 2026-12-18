// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#include "ManagedFrameResolver.h"

#include "COMHelpers.h"
#include "HResultConverter.h"
#include "Log.h"
#include "shared/src/native-src/string.h"

#include <array>
#include <cassert>
#include <memory>

#define ARRAY_LEN(a) (sizeof(a) / sizeof((a)[0]))

#ifdef _MSC_VER
#define DD_NOINLINE __declspec(noinline)
#else
#define DD_NOINLINE __attribute__((noinline))
#endif

static void StrAppend(std::stringstream& builder, const char* str);
static void FixGenericSyntax(char* name);

bool ManagedFrameResolver::GetFunctionInfo(Method& method)
{
    // A zero capacity query gives the actual method argument count. The
    // declaring ClassID can be zero for a shared generic instantiation.
    return SUCCEEDED(_pCorProfilerInfo->GetFunctionInfo2(
        method.Id, 0, &method.Type, &method.Module, &method.Token, 0, &method.ArgumentCount, nullptr));
}

std::vector<ClassID> ManagedFrameResolver::GetMethodArguments(const Method& method)
{
    std::vector<ClassID> args(method.ArgumentCount);
    if (method.ArgumentCount != 0)
    {
        ULONG32 count = 0;
        if (FAILED(_pCorProfilerInfo->GetFunctionInfo2(method.Id, 0, nullptr, nullptr, nullptr, method.ArgumentCount, &count, args.data())) ||
            count != method.ArgumentCount)
        {
            return {};
        }
    }
    return args;
}

std::optional<ManagedFrameText> ManagedFrameResolver::Resolve(const Method& method, const std::vector<ClassID>& args, const TypeDesc* cachedType)
{
    ComPtr<IMetaDataImport2> metadata;
    if (args.size() != method.ArgumentCount || !GetMetadataApi(method.Module, method.Id, metadata))
    {
        return std::nullopt;
    }

    auto [rva, methodName, methodGenericParameters, typeToken] = GetMethodName(metadata.Get(), method.Token, args);
    if (methodName.empty())
    {
        return std::nullopt;
    }

    auto signature = GetMethodSignature(metadata.Get(), typeToken, method, args);
    TypeDesc type;
    if (!cachedType && BuildTypeDesc(metadata.Get(), method.Type, method.Module, typeToken, type, false, nullptr))
    {
        cachedType = &type;
    }

    std::stringstream builder;
    if (cachedType)
    {
        if (!cachedType->Assembly.empty())
        {
            builder << "|lm:" << cachedType->Assembly;
        }
        builder << " |ns:" << cachedType->Namespace;
        builder << " |ct:" << cachedType->Type;
        builder << " |cg:" << cachedType->Parameters;
    }
    else
    {
        builder << "|lm:Unknown-Assembly |ns: |ct:Unknown-Type |cg: ";
    }
    builder << " |fn:" << methodName;
    builder << " |fg:" << methodGenericParameters;
    builder << " |sg:" << signature;
    if (!cachedType)
    {
        return ManagedFrameText{UnknownManagedAssembly, builder.str()};
    }
    return ManagedFrameText{cachedType->Assembly, builder.str(), method.Module, method.Token};
}

std::string ManagedFrameResolver::TypeDesc::FullName() const
{
    auto name = Namespace.empty() ? Type : Namespace + "." + Type;
    name += Parameters;
    return name;
}

static void AppendArrayRank(std::string& arrayBuilder, ULONG rank)
{
    if (rank == 1)
    {
        arrayBuilder = "[]" + arrayBuilder;
    }
    else
    {
        std::stringstream builder;
        builder << "[";
        for (size_t i = 0; i < rank - 1; i++)
        {
            builder << ",";
        }
        builder << "]";

        arrayBuilder = builder.str() + arrayBuilder;
    }
}

bool ManagedFrameResolver::ResolveType(ClassID classId, TypeDesc& typeDesc)
{
    if (classId == 0)
    {
        return false;
    }

    // deal with class[]/[,...,]
    // read https://learn.microsoft.com/en-us/dotnet/framework/unmanaged-api/profiling/icorprofilerinfo-isarrayclass-method for more details
    bool isArray = false;
    std::string arrayBuilder;

    CorElementType baseElementType;
    ClassID itemClassId;
    ULONG rank = 0;
    if (_pCorProfilerInfo->IsArrayClass(classId, &baseElementType, &itemClassId, &rank) == S_OK)
    {
        classId = itemClassId;
        isArray = true;
        AppendArrayRank(arrayBuilder, rank);

        // in case of matrices, it is needed to look for the last "good" item class ID
        // because all others might be array of array of ...
        for (size_t i = 0; i < rank; i++)
        {
            HRESULT hr = _pCorProfilerInfo->IsArrayClass(classId, &baseElementType, &itemClassId, &rank);
            if ((hr == S_FALSE) || FAILED(hr))
            {
                itemClassId = classId;

                break;
            }

            AppendArrayRank(arrayBuilder, rank);
            classId = itemClassId;
        }
    }

    ModuleID moduleId;
    mdTypeDef typeDefToken;
    INVOKE(_pCorProfilerInfo->GetClassIDInfo(classId, &moduleId, &typeDefToken));

    // for some types, it is not possible to find the moduleId ???  --> could be arrays...
    if (moduleId == 0)
    {
        INVOKE(_pCorProfilerInfo->GetClassIDInfo2(classId, &moduleId, &typeDefToken, nullptr, 0, nullptr, nullptr));
    }

    ComPtr<IMetaDataImport2> metadataImport;
    INVOKE_INFO(_pCorProfilerInfo->GetModuleMetaData(moduleId, ofRead, IID_IMetaDataImport2, reinterpret_cast<IUnknown**>(metadataImport.GetAddressOf())));

    return BuildTypeDesc(metadataImport.Get(), classId, moduleId, typeDefToken, typeDesc, isArray, arrayBuilder.c_str());
}

// More explanations in https://chnasarre.medium.com/dealing-with-modules-assemblies-and-types-with-clr-profiling-apis-a7522a5abaa9?source=friends_link&sk=3e010ab991456db0394d4cca29cb8cb2
bool ManagedFrameResolver::BuildTypeDesc(
    IMetaDataImport2* pMetadataImport,
    ClassID classId,
    ModuleID moduleId,
    mdTypeDef mdTokenType,
    TypeDesc& typeDesc,
    bool isArray,
    const char* arraySuffix)
{
    // 1. Get the assembly from the module
    if (!GetAssemblyName(_pCorProfilerInfo, moduleId, typeDesc.Assembly))
    {
        return false;
    }

    // 2. Look for the type name including namespace (need to take into account nested types and generic types)
    auto [ns, ct, cg] = GetManagedTypeName(_pCorProfilerInfo, pMetadataImport, moduleId, classId, mdTokenType, isArray, arraySuffix);
    typeDesc.Namespace = ns;
    typeDesc.Type = ct;
    typeDesc.Parameters = cg;

    return true;
}

bool ManagedFrameResolver::GetMetadataApi(ModuleID moduleId, FunctionID functionId, ComPtr<IMetaDataImport2>& pMetadataImport)
{
    HRESULT hr = _pCorProfilerInfo->GetModuleMetaData(moduleId, CorOpenFlags::ofRead, IID_IMetaDataImport2, reinterpret_cast<IUnknown**>(pMetadataImport.GetAddressOf()));
    if (FAILED(hr))
    {
        Log::Debug("GetModuleMetaData() failed with HRESULT = ", HResultConverter::ToStringWithCode(hr));
        mdToken mdTokenFunc; // not used
        hr = _pCorProfilerInfo->GetTokenAndMetaDataFromFunction(
            functionId, IID_IMetaDataImport2, reinterpret_cast<IUnknown**>(pMetadataImport.GetAddressOf()), &mdTokenFunc);
        if (FAILED(hr))
        {
            Log::Debug("GetTokenAndMetaDataFromFunction() failed with HRESULT = ", HResultConverter::ToStringWithCode(hr));
            return false;
        }
    }

    return true;
}

std::tuple<ULONG, std::string, std::string, mdTypeDef> ManagedFrameResolver::GetMethodName(
    IMetaDataImport2* pMetadataImport,
    mdMethodDef mdTokenFunc,
    const std::vector<ClassID>& genericParameters)
{
    auto [methodName, mdTokenType, rva] = GetMethodNameFromMetadata(pMetadataImport, mdTokenFunc);
    if (methodName.empty() || genericParameters.empty())
    {
        return std::make_tuple(rva, std::move(methodName), std::string(), mdTokenType);
    }

    // Get generic parameters if any
    //
    // bool LongGenericParameterList<MT1, MT2, MT3, MT4, MT5, MT6, MT7, MT8>(K key, out V val)
    // called as: LongGenericParameterList<byte, bool, bool, bool, string, bool, bool, bool>(i, out _)
    // -->
    // |fn:LongGenericParameterList |fg:<System.Byte, System.Boolean, System.Boolean, System.Boolean, T5, System.Boolean, System.Boolean, System.Boolean>
    // since string is a reference type, the __canon implementation is used and we can't know it is a string
    // --> this is why T5 (from the metadata) is used
    std::stringstream builder;
    builder << "<";
    for (size_t i = 0; i < genericParameters.size(); i++)
    {
        auto [ns, typeName] = GetManagedTypeName(_pCorProfilerInfo, genericParameters[i]);

        // deal with System.__Canon case
        if (typeName == "__Canon")
        {
            builder << "T" << i;
        }
        else // normal namespace.type case
        {
            // a type declared outside of any namespace has no namespace: don't prefix it with a '.'
            if (!ns.empty())
            {
                builder << ns << ".";
            }

            builder << typeName;
        }

        if (i < genericParameters.size() - 1)
        {
            builder << ", ";
        }
    }
    builder << ">";

    return std::make_tuple(rva, methodName, builder.str(), mdTokenType);
}

bool ManagedFrameResolver::GetAssemblyName(ICorProfilerInfo4* pInfo, ModuleID moduleId, std::string& assemblyName)
{
    assemblyName = std::string("");

    AssemblyID assemblyId;
    INVOKE(pInfo->GetModuleInfo(moduleId, nullptr, 0, nullptr, nullptr, &assemblyId));

    // 2 steps way to get the assembly name (get the buffer size first and then fill it up with the name)
    ULONG nameCharCount = 0;
    INVOKE(pInfo->GetAssemblyInfo(assemblyId, nameCharCount, &nameCharCount, nullptr, nullptr, nullptr));

    auto buffer = std::make_unique<WCHAR[]>(nameCharCount);
    INVOKE(pInfo->GetAssemblyInfo(assemblyId, nameCharCount, &nameCharCount, buffer.get(), nullptr, nullptr));

    // convert from UTF16 to UTF8
    assemblyName = shared::ToString(buffer.get());
    return true;
}

// Remove `xx at the end of the given string
// ex: List`1 --> List
void ManagedFrameResolver::FixTrailingGeneric(WCHAR* name)
{
    ULONG currentCharPos = 0;
    while (name[currentCharPos] != WStr('\0'))
    {
        if (name[currentCharPos] == WStr('`'))
        {
            // skip `xx
            name[currentCharPos] = WStr('\0');
            return; // this is a generic type
        }
        currentCharPos++;
    }

    // this is not a generic type
}

std::string ManagedFrameResolver::GetTypeNameFromMetadata(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType)
{
    ULONG nameCharCount = 0;
    HRESULT hr = pMetadata->GetTypeDefProps(mdTokenType, nullptr, 0, &nameCharCount, nullptr, nullptr);
    if (FAILED(hr))
    {
        return std::string("");
    }

    auto buffer = std::make_unique<WCHAR[]>(nameCharCount);
    hr = pMetadata->GetTypeDefProps(mdTokenType, buffer.get(), nameCharCount, &nameCharCount, nullptr, nullptr);
    if (FAILED(hr))
    {
        return std::string("");
    }

    auto pBuffer = buffer.get();
    FixTrailingGeneric(pBuffer);

    // convert from UTF16 to UTF8
    return shared::ToString(pBuffer);
}

std::pair<std::string, std::string> ManagedFrameResolver::GetTypeWithNamespace(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType)
{
    mdTypeDef mdEnclosingType = 0;
    HRESULT hr = pMetadata->GetNestedClassProps(mdTokenType, &mdEnclosingType);
    bool isNested = SUCCEEDED(hr) && pMetadata->IsValidToken(mdEnclosingType);

    std::string enclosingType;
    std::string ns;
    if (isNested)
    {
        std::tie(ns, enclosingType) = GetTypeWithNamespace(pMetadata, mdEnclosingType);
    }

    // Get type name
    // Note: in case of nested type (i.e. type defined in another type), the namespace is not present in the name
    auto typeName = GetTypeNameFromMetadata(pMetadata, mdTokenType);
    if (typeName.empty())
    {
        // TODO: check if this is what we really want
        typeName = "?";
    }

    if (isNested)
    {
        return std::make_pair(std::move(ns), enclosingType + "." + typeName);
    }
    else
    {
        // the namespace is only given for a non nested type
        // --> look for the last '.': what is after is the type name and what is before is the namespace
        std::string separated;

        auto const pos = typeName.find_last_of('.');
        if (pos == std::string::npos)
        {
            // no namespace
            return std::make_pair("", std::move(typeName));
        }

        // need to split to get the namespace and type name
        return std::make_pair(typeName.substr(0, pos), typeName.substr(pos + 1));
    }
}

static std::vector<std::string> GetGenericTypeParameters(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType)
{
    std::vector<std::string> parameters;

        // Get all generic parameters definition (ex: "{|ct:K, |ct:V}" for Dictionary<K,V>)
    // --> need to iterate on the generic arguments definition with metadata API
    HCORENUM hEnum = nullptr;

    // NOTE: unlike other COM iterators, it is not possible to get the real count in a first call
    //       and then allocate to get them all in a second call.
    //       128 type parameters sounds more than enough: no need to detect the case where 128
    //       were retrieved and add ... before >
    const ULONG MaxGenericParametersCount = 128;
    ULONG genericParamsCount = MaxGenericParametersCount;
    mdGenericParam genericParams[MaxGenericParametersCount];
    HRESULT hr = pMetadata->EnumGenericParams(&hEnum, mdTokenType, genericParams, MaxGenericParametersCount, &genericParamsCount);

    if (hr == S_OK)  // S_FALSE is return if there is no generic parameters
    {
        WCHAR paramName[64];
        ULONG paramNameLen = 64;

        for (size_t currentParam = 0; currentParam < genericParamsCount; currentParam++)
        {
            ULONG index;
            DWORD flags;
            hr = pMetadata->GetGenericParamProps(genericParams[currentParam], &index, &flags, nullptr, nullptr, paramName, ARRAY_LEN(paramName), &paramNameLen);
            if (SUCCEEDED(hr))
            {
                // need to convert from UTF16 to UTF8
                parameters.push_back(shared::ToString(paramName));
            }
            else
            {
                // this should never happen if the enum succeeded: no need to count the parameters
                parameters.push_back("T");
            }

        }
        pMetadata->CloseEnum(hEnum);
    }

    return parameters;
}

std::string ManagedFrameResolver::FormatGenericTypeParameters(IMetaDataImport2* pMetadata, mdTypeDef mdTokenType)
{
    std::stringstream builder;
    builder << "<";

    // Get all generic parameters definition (ex: "{K, V}" for Dictionary<K,V>)
    // --> need to iterate on the generic arguments definition with metadata API
    std::vector<std::string> parameters = GetGenericTypeParameters(pMetadata, mdTokenType);
    size_t genericParamsCount = parameters.size();
    for (size_t currentParam = 0; currentParam < genericParamsCount; currentParam++)
    {
        builder << parameters[currentParam];

        if (currentParam < genericParamsCount - 1)
        {
            builder << ", ";
        }
    }
    builder << ">";

    return builder.str();
}

void ManagedFrameResolver::ConcatUnknownGenericType(std::stringstream& builder)
{
    builder << "T";
}

std::string ManagedFrameResolver::FormatGenericParameters(
    ICorProfilerInfo4* pInfo,
    ULONG32 numGenericTypeArgs,
    ClassID* genericTypeArgs)
{
    std::stringstream builder;
    builder << "<";

    for (size_t currentGenericArg = 0; currentGenericArg < numGenericTypeArgs; currentGenericArg++)
    {
        ClassID argClassId = genericTypeArgs[currentGenericArg];
        if (argClassId == 0)
        {
            ConcatUnknownGenericType(builder);
        }
        else
        {
            ModuleID argModuleId;
            mdTypeDef mdType;
            HRESULT hr = pInfo->GetClassIDInfo2(argClassId, &argModuleId, &mdType, nullptr, 0, nullptr, nullptr);
            if (FAILED(hr))
            {
                ConcatUnknownGenericType(builder);
            }
            else
            {
                ComPtr<IMetaDataImport2> pMetadata;
                hr = pInfo->GetModuleMetaData(argModuleId, ofRead, IID_IMetaDataImport2, reinterpret_cast<IUnknown**>(pMetadata.GetAddressOf()));
                if (FAILED(hr))
                {
                    ConcatUnknownGenericType(builder);
                }
                else
                {
                    auto [ns, ct, cg] = GetManagedTypeName(pInfo, pMetadata.Get(), argModuleId, argClassId, mdType, false, nullptr);
                    if (ns.empty())
                    {
                        builder << ct;
                    }
                    else
                    {
                        builder << ns << "." << ct;
                    }
                }
            }
        }

        if (currentGenericArg < numGenericTypeArgs - 1)
        {
            builder << ", ";
        }
    }

    builder << ">";

    return builder.str();
}

// for a given classId/mdTypeDef, get:
//      the namespace (if any)
//      outer types (if any) without generic information
//      inner type with generic information (if any)
std::tuple<std::string, std::string, std::string> ManagedFrameResolver::GetManagedTypeName(
    ICorProfilerInfo4* pInfo,
    IMetaDataImport2* pMetadata,
    ModuleID moduleId,
    ClassID classId,
    mdTypeDef mdTokenType,
    bool isArray,
    const char* arraySuffix)
{
    auto [ns, typeName] = GetTypeWithNamespace(pMetadata, mdTokenType);
    // we have everything we need if not a generic type

    // if classId == 0 (i.e. one generic parameter is a reference type), no way to get the exact generic parameters
    // but we can get the original generic parameter type definition (i.e. "T" instead of "string")
    if (classId == 0)
    {
        // concat the generic parameter types from metadata based on mdTokenType
        auto genericParameters = FormatGenericTypeParameters(pMetadata, mdTokenType);

        if (isArray)
        {
            return std::make_tuple(std::move(ns), typeName, genericParameters + arraySuffix);
        }
        else
        {
            return std::make_tuple(std::move(ns), typeName, genericParameters);
        }
    }

    // figure out the instanciated generic parameters if any
    mdTypeDef mdType;
    ClassID parentClassId; // useful if we need parent type
    ULONG32 numGenericTypeArgs = 0;

    HRESULT hr = pInfo->GetClassIDInfo2(classId, nullptr, &mdType, &parentClassId, 0, &numGenericTypeArgs, nullptr);
    if (FAILED(hr))
    {
        // this happens when the given classId is 0 so should not occur
        if (isArray)
        {
            return std::make_tuple(std::move(ns), std::move(typeName), arraySuffix);
        }

        return std::make_tuple(std::move(ns), std::move(typeName), std::string());
    }

    // nothing else to do if not a generic
    if (FAILED(hr) || (numGenericTypeArgs == 0))
    {
        if (isArray)
        {
            return std::make_tuple(std::move(ns), std::move(typeName), arraySuffix);
        }

        return std::make_tuple(std::move(ns), std::move(typeName), std::string());
    }

    // list generic parameters
    auto genericTypeArgs = std::make_unique<ClassID[]>(numGenericTypeArgs);
    hr = pInfo->GetClassIDInfo2(classId, nullptr, &mdType, &parentClassId, numGenericTypeArgs, &numGenericTypeArgs, genericTypeArgs.get());
    if (FAILED(hr))
    {
        // why would it fail?
        assert(SUCCEEDED(hr));

        if (isArray)
        {
            return std::make_tuple(std::move(ns), std::move(typeName), arraySuffix);
        }

        return std::make_tuple(std::move(ns), std::move(typeName), std::string()); // should "<>" be added anyway?
    }

    // concat the generic parameter types
    auto genericParameters = FormatGenericParameters(pInfo, numGenericTypeArgs, genericTypeArgs.get());

    if (isArray)
    {
        return std::make_tuple(std::move(ns), std::move(typeName), genericParameters + arraySuffix);
    }
    else
    {
        return std::make_tuple(std::move(ns), std::move(typeName), std::move(genericParameters));
    }
}

std::tuple<std::string, mdTypeDef, ULONG> ManagedFrameResolver::GetMethodNameFromMetadata(IMetaDataImport2* pMetadataImport, mdMethodDef mdTokenFunc)
{
    // get the method name
    ULONG nameCharCount = 0;
    ULONG rva = 0;
    HRESULT hr = pMetadataImport->GetMethodProps(mdTokenFunc, nullptr, nullptr, 0, &nameCharCount, nullptr, nullptr, nullptr, nullptr, nullptr);
    if (FAILED(hr))
    {
        return std::make_tuple(std::string(), mdTokenNil, rva);
    }

    auto buffer = std::make_unique<WCHAR[]>(nameCharCount);
    mdTypeDef mdTokenType;

    hr = pMetadataImport->GetMethodProps(mdTokenFunc, &mdTokenType, buffer.get(), nameCharCount, &nameCharCount, nullptr, nullptr, nullptr, &rva, nullptr);
    if (FAILED(hr))
    {
        return std::make_tuple(std::string(), mdTokenNil, rva);
    }

    // convert from UTF16 to UTF8
    return std::make_tuple(shared::ToString(buffer.get()), mdTokenType, rva);
}

std::string ManagedFrameResolver::GetMethodSignature(
    IMetaDataImport2* pMetaData, mdTypeDef mdTokenType, const Method& method, shared::span<const ClassID> methodTypeArgs)
{
    auto mdTokenFunc = method.Token;
    PCCOR_SIGNATURE pSigBlob;
    ULONG blobSize, attributes;
    DWORD flags;
    ULONG codeRva;

    // get the coded signature from metadata
    HRESULT hr = pMetaData->GetMethodProps(mdTokenFunc, nullptr, nullptr, 0, nullptr, &attributes, &pSigBlob, &blobSize, &codeRva, &flags);
    if (FAILED(hr))
    {
        return "(?)";
    }

    // read https://chnasarre.medium.com/decyphering-method-signature-with-clr-profiling-api-8328a72a216e for more details
    ULONG elementType;
    ULONG callConv;
    std::stringstream builder;

    // get the calling convention
    pSigBlob += CorSigUncompressData(pSigBlob, &callConv);

    ULONG argCount = 0;
    std::vector<std::string> classTypeArgs;
    if ((callConv & IMAGE_CEE_CS_CALLCONV_GENERIC) != 0)
    {
        ULONG genericArgCount;
        pSigBlob += CorSigUncompressData(pSigBlob, &genericArgCount);
        if (genericArgCount != method.ArgumentCount)
        {
            methodTypeArgs = {};
        }
    }

    // A shared generic class can have a null ClassID. Use its type parameter names.
    if (method.Type == 0 || (callConv & IMAGE_CEE_CS_CALLCONV_GENERIC) == 0)
    {
        classTypeArgs = GetGenericTypeParameters(pMetaData, mdTokenType);
    }

    //
    // Grab the argument count
    //
    pSigBlob += CorSigUncompressData(pSigBlob, &argCount);

    //
    // Get the return type
    //
    mdToken returnTypeToken;
    std::stringstream returnTypeBuilder; // it is not used today
    pSigBlob = ParseElementType(pMetaData, pSigBlob, classTypeArgs, methodTypeArgs, &elementType, returnTypeBuilder, &returnTypeToken);
    // if the return type returned back empty, should correspond to "void"
    // NOTE: elementType should be ELEMENT_TYPE_VOID in that case

    if (argCount == 0)
    {
        return "()";
    }


    // To get the parameters types and name, it is needed to:
    // - decypher the function binary blob signature to get each parameter type
    // - fetch each parameter properties to get its name
    // NOTE: in case of non static method, the implicit 'this' parameter is not part of the parameters
    //       neither in the signature nor in the metadata enumeration EnumParams
    builder << "(";
    for (ULONG i = 0; pSigBlob != nullptr && i < argCount; i++)
    {
        // get the parameter type
        //
        // In case of generic function, get the type details from the runtime and not from the metadata
        // We don't know in advance which parameter is a generic parameter and this is given by elementType == MVAR
        mdToken parameterTypeToken = mdTypeDefNil;
        std::stringstream parameterBuilder;
        pSigBlob = ParseElementType(pMetaData, pSigBlob, classTypeArgs, methodTypeArgs, &elementType, parameterBuilder, &parameterTypeToken);
        builder << parameterBuilder.str();

        WCHAR name[260] = {};
        if (TryGetParameterName(pMetaData, mdTokenFunc, i + 1, name))
        {
            builder << " " << shared::ToString(name);
        }

        if (i < argCount - 1)
        {
            builder << ", ";
        }
    }
    builder << ")";

    return builder.str();
}

std::pair<std::string, std::string> ManagedFrameResolver::GetManagedTypeName(ICorProfilerInfo4* pInfo, ClassID classId)
{
    // only get the type name (no generic)
    ModuleID moduleId;
    mdTypeDef mdTypeToken;
    HRESULT hr = pInfo->GetClassIDInfo(classId, &moduleId, &mdTypeToken);
    if (FAILED(hr))
    {
        return std::make_pair("", "T");
    }

    ComPtr<IMetaDataImport2> pMetadata;
    hr = pInfo->GetModuleMetaData(moduleId, ofRead, IID_IMetaDataImport2, reinterpret_cast<IUnknown**>(pMetadata.GetAddressOf()));
    if (FAILED(hr))
    {
        return std::make_pair("", "T");
    }

    // the namespace and the enclosing types are not part of the metadata name of a nested type
    // (such as the state machine generated for an async method): GetTypeWithNamespace() rebuilds
    // them and, for a type that is not nested, splits the namespace from the type name
    return GetTypeWithNamespace(pMetadata.Get(), mdTypeToken);
}

// Reads the rank, sizes and lower bounds of an ELEMENT_TYPE_ARRAY (after its element type) and
// appends them to builder. This is a separate, never inlined, function so that its bounds buffer
// is only on the stack while the shape is read, and not in every recursive ParseElementType frame.
static DD_NOINLINE PCCOR_SIGNATURE ParseArrayShape(PCCOR_SIGNATURE signature, std::stringstream& builder)
{
    ULONG rank;
    rank = CorSigUncompressData(signature);

    // The second condition is to guard against overflow bugs & shut up PREFAST
    if (rank == 0 || rank >= 65536)
    {
        StrAppend(builder, "[?]");
    }
    else
    {
        // The CLR rejects arrays with more than 32 dimensions (MAX_RANK), so a real
        // signature fits in this stack buffer. A larger rank only comes from hand-written
        // or malformed metadata: use the heap then, to avoid a stack overflow.
        constexpr ULONG MaxClrArrayRank = 32;
        std::array<ULONG, 2 * MaxClrArrayRank> smallBounds{};
        std::vector<ULONG> largeBounds;
        ULONG* lower = smallBounds.data();
        if (rank > MaxClrArrayRank)
        {
            largeBounds.assign(2 * rank, 0);
            lower = largeBounds.data();
        }
        ULONG* sizes = &lower[rank];
        ULONG numsizes;

        numsizes = CorSigUncompressData(signature);
        if (numsizes <= rank)
        {
            ULONG numlower;
            ULONG i;

            for (i = 0; i < numsizes; i++)
            {
                sizes[i] = CorSigUncompressData(signature);
            }

            numlower = CorSigUncompressData(signature);
            if (numlower <= rank)
            {
                for (i = 0; i < numlower; i++)
                {
                    lower[i] = CorSigUncompressData(signature);
                }

                StrAppend(builder, "[");
                for (i = 0; i < rank; i++)
                {
                    if ((sizes[i] != 0) && (lower[i] != 0))
                    {
                        char sizeBuffer[100];
                        if (lower[i] == 0)
                        {
#ifdef _WINDOWS
                            sprintf_s(sizeBuffer, ARRAY_LEN(sizeBuffer), "%d", sizes[i]);
#else
                            sprintf(sizeBuffer, "%d", sizes[i]);
#endif
                        }
                        else
                        {
#ifdef _WINDOWS
                            sprintf_s(sizeBuffer, ARRAY_LEN(sizeBuffer), "%d...", lower[i]);
#else
                            sprintf(sizeBuffer, "%d...", lower[i]);
#endif
                            if (sizes[i] != 0)
                            {
#ifdef _WINDOWS
                                sprintf_s(sizeBuffer, ARRAY_LEN(sizeBuffer), "%d...%d", lower[i], (lower[i] + sizes[i] + 1));
#else
                                sprintf(sizeBuffer, "%d...%d", lower[i], (lower[i] + sizes[i] + 1));
#endif
                            }
                        }
                        StrAppend(builder, sizeBuffer);
                    }

                    if (i < (rank - 1))
                    {
                        StrAppend(builder, ",");
                    }
                }

                StrAppend(builder, "]");
            }
        }
    }
    return signature;
}

// Keep the type description off the recursive signature parser's stack.
static DD_NOINLINE void AppendMethodArgument(ManagedFrameResolver& resolver, ClassID type, ULONG index, std::stringstream& builder)
{
    ManagedFrameResolver::TypeDesc desc;
    if (!resolver.ResolveType(type, desc))
    {
        builder << "M" << index;
        return;
    }

    auto name = desc.FullName();
    if (name == "System.__Canon")
    {
        // Use the same placeholder as the generic method name for shared reference types.
        builder << "T" << index;
    }
    else
    {
        builder << name;
    }
}

// use Peter Sollich way in ClrProfiler to parse the binary signature
// https://github.com/microsoftarchive/clrprofiler/blob/master/CLRProfiler/profilerOBJ/ProfilerInfo.cpp#L1838
PCCOR_SIGNATURE ManagedFrameResolver::ParseElementType(
    IMetaDataImport* pMDImport,
    PCCOR_SIGNATURE signature,
    const std::vector<std::string>& classTypeArgs,
    shared::span<const ClassID> methodTypeArgs,
    ULONG* elementType,
    std::stringstream& builder,
    mdToken* typeToken)
{
    ULONG eType = *signature++;
    *elementType = eType;
    switch (*elementType)
    {
        // Picking the C# keywords for the built-in types
        // https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/built-in-types
        case ELEMENT_TYPE_VOID:
            StrAppend(builder, "void");
            break;

        case ELEMENT_TYPE_BOOLEAN:
            StrAppend(builder, "bool");
            break;

        case ELEMENT_TYPE_CHAR:
            StrAppend(builder, "char");
            break;

        case ELEMENT_TYPE_I1:
            StrAppend(builder, "sbyte");
            break;

        case ELEMENT_TYPE_U1:
            StrAppend(builder, "byte");
            break;

        case ELEMENT_TYPE_I2:
            StrAppend(builder, "short");
            break;

        case ELEMENT_TYPE_U2:
            StrAppend(builder, "ushort");
            break;

        case ELEMENT_TYPE_I4:
            StrAppend(builder, "int");
            break;

        case ELEMENT_TYPE_U4:
            StrAppend(builder, "uint");
            break;

        case ELEMENT_TYPE_I8:
            StrAppend(builder, "long");
            break;

        case ELEMENT_TYPE_U8:
            StrAppend(builder, "ulong");
            break;

        case ELEMENT_TYPE_R4:
            StrAppend(builder, "float");
            break;

        case ELEMENT_TYPE_R8:
            StrAppend(builder, "double");
            break;

        case ELEMENT_TYPE_U:
            StrAppend(builder, "nuint");
            break;

        case ELEMENT_TYPE_I:
            StrAppend(builder, "nint");
            break;

        case ELEMENT_TYPE_OBJECT:
            StrAppend(builder, "object");
            break;

        case ELEMENT_TYPE_STRING:
            StrAppend(builder, "string");
            break;

        case ELEMENT_TYPE_TYPEDBYREF:
            StrAppend(builder, "refany");
            break;

        case ELEMENT_TYPE_CLASS:
        case ELEMENT_TYPE_VALUETYPE:
        case ELEMENT_TYPE_CMOD_REQD:
        case ELEMENT_TYPE_CMOD_OPT:
        {
            mdToken token;
            char classname[260];

            classname[0] = '\0';
            signature += CorSigUncompressToken(signature, &token);
            if (typeToken != NULL)
            {
                *typeToken = token;
            }

            HRESULT hr;
            WCHAR zName[260];
            if (TypeFromToken(token) == mdtTypeRef)
            {
                mdToken resScope;
                ULONG length;
                hr = pMDImport->GetTypeRefProps(token,
                                                &resScope,
                                                zName,
                                                ARRAY_LEN(classname),
                                                &length);
            }
            else
            {
                hr = pMDImport->GetTypeDefProps(token,
                                                zName,
                                                ARRAY_LEN(classname),
                                                NULL,
                                                NULL,
                                                NULL);
            }
            if (SUCCEEDED(hr))
            {
                StrAppend(builder, shared::ToString(zName).c_str());
            }
            else
            {
                StrAppend(builder, "?");
            }
        }
        break;

        case ELEMENT_TYPE_SZARRAY:
            signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, typeToken);
            StrAppend(builder, "[]");
            break;

        case ELEMENT_TYPE_ARRAY:
            signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, typeToken);
            signature = ParseArrayShape(signature, builder);
            break;

        case ELEMENT_TYPE_PINNED:
            // I'm not sure what to do with this...
            signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, typeToken);
            StrAppend(builder, "* ");
            break;

        case ELEMENT_TYPE_PTR:
            signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, typeToken);
            StrAppend(builder, "*");
            break;

        case ELEMENT_TYPE_BYREF:
            // keep in mind that it is a parameter passed by reference; i.e. its value is the address of the variable
            // that contains the real object address in case of reference type.
            // --> we need to return if it is a BYREF parameter as an 'isReference' out parameter in this method
            // Note that the "real" type just follows
            signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, typeToken);
            StrAppend(builder, "&");
            break;

        // handle generics
        case ELEMENT_TYPE_VAR: // for type
        {
            // read the number
            ULONG n = CorSigUncompressData(signature);
            if (n < classTypeArgs.size())
            {
                builder << classTypeArgs[n];
            }
            else
            {
                StrAppend(builder, "T");
                builder << n;
            }
        }
        break;
        case ELEMENT_TYPE_MVAR: // for method
        {
            ULONG n = CorSigUncompressData(signature);
            AppendMethodArgument(*this, n < methodTypeArgs.size() ? methodTypeArgs[n] : 0, n, builder);
        }
        break;

        case ELEMENT_TYPE_GENERICINST:
            // https://docs.microsoft.com/en-us/archive/blogs/davbr/sigparse-cpp line 834
            //
            {
                // is it value/reference type?
                ULONG eType = CorSigUncompressData(signature);
                BYTE elementType = (BYTE)eType;
                if ((elementType != ELEMENT_TYPE_CLASS) && (elementType != ELEMENT_TYPE_VALUETYPE))
                {
                    StrAppend(builder, "<T?>");
                    break;
                }

                // get the mdToken corresponding to the generic type and get it's name
                // Note that the name ends with `xx where xx is the count of generic parameters
                mdToken token;
                signature += CorSigUncompressToken(signature, &token);

                // close to ELEMENT_TYPE_CLASS except for generic processing
                HRESULT hr;
                char classname[260];
                classname[0] = '\0';
                WCHAR zName[260];
                if (TypeFromToken(token) == mdtTypeRef)
                {
                    mdToken resScope;
                    ULONG length;
                    hr = pMDImport->GetTypeRefProps(token,
                                                    &resScope,
                                                    zName,
                                                    260,
                                                    &length);
                }
                else
                {
                    hr = pMDImport->GetTypeDefProps(token,
                                                    zName,
                                                    260,
                                                    NULL,
                                                    NULL,
                                                    NULL);
                }
                if (SUCCEEDED(hr))
                {
#ifdef _WINDOWS
                    strncpy_s(classname, shared::ToString(zName).c_str(), ARRAY_LEN(classname));
#else
                    strncpy(classname, shared::ToString(zName).c_str(), ARRAY_LEN(classname));
#endif
                }

                FixGenericSyntax((char*)classname);
                StrAppend(builder, classname);

                StrAppend(builder, "<");

                // get generic parameters count
                ULONG genericParameterCount = CorSigUncompressData(signature);

                // get each generic parameter
                for (ULONG current = 1; current <= genericParameterCount; current++)
                {
                    signature = ParseElementType(pMDImport, signature, classTypeArgs, methodTypeArgs, &eType, builder, NULL);

                    if (current != genericParameterCount)
                    {
                        StrAppend(builder, ", ");
                    }
                }
                StrAppend(builder, ">");
                break;
            }

        default:
        case ELEMENT_TYPE_END:
        case ELEMENT_TYPE_SENTINEL:
            StrAppend(builder, "UNKNOWN");
            break;

    } // switch

    return signature;
}

static void FixGenericSyntax(char* name)
{
    ULONG currentCharPos = 0;
    while (name[currentCharPos] != '\0')
    {
        if (name[currentCharPos] == '`')
        {
            // skip `xx
            name[currentCharPos] = '\0';
            return;
        }
        currentCharPos++;
    }
}

static void StrAppend(std::stringstream& builder, const char* str)
{
    builder << str;
}
