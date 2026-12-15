// <copyright file="Redaction.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Threading;
using Datadog.Trace.Debugger.Configurations;
using Datadog.Trace.Logging;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;
using TypeExtensions = Datadog.Trace.Debugger.Helpers.TypeExtensions;

#nullable enable

namespace Datadog.Trace.Debugger.Snapshots
{
    internal enum RedactionReason
    {
        None,
        Identifier,
        Type
    }

    internal sealed class Redaction
    {
        // Identifiers come from probed code, so 2048 covers typical apps. Cached names are at most
        // MaxCachedNameLength chars, which bounds this cache to about 2 MB in the worst case.
        [TestingAndPrivateOnly]
        internal const int MaxCachedKeywords = 2048;

        // Data keys come from customer data and churn, so this cache is smaller and expected to reset.
        [TestingAndPrivateOnly]
        internal const int MaxCachedDataKeys = 1024;

        // Captured types are usually a few hundred per process, so 2048 leaves ample headroom.
        private const int MaxCachedTypes = 2048;

        // Longer names are still checked but never cached, so large customer strings are not retained.
        [TestingAndPrivateOnly]
        internal const int MaxCachedNameLength = 512;

        // 256 chars is 512 bytes, the stackalloc limit. Longer normalized names use a pooled buffer.
        [TestingAndPrivateOnly]
        internal const int MaxStackAllocChars = 256;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(Redaction));

        private static readonly Type[] AllowedCollectionTypes =
        [
            typeof(List<>),
            typeof(ArrayList),
            typeof(LinkedList<>),
            typeof(Stack),
            typeof(Stack<>),
            typeof(ConcurrentStack<>),
            typeof(Queue),
            typeof(Queue<>),
            typeof(ConcurrentQueue<>),
            typeof(HashSet<>),
            typeof(SortedSet<>),
            typeof(ConcurrentBag<>),
            typeof(BlockingCollection<>)
        ];

        private static readonly Type[] AllowedDictionaryTypes =
        [
            typeof(Dictionary<,>),
            typeof(SortedList),
            typeof(SortedList<,>),
            typeof(SortedDictionary<,>),
            typeof(ConcurrentDictionary<,>),
            typeof(Hashtable)
        ];

        private static readonly string[] AllowedSpecialCasedCollectionTypeNames = []; // "RangeIterator"

        private static readonly Type[] DeniedTypes =
        [
            typeof(SecureString)
        ];

        internal static readonly Type[] AllowedTypesSafeToCallToString =
        [
            typeof(DateTime),
            typeof(TimeSpan),
            typeof(DateTimeOffset),
            typeof(Uri),
            typeof(Guid),
            typeof(Version),
            typeof(StackTrace),
            typeof(StringBuilder)
        ];

        private static Redaction _instance = new();

        private static int _longNameLogged;

        private readonly Trie _typeTrie;

        private readonly HashSet<string> _redactedTypes;

        private readonly HashSet<string> _redactKeywords;

        // Upper bound on the length of any keyword, so longer normalized names are rejected without allocating.
        private volatile int _maxKeywordLength;

        // Whether SetConfig added any identifier to the default keywords.
        private volatile bool _hasConfiguredKeywords;

        // Replaced, not cleared, by SetConfig so a lookup racing with it cannot store a stale result in the new cache.
        private RedactionCache<Type> _typeCache = new(MaxCachedTypes);

        private RedactionCache<string> _keywordCache = new(MaxCachedKeywords);

        private RedactionCache<string> _dataKeyCache = new(MaxCachedDataKeys);

