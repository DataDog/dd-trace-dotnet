// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.

#pragma once

#include "cor.h"

// Stack-owned metadata stub. Tests override only the queries needed by the signature under test.
class MockMetadataImport : public IMetaDataImport2
{
public:
    STDMETHOD(QueryInterface)(REFIID, void**) override { return E_NOINTERFACE; }
    STDMETHOD_(ULONG, AddRef)() override { return 2; }
    STDMETHOD_(ULONG, Release)() override { return 1; }
    STDMETHOD_(void, CloseEnum)(HCORENUM) override {}
    STDMETHOD(CountEnum)(HCORENUM, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(ResetEnum)(HCORENUM, ULONG) override { return E_NOTIMPL; }
    STDMETHOD(EnumTypeDefs)(HCORENUM*, mdTypeDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumInterfaceImpls)(HCORENUM*, mdTypeDef, mdInterfaceImpl[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumTypeRefs)(HCORENUM*, mdTypeRef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(FindTypeDefByName)(LPCWSTR, mdToken, mdTypeDef*) override { return E_NOTIMPL; }
    STDMETHOD(GetScopeProps)(LPWSTR, ULONG, ULONG*, GUID*) override { return E_NOTIMPL; }
    STDMETHOD(GetModuleFromScope)(mdModule*) override { return E_NOTIMPL; }
    STDMETHOD(GetTypeDefProps)(mdTypeDef, LPWSTR, ULONG, ULONG*, DWORD*, mdToken*) override { return E_NOTIMPL; }
    STDMETHOD(GetInterfaceImplProps)(mdInterfaceImpl, mdTypeDef*, mdToken*) override { return E_NOTIMPL; }
    STDMETHOD(GetTypeRefProps)(mdTypeRef, mdToken*, LPWSTR, ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(ResolveTypeRef)(mdTypeRef, REFIID, IUnknown**, mdTypeDef*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMembers)(HCORENUM*, mdTypeDef, mdToken[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMembersWithName)(HCORENUM*, mdTypeDef, LPCWSTR, mdToken[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMethods)(HCORENUM*, mdTypeDef, mdMethodDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMethodsWithName)(HCORENUM*, mdTypeDef, LPCWSTR, mdMethodDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumFields)(HCORENUM*, mdTypeDef, mdFieldDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumFieldsWithName)(HCORENUM*, mdTypeDef, LPCWSTR, mdFieldDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumParams)(HCORENUM*, mdMethodDef, mdParamDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMemberRefs)(HCORENUM*, mdToken, mdMemberRef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMethodImpls)(HCORENUM*, mdTypeDef, mdToken[], mdToken[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumPermissionSets)(HCORENUM*, mdToken, DWORD, mdPermission[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(FindMember)(mdTypeDef, LPCWSTR, PCCOR_SIGNATURE, ULONG, mdToken*) override { return E_NOTIMPL; }
    STDMETHOD(FindMethod)(mdTypeDef, LPCWSTR, PCCOR_SIGNATURE, ULONG, mdMethodDef*) override { return E_NOTIMPL; }
    STDMETHOD(FindField)(mdTypeDef, LPCWSTR, PCCOR_SIGNATURE, ULONG, mdFieldDef*) override { return E_NOTIMPL; }
    STDMETHOD(FindMemberRef)(mdTypeRef, LPCWSTR, PCCOR_SIGNATURE, ULONG, mdMemberRef*) override { return E_NOTIMPL; }
    STDMETHOD(GetMethodProps)(mdMethodDef, mdTypeDef*, LPWSTR, ULONG, ULONG*, DWORD*, PCCOR_SIGNATURE*, ULONG*, ULONG*, DWORD*) override { return E_NOTIMPL; }
    STDMETHOD(GetMemberRefProps)(mdMemberRef, mdToken*, LPWSTR, ULONG, ULONG*, PCCOR_SIGNATURE*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumProperties)(HCORENUM*, mdTypeDef, mdProperty[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumEvents)(HCORENUM*, mdTypeDef, mdEvent[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetEventProps)(mdEvent, mdTypeDef*, LPCWSTR, ULONG, ULONG*, DWORD*, mdToken*, mdMethodDef*, mdMethodDef*, mdMethodDef*, mdMethodDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMethodSemantics)(HCORENUM*, mdMethodDef, mdToken[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetMethodSemantics)(mdMethodDef, mdToken, DWORD*) override { return E_NOTIMPL; }
    STDMETHOD(GetClassLayout)(mdTypeDef, DWORD*, COR_FIELD_OFFSET[], ULONG, ULONG*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetFieldMarshal)(mdToken, PCCOR_SIGNATURE*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetRVA)(mdToken, ULONG*, DWORD*) override { return E_NOTIMPL; }
    STDMETHOD(GetPermissionSetProps)(mdPermission, DWORD*, void const**, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetSigFromToken)(mdSignature, PCCOR_SIGNATURE*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetModuleRefProps)(mdModuleRef, LPWSTR, ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumModuleRefs)(HCORENUM*, mdModuleRef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetTypeSpecFromToken)(mdTypeSpec, PCCOR_SIGNATURE*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetNameFromToken)(mdToken, MDUTF8CSTR*) override { return E_NOTIMPL; }
    STDMETHOD(EnumUnresolvedMethods)(HCORENUM*, mdToken[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetUserString)(mdString, LPWSTR, ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetPinvokeMap)(mdToken, DWORD*, LPWSTR, ULONG, ULONG*, mdModuleRef*) override { return E_NOTIMPL; }
    STDMETHOD(EnumSignatures)(HCORENUM*, mdSignature[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumTypeSpecs)(HCORENUM*, mdTypeSpec[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumUserStrings)(HCORENUM*, mdString[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetParamForMethodIndex)(mdMethodDef, ULONG, mdParamDef*) override { return E_NOTIMPL; }
    STDMETHOD(EnumCustomAttributes)(HCORENUM*, mdToken, mdToken, mdCustomAttribute[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetCustomAttributeProps)(mdCustomAttribute, mdToken*, mdToken*, void const**, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(FindTypeRef)(mdToken, LPCWSTR, mdTypeRef*) override { return E_NOTIMPL; }
    STDMETHOD(GetMemberProps)(mdToken, mdTypeDef*, LPWSTR, ULONG, ULONG*, DWORD*, PCCOR_SIGNATURE*, ULONG*, ULONG*, DWORD*, DWORD*, UVCP_CONSTANT*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetFieldProps)(mdFieldDef, mdTypeDef*, LPWSTR, ULONG, ULONG*, DWORD*, PCCOR_SIGNATURE*, ULONG*, DWORD*, UVCP_CONSTANT*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetPropertyProps)(mdProperty, mdTypeDef*, LPCWSTR, ULONG, ULONG*, DWORD*, PCCOR_SIGNATURE*, ULONG*, DWORD*, UVCP_CONSTANT*, ULONG*, mdMethodDef*, mdMethodDef*, mdMethodDef[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetParamProps)(mdParamDef, mdMethodDef*, ULONG*, LPWSTR, ULONG, ULONG*, DWORD*, DWORD*, UVCP_CONSTANT*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetCustomAttributeByName)(mdToken, LPCWSTR, const void**, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD_(BOOL, IsValidToken)(mdToken) override { return FALSE; }
    STDMETHOD(GetNestedClassProps)(mdTypeDef, mdTypeDef*) override { return E_NOTIMPL; }
    STDMETHOD(GetNativeCallConvFromSig)(void const*, ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(IsGlobal)(mdToken, int*) override { return E_NOTIMPL; }
    STDMETHOD(EnumGenericParams)(HCORENUM*, mdToken, mdGenericParam[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetGenericParamProps)(mdGenericParam, ULONG*, DWORD*, mdToken*, DWORD*, LPWSTR, ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetMethodSpecProps)(mdMethodSpec, mdToken*, PCCOR_SIGNATURE*, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(EnumGenericParamConstraints)(HCORENUM*, mdGenericParam, mdGenericParamConstraint[], ULONG, ULONG*) override { return E_NOTIMPL; }
    STDMETHOD(GetGenericParamConstraintProps)(mdGenericParamConstraint, mdGenericParam*, mdToken*) override { return E_NOTIMPL; }
    STDMETHOD(GetPEKind)(DWORD*, DWORD*) override { return E_NOTIMPL; }
    STDMETHOD(GetVersionString)(LPWSTR, DWORD, DWORD*) override { return E_NOTIMPL; }
    STDMETHOD(EnumMethodSpecs)(HCORENUM*, mdToken, mdMethodSpec[], ULONG, ULONG*) override { return E_NOTIMPL; }
};
