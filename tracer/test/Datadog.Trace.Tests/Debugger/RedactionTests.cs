// <copyright file="RedactionTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Security;
using System.Text;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Snapshots;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using VerifyXunit;
using Xunit;

namespace Datadog.Trace.Tests.Debugger
{
    [CollectionDefinition(nameof(RedactionTests), DisableParallelization = true)]
    [Collection(nameof(RedactionTests))]
    [UsesVerify]
    public class RedactionTests : IDisposable
    {
        public RedactionTests()
        {
            Redaction.Instance.ResetInstance();
        }

        private interface IRedactedMarker
        {
        }

        public static IEnumerable<object[]> GetLongStringTestData()
        {
            var longKeyword = new string('x', 350) + "-api-key";
            var longExcludedKeyword = new string('y', 350) + "-api-key";

            return new List<object[]>
            {
                // Test long keywords
                new object[] { longKeyword, new[] { longKeyword }, false },
                new object[] { longKeyword.ToUpper(), new[] { longKeyword }, false },

                // Test long excluded keywords
                new object[] { "api-key", new[] { longExcludedKeyword }, true },

                // Test mixed lengths
                new object[] { longKeyword, new[] { "short-key" }, true },
                new object[] { "short-key", new[] { longExcludedKeyword }, true }
            };
        }

        public static IEnumerable<object[]> GetSpecialCharTestData()
        {
            return new List<object[]>
            {
                // Special characters in keywords
                new object[] { "test@keyword", Array.Empty<string>(), true },
                new object[] { "test@keyword", new[] { "testkeyword" }, false },
                new object[] { "$special-key", Array.Empty<string>(), true },
                new object[] { "$SPECIAL-KEY", new[] { "specialkey" }, false },

                // Multiple special characters
                new object[] { "@test$keyword@", new[] { "testkeyword" }, false },
                new object[] { "_test@keyword_", new[] { "test@keyword" }, false },

                // Mixed case with special chars
                new object[] { "API@TOKEN", new[] { "apitoken" }, false }
            };
        }

        public static IEnumerable<string> GetLongRedactedIdentifiers()
        {
            // Generate a mix of short and long identifiers
            yield return "api-key";
            yield return new string('x', 350) + "-api-key";
            yield return "short-key";
            yield return new string('y', 256) + "-token";
        }

        public static IEnumerable<object[]> RedactedValues()
        {
            yield return [new Uri("https://example.com/secret"), nameof(Uri)];
            yield return [new RedactedSecret(), nameof(RedactedSecret)];
            // A subclass of a redacted type, and an implementation of a redacted interface.
            yield return [new RedactedUri(), nameof(RedactedUri)];
            yield return [new MarkedSecret(), nameof(MarkedSecret)];
        }

        public static IEnumerable<object[]> ObjectTypedValuesHoldingRedactedTypes()
        {
            yield return [new ObjectFieldHolder(new Uri("https://example.com/secret")), "_value={redacted}"];
            yield return [new ObjectFieldHolder(new RedactedSecret()), "_value={redacted}"];
            // A subclass of a redacted type, and a string, which implements the redacted IComparable.
            yield return [new ObjectFieldHolder(new RedactedUri()), "_value={redacted}"];
            yield return [new ObjectFieldHolder("secret"), "_value={redacted}"];
            yield return [new List<object> { new Uri("https://example.com/secret") }, "[{redacted}]"];
        }

        public void Dispose()
        {
            Redaction.Instance.ResetInstance();
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("foobar", false)]
        [InlineData("@-_$", false)]
        [InlineData("password", true)]
        [InlineData("PassWord", true)]
        [InlineData("pass-word", true)]
        [InlineData("_Pass-Word_", true)]
        [InlineData("$pass_worD", true)]
        [InlineData("@passWord@", true)]
        [InlineData(" p@sswOrd ", false)]
        [InlineData("PASSWORD", true)]
        [InlineData("paSS@Word", true)]
        [InlineData("someprefix_password", false)]
        [InlineData("password_suffix", false)]
        [InlineData("some_password_suffix", false)]
        [InlineData("Password!", false)]
        [InlineData("!Password", false)]
        public void RedactedKeywordsTest(string keyword, bool shouldYield)
        {
            Assert.Equal(shouldYield, Redaction.Instance.IsRedactedKeyword(keyword));
        }