        [TestingAndPrivateOnly]
        internal Redaction()
        {
            _typeTrie = new Trie();
            _redactedTypes = [];
            _redactKeywords =
            [
                "2fa",
                "accesstoken",
                "aiohttpsession",
                "apikey",
                "appkey",
                "apisecret",
                "apisignature",
                "applicationkey",
                "auth",
                "authorization",
                "authtoken",
                "ccnumber",
                "certificatepin",
                "cipher",
                "clientid",
                "clientsecret",
                "connectionstring",
                "connectsid",
                "cookie",
                "credentials",
                "creditcard",
                "csrf",
                "csrftoken",
                "cvv",
                "databaseurl",
                "dburl",
                "encryptionkey",
                "encryptionkeyid",
                "geolocation",
                "gpgkey",
                "ipaddress",
                "jti",
                "jwt",
                "licensekey",
                "masterkey",
                "mysqlpwd",
                "nonce",
                "oauth",
                "oauthtoken",
                "otp",
                "passhash",
                "passwd",
                "password",
                "passwordb",
                "pemfile",
                "pgpkey",
                "phpsessid",
                "pin",
                "pincode",
                "pkcs8",
                "privatekey",
                "publickey",
                "pwd",
                "recaptchakey",
                "refreshtoken",
                "routingnumber",
                "salt",
                "secret",
                "secretkey",
                "secrettoken",
                "securityanswer",
                "securitycode",
                "securityquestion",
                "serviceaccountcredentials",
                "session",
                "sessionid",
                "sessionkey",
                "setcookie",
                "signature",
                "signaturekey",
                "sshkey",
                "ssn",
                "symfony",
                "token",
                "transactionid",
                "twiliotoken",
                "usersession",
                "voterid",
                "xapikey",
                "xauthtoken",
                "xcsrftoken",
                "xforwardedfor",
                "xrealip",
                "xsrf",
                "xsrftoken"
            ];
            _maxKeywordLength = GetMaxLength(_redactKeywords);
        }

        internal static Redaction Instance => _instance;

#pragma warning disable DD0002 // Test-only accessors over the test-only RedactionCache.Count
        [TestingOnly]
        internal int CachedTypesCount => Volatile.Read(ref _typeCache).Count;

        [TestingOnly]
        internal int CachedKeywordsCount => Volatile.Read(ref _keywordCache).Count;

        [TestingOnly]
        internal int CachedDataKeysCount => Volatile.Read(ref _dataKeyCache).Count;
#pragma warning restore DD0002

        internal bool HasConfiguredKeywords => _hasConfiguredKeywords;

        private bool HasConfiguredRedactedTypes => _redactedTypes.Count > 0 || !_typeTrie.IsEmpty();

        internal static bool IsSafeToCallToString(Type? type)
        {
            if (type is null)
            {
                return false;
            }

            var effectiveType = Nullable.GetUnderlyingType(type) ?? type;

            return TypeExtensions.IsSimple(effectiveType) ||
                   IsAllowedTypeSafeToCallToString(effectiveType);
        }

        /// <summary>
        /// Whether <paramref name="value"/> is an instance of a redacted type other than <paramref name="declaredType"/>.
        /// Callers check the declared type themselves, so a value of exactly that type needs no second lookup.
        /// </summary>
        internal static bool IsRedactedRuntimeValue(object? value, Type declaredType)
        {
            if (value is null)
            {
                return false;
            }

            var runtimeType = value.GetType();
            return runtimeType != declaredType && Instance.IsRedactedRuntimeType(runtimeType);
        }

        internal static bool IsSupportedDictionary(object? o)
        {
            if (o == null)
            {
                return false;
            }

            return IsSupportedDictionary(o.GetType());
        }

        internal static bool IsSupportedDictionary(Type? type)
        {
            if (type == null)
            {
                return false;
            }

            return IsSupportedType(type, AllowedDictionaryTypes);
        }

        internal static bool IsSupportedCollection(object? o)
        {
            if (o == null)
            {
                return false;
            }

            return IsSupportedCollection(o.GetType());
        }