        [Theory]
        [InlineData("x-api-key", true)]
        [InlineData("x_api_key", true)]
        [InlineData("xapikey", true)]
        [InlineData("XApiKey", true)]
        [InlineData("X_Api-Key", true)]
        [InlineData("x_key", false)]
        public void ShouldRedactKeywordsTest(string keyword, bool shouldRedacted)
        {
            Assert.Equal(shouldRedacted, Redaction.Instance.ShouldRedact(keyword, typeof(string), out _));
        }

        [Theory]
        [InlineData("password", new[] { " " }, true)] // Basic case - no exclusions - empty
        [InlineData("password", new[] { "otherword" }, true)] // Exclusion list doesn't affect non-excluded word
        [InlineData("password", new[] { "password" }, false)] // Basic exclusion
        [InlineData("PassWord", new[] { "password" }, false)] // Case-insensitive exclusion
        [InlineData("pass-word", new[] { "password" }, false)] // Normalized form exclusion
        [InlineData("_Pass-Word_", new[] { "password" }, false)] // Complex normalization exclusion
        [InlineData("password", new[] { "_Pass-Word_" }, false)] // Complex normalization exclusion
        [InlineData("_Pass-Word_", new[] { "_Pass-Word_" }, false)] // Complex normalization exclusion
        [InlineData("password", new[] { "pass" }, true)] // Partial match shouldn't exclude
        [InlineData("x-api-key", new[] { "password" }, true)] // Different keyword not affected by exclusion
        [InlineData("x-api-key", new[] { "x-api-key" }, false)] // Exclude specific API keyword
        public void RedactedKeywords_WithExclusions_Test(string keyword, string[] excludedKeywords, bool shouldRedact)
        {
            // Arrange
            Redaction.Instance.SetConfig(["password", "x-api-key"], [.. excludedKeywords], new HashSet<string>());

            // Act
            var isRedacted = Redaction.Instance.IsRedactedKeyword(keyword);

            // Assert
            Assert.Equal(shouldRedact, isRedacted);
        }

        [Theory]
        [MemberData(nameof(GetLongStringTestData))]
        public void RedactedKeywords_LongStrings_Test(string keyword, string[] excludedKeywords, bool shouldRedact)
        {
            // Arrange
            var redactedIdentifiers = new HashSet<string>(GetLongRedactedIdentifiers());
            Redaction.Instance.SetConfig(redactedIdentifiers, [.. excludedKeywords], new HashSet<string>());

            // Act
            var isRedacted = Redaction.Instance.IsRedactedKeyword(keyword);

            // Assert
            Assert.Equal(shouldRedact, isRedacted);
        }

        [Theory]
        [MemberData(nameof(GetSpecialCharTestData))]
        public void RedactedKeywords_SpecialChars_Test(string keyword, string[] excludedKeywords, bool shouldRedact)
        {
            // Arrange
            var redactedIdentifiers = new HashSet<string> { "test@keyword", "$special-key", "api@token" };
            Redaction.Instance.SetConfig(redactedIdentifiers, [.. excludedKeywords], new HashSet<string>());

            // Act
            var isRedacted = Redaction.Instance.IsRedactedKeyword(keyword);

            // Assert
            Assert.Equal(shouldRedact, isRedacted);
        }

        [Theory]
        [InlineData(Redaction.MaxStackAllocChars)] // Largest stack buffer
        [InlineData(Redaction.MaxStackAllocChars + 1)] // Smallest pooled buffer
        public void IsRedactedKeyword_NormalizesAroundStackAllocLimit(int normalizedLength)
        {
            // Mixed case and separators force normalization, which must produce exactly the configured keyword.
            var keyword = new StringBuilder(normalizedLength);
            var name = new StringBuilder();
            for (var i = 0; i < normalizedLength; i++)
            {
                var c = (char)('a' + (i % 26));
                keyword.Append(c);
                name.Append(i % 2 == 0 ? char.ToUpperInvariant(c) : c);
                if (i % 10 == 0)
                {
                    name.Append('_');
                }
            }

            var redaction = new Redaction();
            redaction.SetConfig([keyword.ToString()], [], []);

            redaction.IsRedactedKeyword(name.ToString()).Should().BeTrue();
            redaction.IsRedactedKeyword(name.ToString(1, name.Length - 1)).Should().BeFalse();
        }

        [Theory]
        [InlineData(typeof(string), false)]
        [InlineData(typeof(List<string>), false)]
        [InlineData(null, false)]
        public void IsRedactedType_BasicTypes_Test(Type type, bool expected)
        {
            Assert.Equal(expected, Redaction.Instance.IsRedactedType(type));
        }

        [Theory]
        [InlineData(null, typeof(object), true)]
        [InlineData(null, typeof(IDisposable), true)]
        [InlineData(null, typeof(Exception), false)]
        [InlineData(null, typeof(object[]), false)]
        [InlineData("Namespace.Sensitive", typeof(Exception), true)]
        [InlineData("Namespace.Sensitive*", typeof(Exception), true)]
        [InlineData("Namespace.Sensitive*", typeof(Exception[]), true)]
        [InlineData("Namespace.Sensitive*", typeof(object[][]), true)]
        [InlineData("Namespace.Sensitive*", typeof(string[]), false)]
        [InlineData("Namespace.Sensitive*", typeof(string), false)]
        public void CanHaveRedactedRuntimeType_Test(string redactedType, Type declaredType, bool expected)
        {
            if (redactedType is not null)
            {
                Redaction.Instance.SetConfig([], [], [redactedType]);
            }

            Redaction.Instance.CanHaveRedactedRuntimeType(declaredType).Should().Be(expected);
        }

        [Fact]
        public void IsRedactedType_WithConfiguredTypes_Test()
        {
            // Arrange
            Redaction.Instance.SetConfig(
                new HashSet<string>(),
                new HashSet<string>(),
                new HashSet<string> { "System.Security.SecureString", "Namespace.Sensitive*" });

            // Act & Assert
            Redaction.Instance.IsRedactedType(typeof(SecureString)).Should().BeTrue();
        }

        [Fact]
        public void IsRedactedType_WithConfiguredUnderlyingNullableType_Test()
        {
            // Arrange
            Redaction.Instance.SetConfig(
                new HashSet<string>(),
                new HashSet<string>(),
                new HashSet<string> { "System.Guid" });

            // Act & Assert
            Assert.True(Redaction.Instance.IsRedactedType(typeof(Guid?)));
        }

        [Fact]
        public void IsRedactedType_WithConfiguredNullableWrapperType_Test()
        {
            // Arrange
            Redaction.Instance.SetConfig(
                new HashSet<string>(),
                new HashSet<string>(),
                new HashSet<string> { "System.Nullable*" });

            // Act & Assert
            Assert.True(Redaction.Instance.IsRedactedType(typeof(Guid?)));
        }

        [Fact]
        public void IsRedactedType_WithWildcardMatch_Test()
        {
            // Arrange
            Redaction.Instance.SetConfig(
                new HashSet<string>(),
                new HashSet<string>(),
                new HashSet<string> { "System.Security.*" });

            // Act & Assert
            Redaction.Instance.IsRedactedType(typeof(SecureString)).Should().BeTrue();
        }

        [Fact]
        public void SetConfig_EmptyConfigurations_Test()
        {
            // Arrange
            var emptySet = new HashSet<string>();

            // Act & Assert (should not throw)
            Redaction.Instance.SetConfig(emptySet, emptySet, emptySet);
        }