        internal static bool IsSupportedCollection(Type? type)
        {
            if (type == null)
            {
                return false;
            }

            if (type.IsArray)
            {
                return true;
            }

            if (IsSupportedType(type, AllowedCollectionTypes))
            {
                return true;
            }

            for (var i = 0; i < AllowedSpecialCasedCollectionTypeNames.Length; i++)
            {
                if (AllowedSpecialCasedCollectionTypeNames[i].Equals(type.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSupportedType(Type type, Type[] allowedTypes)
        {
            Type? genericDefinition = null;
            if (type.IsGenericType)
            {
                genericDefinition = type.GetGenericTypeDefinition();
            }

            for (var i = 0; i < allowedTypes.Length; i++)
            {
                var allowedType = allowedTypes[i];
                if (allowedType == type ||
                    (genericDefinition != null && allowedType == genericDefinition))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsAllowedTypeSafeToCallToString(Type type)
        {
            for (var i = 0; i < AllowedTypesSafeToCallToString.Length; i++)
            {
                if (AllowedTypesSafeToCallToString[i] == type)
                {
                    return true;
                }
            }

            return false;
        }

        private static int GetMaxLength(HashSet<string> values)
        {
            var max = 0;
            foreach (var value in values)
            {
                if (value.Length > max)
                {
                    max = value.Length;
                }
            }

            return max;
        }

        // A runtime type is closed, and no denied type is a generic definition, so a reference compare is enough.
        private static bool IsDeniedRuntimeType(Type runtimeType)
        {
            foreach (var deniedType in DeniedTypes)
            {
                if (ReferenceEquals(deniedType, runtimeType))
                {
                    return true;
                }
            }

            return false;
        }

        internal bool IsRedactedType(Type? type)
        {
            if (type is null)
            {
                return false;
            }

            var cache = Volatile.Read(ref _typeCache);
            if (cache.TryGetValue(type, out var redacted))
            {
                return redacted;
            }

            redacted = CheckForRedactedType(type);
#if NETCOREAPP3_1_OR_GREATER
            // Caching a collectible type would keep its AssemblyLoadContext from unloading.
            if (type.IsCollectible)
            {
                return redacted;
            }
#endif

            cache.AddOrReplace(ref _typeCache, type, redacted);
            return redacted;
        }

        // A runtime type, from GetType(), is never Nullable. Without configured redacted types only a denied type is
        // redacted, so the cache lookup is skipped.
        [TestingAndPrivateOnly]
        internal bool IsRedactedRuntimeType(Type runtimeType)
        {
            return HasConfiguredRedactedTypes ? IsRedactedType(runtimeType) : IsDeniedRuntimeType(runtimeType);
        }

        // Whether a value of this declared type can have a redacted runtime type that the declared type doesn't show.
        // Without configured redacted types only a denied type is redacted, so only its base types can hide one.
        internal bool CanHaveRedactedRuntimeType(Type declaredType)
        {
            if (declaredType.IsValueType)
            {
                return false;
            }

            if (declaredType.IsArray)
            {
                // Arrays are sealed but covariant: a Base[] or object[] can hold a Secret[].
                var elementType = declaredType.GetElementType();
                while (elementType is { IsArray: true })
                {
                    elementType = elementType.GetElementType();
                }

                return HasConfiguredRedactedTypes && elementType is { IsValueType: false, IsSealed: false };
            }

            if (declaredType.IsSealed)
            {
                return false;
            }

            if (HasConfiguredRedactedTypes)
            {
                return true;
            }

            foreach (var deniedType in DeniedTypes)
            {
                if (declaredType.IsAssignableFrom(deniedType))
                {
                    return true;
                }
            }

            return false;
        }

        private bool CheckForRedactedType(Type type)
        {
            return CheckForRedactedTypeCore(type) ||
                   (Nullable.GetUnderlyingType(type) is { } underlyingType &&
                    CheckForRedactedTypeCore(underlyingType));
        }

        private bool CheckForRedactedTypeCore(Type type)
        {
            Type? genericDefinition = null;
            if (type.IsGenericType)
            {
                genericDefinition = type.GetGenericTypeDefinition();
            }

            foreach (var deniedType in DeniedTypes)
            {
                if (deniedType == type ||
                    (genericDefinition != null && deniedType == genericDefinition))
                {
                    return true;
                }
            }

            var typeFullName = type.FullName;

            if (string.IsNullOrEmpty(typeFullName))
            {
                return false;
            }

            if (_redactedTypes.Contains(typeFullName))
            {
                return true;
            }

            if (_typeTrie.HasMatchingPrefix(typeFullName))
            {
                var stringStartsWith = _typeTrie.GetStringStartingWith(typeFullName);
                return string.IsNullOrEmpty(stringStartsWith) || stringStartsWith.Length == typeFullName.Length;
            }

            return false;
        }

        /// <summary>
        /// Checks an identifier from probed code, such as a variable, field or property name.
        /// </summary>
        internal bool IsRedactedKeyword(string name) => IsRedactedName(name, ref _keywordCache);

        /// <summary>
        /// Checks a key taken from customer data, such as a dictionary key. Data keys have their own cache
        /// so that unique keys cannot keep resetting the identifier cache.
        /// </summary>
        internal bool IsRedactedDataKey(string? key) => IsRedactedName(key, ref _dataKeyCache);

        internal bool CheckForRedactedKeyword(string name)
        {
            return NormalizesToRedactedKeyword(name, 0, name.Length) ||
                   (TryGetCompilerGeneratedSourceName(name, out var start, out var length) && NormalizesToRedactedKeyword(name, start, length));
        }

        // A compiler-generated field keeps the source name in angle brackets: <Name>k__BackingField (auto-property),
        // <name>P (primary constructor parameter), <Name>i__Field (anonymous type) and <name>5__2 (hoisted local). The
        // copy of an iterator parameter, <>3__name, has it after the prefix instead. The search for the closing bracket
        // stops once the source name is longer than every keyword, because a name longer than MaxCachedNameLength is
        // checked on every lookup.
        [TestingAndPrivateOnly]
        internal bool TryGetCompilerGeneratedSourceName(string name, out int start, out int length)
        {
            const string IteratorParameterCopyPrefix = "<>3__";
            if (name.StartsWithOrdinal(IteratorParameterCopyPrefix))
            {
                start = IteratorParameterCopyPrefix.Length;
                length = name.Length - start;
                return length > 0;
            }

            start = 1;
            length = 0;
            if (name.Length < 3 || name[0] != '<')
            {
                return false;
            }

            var maxLength = _maxKeywordLength;
            var normalizedLength = 0;
            for (var i = start; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '>')
                {
                    length = i - start;
                    return length > 0;
                }

                if (!IsRemovableChar(c) && ++normalizedLength > maxLength)
                {
                    return false;
                }
            }

            return false;
        }

        internal bool ShouldRedact(string name, Type type, out RedactionReason redactionReason)
        {
            if (IsRedactedKeyword(name))
            {
                redactionReason = RedactionReason.Identifier;
                return true;
            }

            if (IsRedactedType(type))
            {
                redactionReason = RedactionReason.Type;
                return true;
            }

            redactionReason = RedactionReason.None;
            return false;
        }

        internal bool ShouldRedactDataKey(string? key, Type type)
            => IsRedactedDataKey(key) || IsRedactedType(type);

        private static string Normalize(string identifier)
        {
            TryNormalize(identifier, 0, identifier.Length, int.MaxValue, out var result);
            return result;
        }

        /// <summary>
        /// Lowercases the <paramref name="length"/> chars of <paramref name="identifier"/> from <paramref name="start"/> and removes
        /// separator characters. Returns false, without allocating, when the result would be longer than <paramref name="maxLength"/>.
        /// </summary>
        private static bool TryNormalize(string identifier, int start, int length, int maxLength, out string result)
        {
            result = identifier;
            var end = start + length;
            var normalizedLength = 0;
            var needsNormalization = false;
            for (var i = start; i < end; i++)
            {
                var c = identifier[i];
                if (IsRemovableChar(c))
                {
                    needsNormalization = true;
                }
                else if (++normalizedLength > maxLength)
                {
                    return false;
                }
                else if (char.IsUpper(c))
                {
                    needsNormalization = true;
                }
            }

            if (!needsNormalization)
            {
                if (length != identifier.Length)
                {
                    result = identifier.Substring(start, length);
                }

                return true;
            }

            if (normalizedLength <= MaxStackAllocChars)
            {
                Span<char> buffer = stackalloc char[normalizedLength];
                result = WriteNormalized(identifier, start, length, buffer);
            }
            else
            {
                var rented = ArrayPool<char>.Shared.Rent(normalizedLength);
                try
                {
                    result = WriteNormalized(identifier, start, length, rented.AsSpan(0, normalizedLength));
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rented, clearArray: true);
                }
            }

            return true;
        }

        /// <summary>
        /// Writes the chars that <see cref="TryNormalize"/> counted, with the same predicate, into <paramref name="buffer"/>,
        /// which must be exactly that long.
        /// </summary>
        private static string WriteNormalized(string identifier, int start, int length, Span<char> buffer)
        {
            var written = 0;
            var end = start + length;
            for (var i = start; i < end; i++)
            {
                var c = identifier[i];
                if (!IsRemovableChar(c))
                {
                    buffer[written++] = char.IsUpper(c) ? char.ToLowerInvariant(c) : c;
                }
            }

            Debug.Assert(written == buffer.Length, "WriteNormalized must fill the buffer TryNormalize sized");
#if NETCOREAPP
            return new string(buffer);
#else
            return buffer.ToString();
#endif
        }

        private static bool IsRemovableChar(char c)
        {
            return c is '_' or '-' or '$' or '@';
        }

        private bool NormalizesToRedactedKeyword(string identifier, int start, int length)
        {
            return TryNormalize(identifier, start, length, _maxKeywordLength, out var result) && _redactKeywords.Contains(result);
        }

        private bool IsRedactedName(string? name, ref RedactionCache<string> cacheField)
        {
            if (StringUtil.IsNullOrEmpty(name))
            {
                return false;
            }

            if (name.Length > MaxCachedNameLength)
            {
                if (Interlocked.CompareExchange(ref _longNameLogged, 1, 0) == 0)
                {
                    Log.Debug("Name length {Length} exceeds {MaxLength} characters, so its redaction result is not cached. Further occurrences are not logged.", name.Length, property1: MaxCachedNameLength);
                }

                return CheckForRedactedKeyword(name);
            }

            var cache = Volatile.Read(ref cacheField);
            if (cache.TryGetValue(name, out var redacted))
            {
                return redacted;
            }

            redacted = CheckForRedactedKeyword(name);
            cache.AddOrReplace(ref cacheField, name, redacted);
            return redacted;
        }

        internal void SetConfig(HashSet<string> redactedIdentifiers, HashSet<string> redactedExcludedIdentifiers, HashSet<string> redactedTypes)
        {
#if NET6_0_OR_GREATER
            _redactKeywords.EnsureCapacity(_redactKeywords.Count + redactedIdentifiers.Count);
#endif
            foreach (var identifier in redactedIdentifiers)
            {
                _redactKeywords.Add(Normalize(identifier));
            }

            if (redactedIdentifiers.Count > 0)
            {
                _hasConfiguredKeywords = true;
            }

            foreach (var excluded in redactedExcludedIdentifiers)
            {
                _redactKeywords.Remove(Normalize(excluded));
            }

            _maxKeywordLength = GetMaxLength(_redactKeywords);

            foreach (var type in redactedTypes)
            {
                if (type.EndsWith('*'))
                {
#if NETCOREAPP3_1_OR_GREATER
                    _typeTrie.Insert(type[..^1]);
#else
                    var newTypeName = type.Substring(0, type.Length - 1);
                    _typeTrie.Insert(newTypeName);
#endif
                }
                else
                {
                    _redactedTypes.Add(type);
                }
            }

            // Results cached under the previous configuration may be stale.
            Volatile.Write(ref _typeCache, new RedactionCache<Type>(MaxCachedTypes));
            Volatile.Write(ref _keywordCache, new RedactionCache<string>(MaxCachedKeywords));
            Volatile.Write(ref _dataKeyCache, new RedactionCache<string>(MaxCachedDataKeys));
        }

        /// <summary>
        /// For unit tests only!
        /// </summary>
        internal void ResetInstance()
        {
            Interlocked.Exchange(ref _instance, new());
        }
    }
}