        [Fact]
        public void SetConfig_DuplicateEntries_Test()
        {
            // Arrange
            var redactedIds = new HashSet<string> { "password", "PASSWORD", "pass-word" };
            var excludedIds = new HashSet<string> { "good-password", "GOOD-PASSWORD" };

            // Act (should not throw)
            Redaction.Instance.SetConfig(redactedIds, excludedIds, new HashSet<string>());

            // Assert (all normalized versions should be treated the same)
            Assert.True(Redaction.Instance.IsRedactedKeyword("password"));
            Assert.True(Redaction.Instance.IsRedactedKeyword("PASSWORD"));
            Assert.False(Redaction.Instance.IsRedactedKeyword("good-password"));
            Assert.False(Redaction.Instance.IsRedactedKeyword("GOOD-PASSWORD"));
        }

        [Fact]
        public void IsRedactedKeyword_WhenCacheIsFull_StartsNewCache()
        {
            var redaction = new Redaction();
            for (var i = 0; i < Redaction.MaxCachedKeywords; i++)
            {
                redaction.IsRedactedKeyword("field" + i).Should().BeFalse();
            }

            redaction.CachedKeywordsCount.Should().Be(Redaction.MaxCachedKeywords);

            redaction.IsRedactedKeyword("Pass_Word").Should().BeTrue();
            redaction.CachedKeywordsCount.Should().Be(1);

            redaction.IsRedactedKeyword("Pass_Word").Should().BeTrue();
            redaction.IsRedactedKeyword("field0").Should().BeFalse();
            redaction.ShouldRedact("x-api-key", typeof(string), out var reason).Should().BeTrue();
            reason.Should().Be(RedactionReason.Identifier);
            redaction.CachedKeywordsCount.Should().Be(3);
        }

        [Fact]
        public void IsRedactedKeyword_LongName_IsCheckedButNotCached()
        {
            var redaction = new Redaction();

            redaction.IsRedactedKeyword("password" + new string('_', 600)).Should().BeTrue();
            redaction.IsRedactedKeyword(new string('a', 600)).Should().BeFalse();
            redaction.IsRedactedDataKey("Pass-Word" + new string('-', 600)).Should().BeTrue();
            redaction.CachedKeywordsCount.Should().Be(0);
            redaction.CachedDataKeysCount.Should().Be(0);
        }

        [Theory]
        [InlineData(Redaction.MaxCachedNameLength, 1)]
        [InlineData(Redaction.MaxCachedNameLength + 1, 0)]
        public void IsRedactedKeyword_NameLength_IsCachedOnlyUpToTheLimit(int length, int expectedCachedCount)
        {
            var redaction = new Redaction();

            redaction.IsRedactedKeyword(new string('a', length)).Should().BeFalse();

            redaction.CachedKeywordsCount.Should().Be(expectedCachedCount);
        }

#if NETCOREAPP3_1_OR_GREATER
        [Fact]
        public void CacheHits_DoNotAllocate()
        {
            var redaction = new Redaction();
            const int Iterations = 1000;

            // The first calls fill the caches. Only the following hits are measured.
            for (var i = 0; i < 2; i++)
            {
                redaction.ShouldRedact("customerName", typeof(Uri), out _);
                redaction.IsRedactedDataKey("customerKey");
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                redaction.ShouldRedact("customerName", typeof(Uri), out _);
                redaction.IsRedactedDataKey("customerKey");
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            allocated.Should().Be(0);
        }

        [Fact]
        public void LongCompilerGeneratedSourceName_DoesNotAllocate()
        {
            var redaction = new Redaction();
            var name = "<" + new string('x', Redaction.MaxCachedNameLength) + ">P";
            const int Iterations = 1000;

            // The first call may log that the name is too long to cache.
            var redacted = redaction.IsRedactedKeyword(name);

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Iterations; i++)
            {
                redacted |= redaction.IsRedactedKeyword(name);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            redacted.Should().BeFalse();
            allocated.Should().Be(0);
        }
#endif

        [Fact]
        public void TryGetCompilerGeneratedSourceName_StopsOnceLongerThanEveryKeyword()
        {
            var redaction = new Redaction();
            var name = "<" + new string('x', Redaction.MaxCachedNameLength) + ">P";

            redaction.TryGetCompilerGeneratedSourceName(name, out _, out _).Should().BeFalse();
        }

        [Fact]
        public void SetConfig_IdentifierLongerThanMaxCachedNameLength_IsRedacted()
        {
            var identifier = new string('x', Redaction.MaxCachedNameLength) + "-api-key";
            var redaction = new Redaction();

            redaction.SetConfig([identifier], [], []);

            redaction.IsRedactedKeyword(identifier).Should().BeTrue();
            redaction.IsRedactedKeyword(identifier.ToUpperInvariant()).Should().BeTrue();
            redaction.IsRedactedKeyword(identifier + "x").Should().BeFalse();
            redaction.IsRedactedKeyword("<" + identifier + ">P").Should().BeTrue();
            redaction.IsRedactedDataKey("<>3__" + identifier).Should().BeTrue();
        }

        [Fact]
        public void IsRedactedDataKey_UsesSeparateCache()
        {
            var redaction = new Redaction();
            redaction.IsRedactedKeyword("customerName").Should().BeFalse();

            for (var i = 0; i < Redaction.MaxCachedDataKeys; i++)
            {
                redaction.IsRedactedDataKey("key" + i).Should().BeFalse();
            }

            redaction.CachedDataKeysCount.Should().Be(Redaction.MaxCachedDataKeys);
            redaction.CachedKeywordsCount.Should().Be(1);

            redaction.IsRedactedDataKey("Pass_Word").Should().BeTrue();
            redaction.CachedDataKeysCount.Should().Be(1);
            redaction.CachedKeywordsCount.Should().Be(1);
        }

        [Fact]
        public void SnapshotDictionaryKeys_UseTheDataKeyCache()
        {
            // The first snapshot caches the names and types every snapshot of a dictionary uses.
            SnapshotHelper.GenerateSnapshot(new Dictionary<string, int> { { "warmUp", 1 } }, prettify: false);
            var keywords = Redaction.Instance.CachedKeywordsCount;
            var dataKeys = Redaction.Instance.CachedDataKeysCount;

            SnapshotHelper.GenerateSnapshot(new Dictionary<string, int> { { "firstKey", 1 }, { "secondKey", 2 } }, prettify: false);

            Redaction.Instance.CachedKeywordsCount.Should().Be(keywords);
            Redaction.Instance.CachedDataKeysCount.Should().Be(dataKeys + 2);
        }

#if NETCOREAPP3_1_OR_GREATER
        [Fact]
        public void IsRedactedType_CollectibleType_IsNotCached()
        {
            var redaction = new Redaction();
            redaction.SetConfig([], [], ["Collectible.SecretHolder"]);
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("RedactionCollectibleTypeTests"), AssemblyBuilderAccess.RunAndCollect);
            var type = assembly.DefineDynamicModule("Main").DefineType("Collectible.SecretHolder", TypeAttributes.Public).CreateType();

            type.IsCollectible.Should().BeTrue();
            redaction.IsRedactedType(type).Should().BeTrue();
            redaction.IsRedactedType(type).Should().BeTrue();
            redaction.CachedTypesCount.Should().Be(0);
        }
#endif

        [Fact]
        public void IsRedactedType_CachesResult()
        {
            var redaction = new Redaction();

            redaction.IsRedactedType(typeof(SecureString)).Should().BeTrue();
            redaction.IsRedactedType(typeof(SecureString)).Should().BeTrue();
            redaction.IsRedactedType(typeof(Uri)).Should().BeFalse();
            redaction.CachedTypesCount.Should().Be(2);
        }

        [Fact]
        public void SetConfig_ClearsCachedKeywordResults()
        {
            var redaction = new Redaction();
            redaction.IsRedactedKeyword("customerEmail").Should().BeFalse();
            redaction.IsRedactedKeyword("password").Should().BeTrue();
            redaction.IsRedactedDataKey("customerEmail").Should().BeFalse();
            redaction.IsRedactedDataKey("password").Should().BeTrue();

            redaction.SetConfig(["customer_email"], ["password"], []);

            redaction.IsRedactedKeyword("customerEmail").Should().BeTrue();
            redaction.IsRedactedKeyword("password").Should().BeFalse();
            redaction.IsRedactedDataKey("customerEmail").Should().BeTrue();
            redaction.IsRedactedDataKey("password").Should().BeFalse();
        }

        [Fact]
        public void SetConfig_ClearsCachedTypeResults()
        {
            var redaction = new Redaction();
            redaction.IsRedactedType(typeof(Uri)).Should().BeFalse();
            redaction.IsRedactedType(typeof(Version)).Should().BeFalse();

            redaction.SetConfig([], [], ["System.Uri", "System.Version"]);

            redaction.IsRedactedType(typeof(Uri)).Should().BeTrue();
            redaction.IsRedactedType(typeof(Version)).Should().BeTrue();
            redaction.ShouldRedact("endpoint", typeof(Uri), out var reason).Should().BeTrue();
            reason.Should().Be(RedactionReason.Type);
        }

        [Fact]
        public void Snapshot_UriTypedMemberHoldingRedactedSubclass_IsRedacted()
        {
            Redaction.Instance.SetConfig([], [], [typeof(RedactedUri).FullName]);
            var subclass = new RedactedUri();

            var member = GetCapturedValue(new ValueHolder<Uri>(subclass));

            subclass.ToStringCallCount.Should().Be(0);
            AssertRedactedType(member, nameof(RedactedUri));
        }

        [Theory]
        [MemberData(nameof(RedactedValues))]
        public void Snapshot_ObjectTypedMemberHoldingRedactedType_IsRedacted(object value, string expectedTypeName)
        {
            Redaction.Instance.SetConfig([], [], [typeof(Uri).FullName, typeof(RedactedSecret).FullName, typeof(IRedactedMarker).FullName]);

            var member = GetCapturedValue(new ValueHolder<object>(value));

            AssertRedactedType(member, expectedTypeName);
        }

        [Theory]
        [MemberData(nameof(ObjectTypedValuesHoldingRedactedTypes))]
        public void Dump_ObjectTypedValueHoldingRedactedType_IsRedacted(object holder, string expectedTemplate)
        {
            Redaction.Instance.SetConfig([], [], [typeof(Uri).FullName, typeof(RedactedSecret).FullName, typeof(IComparable).FullName]);

            DumpTemplate(holder).Should().Be(expectedTemplate);
        }

        [Theory]
        [InlineData("<password>k__BackingField", true)]
        [InlineData("<password>5__2", true)]
        [InlineData("<>3__password", true)]
        [InlineData("<password>P", true)]
        [InlineData("<password>i__Field", true)]
        [InlineData("<>1__state", false)]
        [InlineData("<>", false)]
        public void IsRedacted_CompilerGeneratedFieldName_ChecksTheSourceName(string fieldName, bool expected)
        {
            var redaction = new Redaction();

            redaction.IsRedactedKeyword(fieldName).Should().Be(expected);
            redaction.IsRedactedDataKey(fieldName).Should().Be(expected);
        }

        [Fact]
        public void IsRedactedKeyword_ConfiguredCompilerGeneratedName_MatchesTheFullName()
        {
            var redaction = new Redaction();
            redaction.SetConfig(["<credential>P"], [], []);

            redaction.IsRedactedKeyword("<credential>P").Should().BeTrue();
        }

        [Fact]
        public void IsRedactedKeyword_StateMachineFieldWithoutSourceName_IsNotCheckedBySuffix()
        {
            var redaction = new Redaction();
            redaction.SetConfig(["state", "current"], [], []);

            redaction.IsRedactedKeyword("<>1__state").Should().BeFalse();
            redaction.IsRedactedKeyword("<>2__current").Should().BeFalse();
            redaction.IsRedactedKeyword("<>3__state").Should().BeTrue();
        }

        [Fact]
        public void IsRedactedTypeOrInherited_AfterSetConfig_UsesTheNewConfig()
        {
            var redaction = new Redaction();
            redaction.IsRedactedTypeOrInherited(typeof(MarkedSecret)).Should().BeFalse();

            redaction.SetConfig([], [], [typeof(IRedactedMarker).FullName]);

            redaction.IsRedactedTypeOrInherited(typeof(MarkedSecret)).Should().BeTrue();
            redaction.IsRedactedType(typeof(MarkedSecret)).Should().BeFalse();
        }

        [Fact]
        public void IsRedactedRuntimeValue_RuntimeTypeIsTheDeclaredType_ReturnsFalse()
        {
            Redaction.Instance.SetConfig([], [], [typeof(RedactedSecret).FullName]);

            Redaction.IsRedactedRuntimeValue(new RedactedSecret(), typeof(RedactedSecret)).Should().BeFalse();
        }

        [Theory]
        [InlineData("password", typeof(System.Security.SecureString), RedactionReason.Identifier)]
        [InlineData("no-password", typeof(System.Security.SecureString), RedactionReason.Type)]
        [InlineData("nullable-guid", typeof(Guid?), RedactionReason.Type)]
        [InlineData("api_key", typeof(string), RedactionReason.Identifier)]
        [InlineData("normal", typeof(string), RedactionReason.None)]
        internal void ShouldRedact_CombinedScenarios_Test(string name, Type type, RedactionReason expectedReason)
        {
            // Arrange
            Redaction.Instance.SetConfig(
                new HashSet<string> { "api_key" },
                new HashSet<string>(),
                new HashSet<string> { "System.Security.SecureString", "System.Guid" });

            // Act
            bool result = Redaction.Instance.ShouldRedact(name, type, out var reason);

            // Assert
            Assert.Equal(expectedReason, reason);
            Assert.Equal(expectedReason != RedactionReason.None, result);
        }

        private static JToken GetCapturedValue(object holder)
        {
            var snapshot = SnapshotHelper.GenerateSnapshot(holder, prettify: false);
            return JObject.Parse(snapshot).SelectToken("debugger.snapshot.captures.return.locals.local0.fields.Value");
        }

        private static string DumpTemplate(object holder)
        {
            var scopeMembers = new MethodScopeMembers(new MethodScopeMembersParameters(1, 0))
            {
                InvocationTarget = new ScopeMember("this", typeof(object), null, ScopeMemberKind.This),
                Return = new ScopeMember("return", typeof(object), null, ScopeMemberKind.Return),
                Duration = new ScopeMember("@duration", typeof(TimeSpan), TimeSpan.Zero, ScopeMemberKind.Duration)
            };
            scopeMembers.AddMember(new ScopeMember("holder", holder.GetType(), holder, ScopeMemberKind.Local));
            var evaluator = new ProbeExpressionEvaluator(
                "test-probe",
                [new DebuggerExpression(string.Empty, @"{""ref"":""holder""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null,
                maxEvaluationTimeInMilliseconds: 30_000);

            var result = evaluator.Evaluate(scopeMembers);

            result.Errors.Should().BeNullOrEmpty();
            return result.Template;
        }

        private static void AssertRedactedType(JToken member, string typeName)
        {
            member.Should().NotBeNull();
            member.Value<string>("type").Should().Be(typeName);
            member.Value<string>("notCapturedReason").Should().Be("redactedType");
            member["value"].Should().BeNull();
            member["fields"].Should().BeNull();
        }

        private sealed class ValueHolder<T>(T value)
        {
            public T Value { get; } = value;
        }

        private sealed class ObjectFieldHolder(object value)
        {
            private readonly object _value = value;
        }

        private sealed class RedactedUri() : Uri("https://example.com/secret")
        {
            public int ToStringCallCount { get; private set; }

            public override string ToString()
            {
                ToStringCallCount++;
                return "customer-tostring";
            }
        }

        private sealed class RedactedSecret
        {
        }

        private sealed class MarkedSecret : IRedactedMarker
        {
        }
    }
}
