// <copyright file="DebuggerExpressionLanguageTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using AgileObjects.ReadableExpressions;
using Datadog.Trace.Debugger;
using Datadog.Trace.Debugger.Configurations.Models;
using Datadog.Trace.Debugger.Expressions;
using Datadog.Trace.Debugger.Models;
using Datadog.Trace.Debugger.Snapshots;
using Datadog.Trace.Logging;
using Datadog.Trace.TestHelpers;
using Datadog.Trace.Util;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;
using Datadog.Trace.Vendors.Serilog.Events;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Moq;
using VerifyTests;
using VerifyXunit;
using Xunit;

#if NET8_0_OR_GREATER
using System.Collections.Frozen;
#endif
#if !NETFRAMEWORK
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
#endif

namespace Datadog.Trace.Tests.Debugger
{
    [UsesVerify]
    public class DebuggerExpressionLanguageTests
    {
        private const int TestMaxEvaluationTimeInMilliseconds = 30_000;
        private const string SkippedItemProbeId = "skipped-item-probe";

        private const string DefaultDslTemplate = @"{""dsl"": ""Ignore""}";

        private const string DefaultJsonTemplate = @"{""Ignore"": ""Ignore""}";

        private const string CustomerDumpMarker = "DD_CUSTOMER_DUMP_MARKER";

        private const string ConditionsFolder = "Conditions";

        private const string TemplatesFolder = "Templates";

        private const string MetricsFolder = "Metrics";

        private const string GetMemberHeaders = @"{""getmember"":[{""ref"":""TargetLocal""},""headers""]}";

        private const string DumpTarget = @"{""ref"":""TargetLocal""}";

        private static int _staticExpressionInitializedCount;

        public DebuggerExpressionLanguageTests()
        {
            TestObject = new TestStruct
            {
                Collection = ["hello", "1st Item", "2nd item", "3rd item"],
                CollectionInt = [1, 2, 3],
                HashInt = [1, 2, 3],
                Array = ["first", "second"],
                CustomArray = [new TestStruct.NestedObject() { NestedString = "Nested" }, new TestStruct.ChildNestedObject() { NestedString = "Nested Child" }],
                Dictionary = new Dictionary<string, string>
                {
                    { "hello", "world" },
                    { "goodbye", "moon" },
                },
                IntNumber = 42,
                DoubleNumber = 3.14159,
                String = "Hello world!",
                Char = 'C',
                AnotherChar = 'A',
                BooleanValue = true,
                Null = null,
                NullableNullValue = null,
                NullableNotNullValue = new Guid("{00000000-0000-0000-0000-000000000000}"),
                Nested = new TestStruct.NestedObject { NestedString = "Hello from nested object", Nested = new TestStruct.NestedObject { NestedString = "Hello from another nested object" } },
                ChildNested = new TestStruct.ChildNestedObject(),
                ParentAsChildNested = new TestStruct.ChildNestedObject()
            };

            TestObject.Nested.CreateCircleRef();
        }

        internal enum StaticExpressionEnum
        {
            One = 1
        }

        internal TestStruct TestObject { get; set; }

        public static IEnumerable<object[]> SupportedSensitiveDictionaries()
        {
            const string secret = "TOP_SECRET_VALUE";
            yield return [new Dictionary<string, string> { { "password", secret }, { "public", "hello" } }];
            yield return [new SortedDictionary<string, string> { { "password", secret }, { "public", "hello" } }];
            yield return [new ConcurrentDictionary<string, string>(new[] { new KeyValuePair<string, string>("password", secret), new KeyValuePair<string, string>("public", "hello") })];
            yield return [new Hashtable { { "password", secret }, { "public", "hello" } }];
        }

        public static IEnumerable<object[]> DictionaryFieldHolders()
        {
            const string secret = "TOP_SECRET_VALUE";
            object[] holders =
            [
                new DumpIDictionaryFieldHolder(new Hashtable { { "password", secret }, { "public", "hello" } }),
                new DumpGenericIDictionaryFieldHolder(new Dictionary<string, string> { { "password", secret }, { "public", "hello" } }),
                new DumpGenericIReadOnlyDictionaryFieldHolder(new Dictionary<string, string> { { "password", secret }, { "public", "hello" } })
            ];

            foreach (var holder in holders)
            {
                yield return [holder, GetMemberHeaders];
                yield return [holder, DumpTarget];
            }

            // SortedList keeps its keys and values in arrays, which a field dump would print without key redaction.
            yield return [new DumpFieldHolder<object>(new SortedList<string, string> { { "password", secret }, { "public", "hello" } }), GetMemberHeaders];
            yield return [new DumpFieldHolder<IEnumerable<KeyValuePair<string, string>>>(new SortedList<string, string> { { "password", secret }, { "public", "hello" } }), GetMemberHeaders];
            yield return [new DumpFieldHolder<ICloneable>(new SortedList { { "password", secret }, { "public", "hello" } }), GetMemberHeaders];
        }

#if !NETFRAMEWORK
        public static IEnumerable<object[]> UnsupportedMicrosoftKeyValueCollections()
        {
            var logState = LogStateCapturingLogger.CaptureState();
            yield return [logState, DumpTarget, logState.GetType()];
            yield return [new DumpFieldHolder<object>(logState), GetMemberHeaders, typeof(object)];
            yield return [new DumpFieldHolder<HttpRequestHeaders>(new HttpRequestMessage().Headers), GetMemberHeaders, typeof(HttpRequestHeaders)];
#if NET8_0_OR_GREATER
            var frozen = new Dictionary<string, string> { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } }.ToFrozenDictionary();
            yield return [new DumpFieldHolder<object>(frozen), GetMemberHeaders, typeof(object)];
            yield return [new DumpFieldHolder<IEnumerable<KeyValuePair<string, string>>>(frozen), GetMemberHeaders, typeof(IEnumerable<KeyValuePair<string, string>>)];

            // A Nullable shows its underlying type's name.
            yield return [new DumpFieldHolder<HttpHeadersNonValidated?>(new HttpRequestMessage().Headers.NonValidated), GetMemberHeaders, typeof(HttpHeadersNonValidated)];
#endif
        }
#endif

        public static IEnumerable<object[]> IndexerArgumentsImplicitlyConvertibleToInt32()
        {
            yield return [(sbyte)1];
            yield return [(byte)1];
            yield return [(short)1];
            yield return [(ushort)1];
            yield return [(char)1];
        }

        public static IEnumerable<object[]> SensitiveDictionaryValueOperations()
        {
            yield return
            [
                """
                { "contains": [ "@value", "TOP_SECRET" ] }
                """
            ];
            yield return
            [
                """
                { "startsWith": [ "@value", "TOP" ] }
                """
            ];
            yield return
            [
                """
                { "endsWith": [ "@value", "VALUE" ] }
                """
            ];
            yield return
            [
                """
                { "matches": [ "@value", "TOP_.*" ] }
                """
            ];
            yield return
            [
                """
                { "eq": [ { "substring": [ "@value", 0, 10 ] }, "TOP_SECRET" ] }
                """
            ];
            yield return
            [
                """
                { "gt": [ { "len": "@value" }, 10 ] }
                """
            ];
        }

        public static IEnumerable<object[]> CompilerGeneratedSensitiveFields()
        {
            yield return [new PrimaryConstructorHolder("TOP_SECRET_VALUE"), "<password>P"];
            yield return [new { Password = "TOP_SECRET_VALUE" }, "<Password>i__Field"];
            yield return [CompilerGeneratedFieldTargets.StartedIteratorWithHoistedPassword(), "<password>5__"];
            yield return [CompilerGeneratedFieldTargets.IteratorWithPasswordParameter("TOP_SECRET_VALUE"), "<>3__"];
        }

        public static IEnumerable<object[]> TemplatesResources()
        {
            var sourceFilePath = GetSourceFilePath();
            var path = Path.Combine(sourceFilePath, "..", "ProbeExpressionsResources", TemplatesFolder);
            return Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly).Select(file => new object[] { file });
        }

        public static IEnumerable<object[]> ConditionsResources()
        {
            var sourceFilePath = GetSourceFilePath();
            var path = Path.Combine(sourceFilePath, "..", "ProbeExpressionsResources", ConditionsFolder);
            return Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly).Select(file => new object[] { file });
        }

        public static IEnumerable<object[]> MetricsResources()
        {
            var sourceFilePath = GetSourceFilePath();
            var path = Path.Combine(sourceFilePath, "..", "ProbeExpressionsResources", MetricsFolder);
            return Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly).Select(file => new object[] { file });
        }

        public static string GetSourceFilePath([CallerFilePath] string sourceFilePath = null)
        {
            return sourceFilePath ?? throw new InvalidOperationException("Can't obtain source file path");
        }

        [SkippableTheory]
        [MemberData(nameof(TemplatesResources))]
        public async Task TestTemplates(string expressionTestFilePath)
        {
            await Test(expressionTestFilePath);
        }

        [Theory]
        [MemberData(nameof(ConditionsResources))]
        public async Task TestConditions(string expressionTestFilePath)
        {
            await Test(expressionTestFilePath);
        }

        [Theory]
        [MemberData(nameof(MetricsResources))]
        public async Task TestMetrics(string expressionTestFilePath)
        {
            await Test(expressionTestFilePath);
        }

        [Fact]
        public void ProbeExpressionParser_MethodReflectionCache_UsesStructuralParameterKeys()
        {
            var first = new ProbeExpressionParserHelper.ReflectionMethodIdentifier(typeof(string), nameof(string.Contains), [typeof(string)], null);
            var second = new ProbeExpressionParserHelper.ReflectionMethodIdentifier(typeof(string), nameof(string.Contains), [typeof(string)], null);

            second.Should().Be(first);
            second.GetHashCode().Should().Be(first.GetHashCode());
        }

        [Fact]
        public void ProbeExpressionParser_GenericMethodReflectionCache_UsesStructuralGenericArgumentKeys()
        {
            var first = new ProbeExpressionParserHelper.ReflectionMethodIdentifier(
                typeof(InstanceOfHelper),
                nameof(InstanceOfHelper.IsInstanceOf),
                [typeof(int), typeof(string)],
                [typeof(int)]);
            var second = new ProbeExpressionParserHelper.ReflectionMethodIdentifier(
                typeof(InstanceOfHelper),
                nameof(InstanceOfHelper.IsInstanceOf),
                [typeof(int), typeof(string)],
                [typeof(int)]);

            second.Should().Be(first);
            second.GetHashCode().Should().Be(first.GetHashCode());
        }

        [Fact]
        public void ProbeExpressionParser_GenericMethodReflection_UsesExactNonGenericParameterTypes()
        {
            var method = ProbeExpressionParserHelper.GetMethodByReflection(
                typeof(SameParameterNameOverloads),
                nameof(SameParameterNameOverloads.Match),
                [typeof(string), typeof(string)],
                [typeof(string)]);

            method.Invoke(null, ["value", "generic"]).Should().Be("system");
        }

        [Fact]
        public void ProbeExpressionParser_GenericMethodReflection_MatchesOpenGenericParameterDefinitions()
        {
            var method = ProbeExpressionParserHelper.GetMethodByReflection(
                typeof(Enumerable),
                nameof(Enumerable.Where),
                [typeof(IEnumerable<>), typeof(Func<,>)],
                [typeof(string)]);

            method.GetParameters()[0].ParameterType.GetGenericTypeDefinition().Should().Be(typeof(IEnumerable<>));
        }

        [Fact]
        public void ProbeExpressionParser_ObjectReturnType_AllowsValueTypeResults()
        {
            // Arrange
            var scopeMembers = CreateScopeMembers();
            const string json = """
                                {
                                  "ref": "@duration"
                                }
                                """;

            // Act
            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            // Assert
            Assert.NotNull(result);
            Assert.IsType<TimeSpan>(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_IntKeyDictionaryIndex_ReturnsValue()
        {
            var scopeMembers = CreateScopeMembers();
            var dictionary = new Dictionary<int, int> { { 1, 1 }, { 4, 4 } };
            scopeMembers.AddMember(new ScopeMember("IntDictionaryLocal", dictionary.GetType(), dictionary, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "index": [
                                    { "ref": "IntDictionaryLocal" },
                                    4
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<int>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal(4, result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_MissingIntKeyDictionaryIndex_ReturnsNull()
        {
            var scopeMembers = CreateScopeMembers();
            var dictionary = new Dictionary<int, int> { { 1, 1 } };
            scopeMembers.AddMember(new ScopeMember("IntDictionaryLocal", dictionary.GetType(), dictionary, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "index": [
                                    { "ref": "IntDictionaryLocal" },
                                    4
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Null(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Theory]
        [MemberData(nameof(IndexerArgumentsImplicitlyConvertibleToInt32))]
        public void ProbeExpressionParser_ImplicitInt32ListIndex_ReturnsValue(object index)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("IndexLocal", index.GetType(), index, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "index": [
                                    { "ref": "CollectionLocal" },
                                    { "ref": "IndexLocal" }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal("1st Item", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_FractionalListIndex_ReturnsEvaluationError()
        {
            var scopeMembers = CreateScopeMembers();

            const string json = """
                                {
                                  "index": [
                                    { "ref": "CollectionLocal" },
                                    1.9
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            Assert.Single(compiled.Errors);
        }

        [Fact]
        public void ProbeExpressionParser_NonNullableValueTypeComparedToNull_DoesNotThrow()
        {
            var scopeMembers = CreateScopeMembers();

            const string equalsJson = """
                                      {
                                        "eq": [
                                          { "ref": "IntLocal" },
                                          null
                                        ]
                                      }
                                      """;

            const string notEqualsJson = """
                                         {
                                           "ne": [
                                             { "ref": "IntLocal" },
                                             null
                                           ]
                                         }
                                         """;

            var equalsCompiled = ProbeExpressionParser<bool>.ParseExpression(equalsJson, scopeMembers);
            var equalsResult = EvaluateCompiled(equalsCompiled, scopeMembers);

            Assert.False(equalsResult);
            Assert.True(equalsCompiled.Errors == null || equalsCompiled.Errors.Length == 0);

            var notEqualsCompiled = ProbeExpressionParser<bool>.ParseExpression(notEqualsJson, scopeMembers);
            var notEqualsResult = EvaluateCompiled(notEqualsCompiled, scopeMembers);

            Assert.True(notEqualsResult);
            Assert.True(notEqualsCompiled.Errors == null || notEqualsCompiled.Errors.Length == 0);
        }

        [Theory]
        [InlineData("3.14159", 3.14159, false)]
        [InlineData("3.14159", 3.14159, true)]
        [InlineData("-5", -5, false)]
        [InlineData("-5", -5, true)]
        public void ProbeExpressionParser_NumericLiteral_DoesNotDependOnCurrentCulture(string literal, object localValue, bool useAdverseCulture)
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                if (useAdverseCulture)
                {
                    // Build the culture explicitly rather than using e.g. de-DE, because without ICU (globalization-invariant
                    // mode, e.g. on Alpine) every predefined culture formats like the invariant culture
                    var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                    culture.NumberFormat.NumberDecimalSeparator = ",";
                    culture.NumberFormat.NumberGroupSeparator = ".";
                    culture.NumberFormat.NegativeSign = ((char)0x2212).ToString(); // U+2212 MINUS SIGN, used by e.g. sv-SE under ICU
                    CultureInfo.CurrentCulture = culture;

                    string.Format(CultureInfo.CurrentCulture, "{0}", localValue).Should().NotBe(literal, "the current culture must format the literal differently for this test to be meaningful");
                }

                var scopeMembers = CreateScopeMembers();
                scopeMembers.AddMember(new ScopeMember("NumericLocal", localValue.GetType(), localValue, ScopeMemberKind.Local));

                var json = $$"""{ "eq": [ { "ref": "NumericLocal" }, {{literal}} ] }""";

                var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);

                compiled.Errors.Should().BeNullOrEmpty();
                EvaluateCompiled(compiled, scopeMembers).Should().BeTrue($"the literal {literal} should equal the local value {localValue}");
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Fact]
        public void ProbeExpressionParser_ValueTypeNull_UsesDefaultValue()
        {
            // Arrange
            var scopeMembers = CreateScopeMembers();
            scopeMembers.Duration = new ScopeMember("@duration", typeof(TimeSpan), null, ScopeMemberKind.Duration);

            const string json = """
                                {
                                  "ref": "@duration"
                                }
                                """;

            // Act
            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            // Assert
            Assert.NotNull(result);
            Assert.IsType<TimeSpan>(result);
            Assert.Equal(default(TimeSpan), (TimeSpan)result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_OpenGenericReferenceTypeParameter_CanCompileExpression()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(GenericReferenceTypeTarget<>), new GenericReferenceTypeTarget<string>(), ScopeMemberKind.This);

            const string json = """
                                {
                                  "ref": "this"
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers, typeof(GenericReferenceTypeTarget<>));
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.IsType<GenericReferenceTypeTarget<string>>(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressions_EvaluatesObjectValues()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition("inputValue", new DebuggerExpression(string.Empty, @"{""ref"":""StringArg""}", null), default),
                    new CaptureExpressionDefinition("collection_first_element", new DebuggerExpression(string.Empty, @"{""index"":[{""ref"":""CollectionLocal""},0]}", null), default),
                    new CaptureExpressionDefinition("dictionary_value", new DebuggerExpression(string.Empty, @"{""index"":[{""ref"":""DictionaryLocal""},""goodbye""]}", null), default),
                    new CaptureExpressionDefinition("nested_field", new DebuggerExpression(string.Empty, @"{""getmember"":[{""ref"":""NestedObjectLocal""},""NestedString""]}", null), default)
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.EvaluationBudget.IsInitialized.Should().BeTrue();
            result.CaptureExpressionCount.Should().Be(4);
            result.CaptureExpressions.Should().HaveCountGreaterThanOrEqualTo(result.CaptureExpressionCount);
            result.CaptureExpressions[0].Name.Should().Be("inputValue");
            result.CaptureExpressions[0].Value.Should().Be("Hello world!");
            result.CaptureExpressions[0].Type.Should().Be(typeof(string));
            result.CaptureExpressions[1].Value.Should().Be("hello");
            result.CaptureExpressions[2].Value.Should().Be("moon");
            result.CaptureExpressions[3].Value.Should().Be("Hello from nested object");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilter_StopsAfterCaptureLimitAndOneExtraMatch()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FilteredCollectionLocal", typeof(List<string>), new List<string> { "hello", "world", "again" }, ScopeMemberKind.Local));
            var captureLimitInfo = new CaptureLimitInfo(
                MaxReferenceDepth: 5,
                MaxCollectionSize: 1,
                MaxLength: 255,
                MaxFieldCount: 20);
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(string.Empty, @"{""filter"":[{""ref"":""FilteredCollectionLocal""},{""gt"":[{""len"":""@it""},0]}]}", null),
                        captureLimitInfo)
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeTrue();
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilter_UnderCaptureLimitDoesNotTruncate()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FilteredCollectionLocal", typeof(List<string>), new List<string> { "hello", "moon", "cat" }, ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(string.Empty, @"{""filter"":[{""ref"":""FilteredCollectionLocal""},{""gt"":[{""len"":""@it""},4]}]}", null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 2, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeFalse();
            ((IEnumerable<string>)result.CaptureExpressions[0].Value).Should().ContainSingle().Which.Should().Be("hello");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilter_CanReferenceMethodScopeMembersInPredicate()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FilteredCollectionLocal", typeof(List<int>), new List<int> { 1, 2, 3, 4 }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("FilterThresholdLocal", typeof(int), 2, ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(string.Empty, @"{""filter"":[{""ref"":""FilteredCollectionLocal""},{""gt"":[""@it"",{""ref"":""FilterThresholdLocal""}]}]}", null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 2, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(2);
            filtered.WasTruncated.Should().BeFalse();
            ((IEnumerable<int>)result.CaptureExpressions[0].Value).Should().Equal(3, 4);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionParser_AnyPredicate_CanReferenceMethodScopeMembers()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FilterThresholdLocal", typeof(int), 2, ScopeMemberKind.Local));
            const string json = """
                                {
                                  "any": [
                                    { "ref": "CollectionIntLocal" },
                                    { "gt": [ "@it", { "ref": "FilterThresholdLocal" } ] }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Theory]
        [InlineData("any")]
        [InlineData("all")]
        public void ProbeExpressionParser_PredicateWithUndefinedSource_DoesNotAddSecondaryCollectionError(string operation)
        {
            var scopeMembers = CreateScopeMembers();
            var json = $$"""
                         {
                           "{{operation}}": [
                             { "ref": "MissingCollectionLocal" },
                             true
                           ]
                         }
                         """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            compiled.Errors.Should().ContainSingle();
            compiled.Errors[0].Message.Should().Contain("The property or field does not exist");
        }

        [Fact]
        public void ProbeExpressionParser_FilterWithUndefinedSource_DoesNotAddSecondaryCollectionError()
        {
            var scopeMembers = CreateScopeMembers();
            const string json = """
                                {
                                  "filter": [
                                    { "ref": "MissingCollectionLocal" },
                                    true
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            compiled.Errors.Should().ContainSingle();
            compiled.Errors[0].Message.Should().Contain("The property or field does not exist");
        }

        [Fact]
        public void ProbeExpressionParser_NestedFilterWithUndefinedSource_DoesNotAddSecondaryCollectionError()
        {
            var scopeMembers = CreateScopeMembers();
            const string json = """
                                {
                                  "filter": [
                                    {
                                      "filter": [
                                        { "ref": "MissingCollectionLocal" },
                                        true
                                      ]
                                    },
                                    true
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseCaptureExpression(
                json,
                scopeMembers,
                new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 2, MaxLength: 255, MaxFieldCount: 20));
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            compiled.Errors.Should().ContainSingle();
            compiled.Errors[0].Message.Should().Contain("The property or field does not exist");
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootDictionaryFilter_KeepsDictionaryMetadata()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "FilteredDictionaryLocal",
                typeof(Dictionary<string, string>),
                new Dictionary<string, string>
                {
                    { "one", "first" },
                    { "two", "second" },
                    { "three", "third" },
                },
                ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(string.Empty, @"{""filter"":[{""ref"":""FilteredDictionaryLocal""},{""contains"":[""@value"",""i""]}]}", null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 1, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeTrue();
            filtered.IsDictionary.Should().BeTrue();
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilterChain_StopsAfterCaptureLimitAndOneExtraMatch()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FilterChainCollectionLocal", typeof(List<string>), new List<string> { "a", "bb", "ccc", "dddd", "ddddd" }, ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(
                            string.Empty,
                            @"{""filter"":[{""filter"":[{""ref"":""FilterChainCollectionLocal""},{""gt"":[{""len"":""@it""},1]}]},{""startsWith"":[""@it"",""d""]}]}",
                            null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 1, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeTrue();
            ((IEnumerable<string>)result.CaptureExpressions[0].Value).Should().ContainSingle().Which.Should().Be("dddd");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilter_MaterializesNestedFilterUnderIndex()
        {
            var scopeMembers = CreateScopeMembers();
            var nestedCollections = new List<List<string>>
            {
                new() { "a" },
                new() { "hello", "world", "again" },
            };
            scopeMembers.AddMember(new ScopeMember("NestedCollectionsLocal", typeof(List<List<string>>), nestedCollections, ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(
                            string.Empty,
                            @"{""filter"":[{""index"":[{""filter"":[{""ref"":""NestedCollectionsLocal""},{""gt"":[{""len"":""@it""},1]}]},0]},{""gt"":[{""len"":""@it""},0]}]}",
                            null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 1, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeTrue();
            ((IEnumerable<string>)result.CaptureExpressions[0].Value).Should().ContainSingle().Which.Should().Be("hello");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionRootFilter_MaterializesNestedDictionaryFilterUnderIndex()
        {
            var scopeMembers = CreateScopeMembers();
            var dictionary = new Dictionary<string, List<string>>
            {
                { "first", new List<string> { "skip" } },
                { "target", new List<string> { "alpha", "beta", "gamma" } },
            };
            scopeMembers.AddMember(new ScopeMember("NestedDictionaryLocal", typeof(Dictionary<string, List<string>>), dictionary, ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filtered",
                        new DebuggerExpression(
                            string.Empty,
                            @"{""filter"":[{""getmember"":[{""index"":[{""filter"":[{""ref"":""NestedDictionaryLocal""},{""eq"":[""@key"",""target""]}]},0]},""Value""]},{""gt"":[{""len"":""@it""},0]}]}",
                            null),
                        new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 1, MaxLength: 255, MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().BeAssignableTo<IBoundedCaptureCollectionResult>();
            var filtered = (IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value;
            filtered.Count.Should().Be(1);
            filtered.WasTruncated.Should().BeTrue();
            ((IEnumerable<string>)result.CaptureExpressions[0].Value).Should().ContainSingle().Which.Should().Be("alpha");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void FilterEvaluationHelpers_FilterForCapture_StopsAfterLimitAndOneExtraMatch()
        {
            var collection = new CountingEnumerable<string>(["hello", "world", "again"]);
            var budget = EvaluationBudget.Create(TestMaxEvaluationTimeInMilliseconds);

            var result = FilterEvaluationHelpers.FilterForCapture(collection, static (string value, ref EvaluationBudget _) => value.Length > 0, ref budget, maxCollectionSize: 1, isDictionary: false);

            result.Count.Should().Be(1);
            result.WasTruncated.Should().BeTrue();
            collection.VisitedItems.Should().Be(2);
        }

        [Fact]
        public void ProbeExpressionEvaluator_LenOfFilter_KeepsExactSemantics()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition(
                        "filteredLength",
                        new DebuggerExpression(string.Empty, @"{""len"":{""filter"":[{""ref"":""CollectionLocal""},{""gt"":[{""len"":""@it""},4]}]}}", null),
                        new CaptureLimitInfo(
                            MaxReferenceDepth: 5,
                            MaxCollectionSize: 1,
                            MaxLength: 255,
                            MaxFieldCount: 20))
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().Be(4);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressions_DoesNotCaptureParseFailures()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition("invalid", new DebuggerExpression(string.Empty, @"{""gt"":[{""ref"":""StringArg""},2]}", null), default)
                ]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(0);
            result.CaptureExpressions.Should().BeNull();
            result.Errors.Should().NotBeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ResolvedCustomerType_EvaluatesCondition()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var typeName = typeof(TestStruct.NestedObject).FullName;
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", typeName), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_CustomerTypeName_RequiresExactCasing()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var typeName = typeof(TestStruct.NestedObject).FullName.ToUpperInvariant();
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", typeName), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle();
                result.Errors[0].Message.Should().Contain("unknown type");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ValueType_EvaluatesCondition()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""IntLocal""}", typeof(int).FullName), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Theory]
        [InlineData("string")]
        [InlineData("int")]
        [InlineData("double")]
        public void ProbeExpressionParser_InstanceOf_BclAlias_EvaluatesCondition(string typeName)
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var source = typeName.Equals("string", StringComparison.OrdinalIgnoreCase)
                                 ? @"{""ref"":""StringLocal""}"
                                 : typeName.Equals("int", StringComparison.OrdinalIgnoreCase)
                                     ? @"{""ref"":""IntLocal""}"
                                     : @"{""ref"":""DoubleLocal""}";
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(source, typeName), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Theory]
        [InlineData("string")]
        [InlineData("System.String")]
        [InlineData("int")]
        [InlineData("System.Int32")]
        [InlineData("Guid")]
        [InlineData("System.Guid")]
        [InlineData("DateTime")]
        [InlineData("System.DateTimeOffset")]
        [InlineData("TimeSpan")]
        [InlineData("Type")]
        [InlineData("Exception")]
        [InlineData("Enum")]
        [InlineData("ValueType")]
        [InlineData("Array")]
        [InlineData("IntPtr")]
        public void ProbeExpressionParser_InstanceOf_KnownBclType_DoesNotScanAssemblies(string typeName)
        {
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => throw new InvalidOperationException("Assembly scanning should not run for BCL aliases."));

                object value = typeName switch
                {
                    { } name when name.IndexOf("String", StringComparison.OrdinalIgnoreCase) >= 0 => "hello",
                    { } name when name.IndexOf("Int32", StringComparison.OrdinalIgnoreCase) >= 0 || name.Equals("int", StringComparison.OrdinalIgnoreCase) => 42,
                    { } name when name.IndexOf("Guid", StringComparison.OrdinalIgnoreCase) >= 0 => Guid.NewGuid(),
                    { } name when name.IndexOf("DateTimeOffset", StringComparison.OrdinalIgnoreCase) >= 0 => DateTimeOffset.UtcNow,
                    { } name when name.IndexOf("DateTime", StringComparison.OrdinalIgnoreCase) >= 0 => DateTime.UtcNow,
                    { } name when name.IndexOf("TimeSpan", StringComparison.OrdinalIgnoreCase) >= 0 => TimeSpan.FromSeconds(1),
                    { } name when name.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0 => new Exception(),
                    { } name when name.IndexOf("Enum", StringComparison.OrdinalIgnoreCase) >= 0 => DayOfWeek.Friday,
                    { } name when name.IndexOf("ValueType", StringComparison.OrdinalIgnoreCase) >= 0 => 42,
                    { } name when name.IndexOf("Array", StringComparison.OrdinalIgnoreCase) >= 0 => Array.Empty<string>(),
                    { } name when name.IndexOf("Type", StringComparison.OrdinalIgnoreCase) >= 0 => typeof(string),
                    { } name when name.IndexOf("IntPtr", StringComparison.OrdinalIgnoreCase) >= 0 => new IntPtr(42),
                    _ => throw new InvalidOperationException($"Unexpected test case: {typeName}")
                };

                InstanceOfHelper.IsInstanceOf((object)value, typeName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Theory]
        [InlineData("System.String, mscorlib")]
        [InlineData("System.String, System.Runtime")]
        [InlineData("System.String, System.Private.CoreLib")]
        [InlineData("System.String, netstandard")]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedBclType_DoesNotScanAssemblies(string typeName)
        {
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => throw new InvalidOperationException("Assembly scanning should not run for BCL aliases."));

                InstanceOfHelper.IsInstanceOf("hello", typeName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedBclAlias_RequiresFullyQualifiedClrTypeName()
        {
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => throw new InvalidOperationException("Assembly scanning should not run for framework aliases."));

                Action lookup = () => InstanceOfHelper.ResolveType("string, mscorlib");

                lookup.Should().Throw<Exception>().WithMessage("*must be a fully qualified type name*");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Theory]
        [InlineData("System.Collections.Generic.List`1[[System.String, mscorlib]], mscorlib")]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedFrameworkType_DoesNotScanAssemblies(string typeName)
        {
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => throw new InvalidOperationException("Assembly scanning should not run for framework aliases."));

                InstanceOfHelper.IsInstanceOf(new List<string>(), typeName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedFrameworkGenericTypeWithLoadedArgument_EvaluatesCondition()
        {
            var argumentAssembly = CreateDynamicAssembly(
                "InstanceOfFrameworkGenericArgumentAssembly",
                "FrameworkGenericArgument.Argument");

            try
            {
                var argumentType = argumentAssembly.GetType("FrameworkGenericArgument.Argument");
                var listType = typeof(List<>).MakeGenericType(argumentType);
                var instance = Activator.CreateInstance(listType);
                var typeName = "System.Collections.Generic.List`1[[FrameworkGenericArgument.Argument, InstanceOfFrameworkGenericArgumentAssembly]], mscorlib";
                InstanceOfHelper.SetAssemblyProviderForTests(() => [argumentAssembly]);

                InstanceOfHelper.IsInstanceOf(instance, typeName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LoadedGenericTypeWithLoadedArgument_EvaluatesCondition()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfLoadedGenericAssembly",
                "LoadedGeneric.GenericType`1",
                "LoadedGeneric.GenericArgument");

            try
            {
                var genericArgument = assembly.GetType("LoadedGeneric.GenericArgument");
                var genericType = assembly.GetType("LoadedGeneric.GenericType`1").MakeGenericType(genericArgument);
                var instance = Activator.CreateInstance(genericType);
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                InstanceOfHelper.IsInstanceOf(instance, genericType.FullName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LoadedGenericTypeWithKnownFrameworkArgument_EvaluatesCondition()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfLoadedGenericFrameworkArgumentAssembly",
                "LoadedGenericFrameworkArgument.GenericType`1");
            var genericType = assembly.GetType("LoadedGenericFrameworkArgument.GenericType`1").MakeGenericType(typeof(string));
            var instance = Activator.CreateInstance(genericType);
            var typeName = "LoadedGenericFrameworkArgument.GenericType`1[[System.String, mscorlib]]";

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                InstanceOfHelper.IsInstanceOf(instance, typeName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LoadedGenericTypeWithUnloadedArgument_DoesNotLoadArgumentAssembly()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfGenericDefinitionAssembly",
                "GenericDefinition.GenericType`1");
            var unloadedArgumentAssemblyName = $"InstanceOfUnloadedGenericArgumentAssembly_{Guid.NewGuid():N}";
            var typeName = $"GenericDefinition.GenericType`1[[Unloaded.Argument, {unloadedArgumentAssemblyName}]]";

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                Action lookup = () => InstanceOfHelper.ResolveType(typeName);

                lookup.Should().Throw<Exception>().WithMessage("*unknown type*");
                AppDomain.CurrentDomain.GetAssemblies()
                         .Should()
                         .NotContain(a => a.GetName().Name == unloadedArgumentAssemblyName);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_GenericArgumentAssemblyRequiresExactIdentity()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfGenericArgumentVersionAssembly",
                "GenericArgumentVersion.GenericType`1",
                "GenericArgumentVersion.GenericArgument");
            var argumentAssemblyName = assembly.GetName().Name;
            var typeName = $"GenericArgumentVersion.GenericType`1[[GenericArgumentVersion.GenericArgument, {argumentAssemblyName}, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null]]";

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                Action lookup = () => InstanceOfHelper.ResolveType(typeName);

                lookup.Should().Throw<Exception>().WithMessage("*unknown type*");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_CustomerSimpleName_ReportsRuntimeError()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", "NestedObject"), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle();
                result.Errors[0].Message.Should().Contain("must be a fully qualified type name");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedTypeName_EvaluatesCondition()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var type = typeof(TestStruct.NestedObject);

                InstanceOfHelper.IsInstanceOf(TestObject.Nested, $"{type.FullName}, {type.Assembly.GetName().Name}").Should().BeTrue();
                InstanceOfHelper.IsInstanceOf(TestObject.Nested, type.AssemblyQualifiedName).Should().BeTrue();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedCustomerType_ScansLoadedAssembliesOnly()
        {
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => []);

                Action lookup = () => InstanceOfHelper.ResolveType("Unknown.CustomerType, UnknownCustomerAssembly");

                lookup.Should().Throw<Exception>().WithMessage("*unknown type*");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ResolvedCustomerType_EvaluatesTemplate()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var typeName = typeof(TestStruct.NestedObject).FullName;
                var evaluator = CreateEvaluator(
                    templates: [new(null, null, "instanceof: "), new(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", typeName), null)],
                    condition: null,
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Template.Should().Be("instanceof: True");
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ResolvedCustomerType_EvaluatesCaptureExpression()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var typeName = typeof(TestStruct.NestedObject).FullName;
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: null,
                    metric: null,
                    spanDecorations: null,
                    captureExpressions:
                    [
                        new CaptureExpressionDefinition("is_nested", new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", typeName), null), default)
                    ]);

                ExpressionEvaluationResult result = default;
                evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

                result.CaptureExpressionCount.Should().Be(1);
                result.CaptureExpressions[0].Name.Should().Be("is_nested");
                result.CaptureExpressions[0].Value.Should().Be(true);
                result.CaptureExpressions[0].Type.Should().Be(typeof(bool));
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ResolvedCustomerType_EvaluatesSpanDecoration()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var typeName = typeof(TestStruct.NestedObject).FullName;
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: null,
                    metric: null,
                    spanDecorations:
                    [
                        new KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>(
                            new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", typeName), null),
                            [new KeyValuePair<string, DebuggerExpression?[]>("tag", [new DebuggerExpression(null, null, "decorated")])])
                    ],
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Decorations.Should().ContainSingle();
                result.Decorations[0].TagName.Should().Be("tag");
                result.Decorations[0].Value.Should().Be("decorated");
                result.Decorations[0].Errors.Should().BeNullOrEmpty();
                result.Errors.Should().BeNullOrEmpty();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_UnknownType_ReportsRuntimeError()
        {
            try
            {
                InstanceOfHelper.ResetForTests();
                var scopeMembers = CreateScopeMembers();
                var evaluator = CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, CreateInstanceOfJson(@"{""ref"":""NestedObjectLocal""}", "DebuggerExpressionLanguageTests"), null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Condition.Should().BeTrue();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle();
                result.Errors[0].Message.Should().Contain("must be a fully qualified type name");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AmbiguousType_ReportsRuntimeError()
        {
            var firstAssembly = CreateDynamicAssembly(
                "InstanceOfAmbiguousAssemblyOne",
                "Ambiguous.TypeForInstanceOf");
            var secondAssembly = CreateDynamicAssembly(
                "InstanceOfAmbiguousAssemblyTwo",
                "Ambiguous.TypeForInstanceOf");

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [firstAssembly, secondAssembly]);

                Action lookup = () => InstanceOfHelper.ResolveType("Ambiguous.TypeForInstanceOf");

                lookup.Should().Throw<Exception>().WithMessage("*Multiple types matching*");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyInspectionFailure_ContinuesScanning()
        {
            var throwingAssembly = new ThrowingGetTypeAssembly("InstanceOfThrowingAssembly");
            var resolvedAssembly = CreateDynamicAssembly(
                "InstanceOfInspectionFailureResolvedAssembly",
                "InspectionFailure.TypeForInstanceOf");

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [throwingAssembly, resolvedAssembly]);

                InstanceOfHelper.ResolveType("InspectionFailure.TypeForInstanceOf").Should().Be(resolvedAssembly.GetType("InspectionFailure.TypeForInstanceOf"));
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ExactCaseMatch_ResolvesCasingAmbiguousType()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfExactCaseAmbiguousAssembly",
                "ExactCase.TypeForInstanceOf",
                "ExactCase.typeforinstanceof");

            try
            {
                var exactType = assembly.GetType("ExactCase.TypeForInstanceOf");
                var casingVariantType = assembly.GetType("ExactCase.typeforinstanceof");
                casingVariantType.Should().NotBe(exactType);

                var instance = Activator.CreateInstance(exactType);
                var casingVariantInstance = Activator.CreateInstance(casingVariantType);
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                InstanceOfHelper.IsInstanceOf(instance, "ExactCase.TypeForInstanceOf").Should().BeTrue();
                InstanceOfHelper.IsInstanceOf(casingVariantInstance, "ExactCase.TypeForInstanceOf").Should().BeFalse();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ExactCaseMatchAcrossAssemblies_ResolvesExactMatch()
        {
            var firstAssembly = CreateDynamicAssembly(
                "InstanceOfExactCaseAcrossAssembliesVariantAssembly",
                "ExactCaseAcrossAssemblies.typeforinstanceof");
            var secondAssembly = CreateDynamicAssembly(
                "InstanceOfExactCaseAcrossAssembliesExactAssembly",
                "ExactCaseAcrossAssemblies.TypeForInstanceOf");

            try
            {
                var casingVariantType = firstAssembly.GetType("ExactCaseAcrossAssemblies.typeforinstanceof");
                var exactType = secondAssembly.GetType("ExactCaseAcrossAssemblies.TypeForInstanceOf");
                casingVariantType.Should().NotBe(exactType);

                var instance = Activator.CreateInstance(exactType);
                var casingVariantInstance = Activator.CreateInstance(casingVariantType);
                InstanceOfHelper.SetAssemblyProviderForTests(() => [firstAssembly, secondAssembly]);

                InstanceOfHelper.IsInstanceOf(instance, "ExactCaseAcrossAssemblies.TypeForInstanceOf").Should().BeTrue();
                InstanceOfHelper.IsInstanceOf(casingVariantInstance, "ExactCaseAcrossAssemblies.TypeForInstanceOf").Should().BeFalse();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AssemblyQualifiedTypeNameRequiresExactCasing()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfAssemblyQualifiedExactCaseAssembly",
                "AssemblyQualifiedExactCase.TypeForInstanceOf");
            var typeName = "AssemblyQualifiedExactCase.typeforinstanceof, InstanceOfAssemblyQualifiedExactCaseAssembly";

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                Action lookup = () => InstanceOfHelper.ResolveType(typeName);

                lookup.Should().Throw<Exception>().WithMessage("*unknown type*");
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_AmbiguousTypeAfterCacheHit_KeepsCachedResolution()
        {
            var firstAssembly = CreateDynamicAssembly(
                "InstanceOfAmbiguousCachedAssemblyOne",
                "AmbiguousCached.TypeForInstanceOf");
            var secondAssembly = CreateDynamicAssembly(
                "InstanceOfAmbiguousCachedAssemblyTwo",
                "AmbiguousCached.TypeForInstanceOf");
            var calls = 0;

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return calls == 1 ? [firstAssembly] : [firstAssembly, secondAssembly];
                });

                InstanceOfHelper.ResolveType("AmbiguousCached.TypeForInstanceOf").Should().Be(firstAssembly.GetType("AmbiguousCached.TypeForInstanceOf"));
                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();

                InstanceOfHelper.ResolveType("AmbiguousCached.TypeForInstanceOf").Should().Be(firstAssembly.GetType("AmbiguousCached.TypeForInstanceOf"));
                calls.Should().Be(1);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LazyLoadedType_CanSucceedWithoutRecompile()
        {
            var firstAssembly = typeof(string).Assembly;
            var secondAssembly = CreateDynamicAssembly(
                "InstanceOfLazyAssembly",
                "LazyLoaded.TypeForInstanceOf");
            var includeSecondAssembly = false;
            var calls = 0;

            try
            {
                // Gate the second assembly on an explicit flag rather than the call count: an unrelated
                // assembly load can bump the generation and make ResolveType retry, so the provider may be
                // invoked more than once per lookup.
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return includeSecondAssembly ? [firstAssembly, secondAssembly] : [firstAssembly];
                });

                var instance = Activator.CreateInstance(secondAssembly.GetType("LazyLoaded.TypeForInstanceOf"));

                Action firstLookup = () => InstanceOfHelper.ResolveType("LazyLoaded.TypeForInstanceOf");
                firstLookup.Should().Throw<Exception>().WithMessage("*unknown type*");
                var callsAfterFirstLookup = calls;

                includeSecondAssembly = true;
                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();
                InstanceOfHelper.IsInstanceOf(instance, "LazyLoaded.TypeForInstanceOf").Should().BeTrue();
                calls.Should().BeGreaterThan(callsAfterFirstLookup);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LazyLoadedGenericArgument_CanSucceedWithoutRecompile()
        {
            var outerAssembly = CreateDynamicAssembly(
                "InstanceOfLazyGenericOuterAssembly",
                "LazyGeneric.Outer`1");
            var argumentAssembly = CreateDynamicAssembly(
                "InstanceOfLazyGenericArgumentAssembly",
                "LazyGeneric.Argument");
            var includeArgumentAssembly = false;
            var calls = 0;

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return includeArgumentAssembly ? [outerAssembly, argumentAssembly] : [outerAssembly];
                });

                var typeName = "LazyGeneric.Outer`1[[LazyGeneric.Argument, InstanceOfLazyGenericArgumentAssembly]]";

                Action firstLookup = () => InstanceOfHelper.ResolveType(typeName);
                firstLookup.Should().Throw<Exception>().WithMessage("*unknown type*");

                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();
                includeArgumentAssembly = true;
                var argumentType = argumentAssembly.GetType("LazyGeneric.Argument");
                var genericType = outerAssembly.GetType("LazyGeneric.Outer`1").MakeGenericType(argumentType);
                var instance = Activator.CreateInstance(genericType);
                InstanceOfHelper.IsInstanceOf(instance, typeName).Should().BeTrue();
                calls.Should().BeGreaterThan(1);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_CacheHit_DoesNotScanAssembliesAgain()
        {
            var assembly = typeof(TestStruct.NestedObject).Assembly;
            var calls = 0;

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return [assembly];
                });

                var typeName = typeof(TestStruct.NestedObject).FullName;
                InstanceOfHelper.IsInstanceOf(TestObject.Nested, typeName).Should().BeTrue();
                InstanceOfHelper.IsInstanceOf(TestObject.Nested, typeName).Should().BeTrue();

                calls.Should().Be(1);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_MissScansOnlyNewAssemblies()
        {
            var firstAssembly = typeof(string).Assembly;
            var secondAssembly = typeof(TestStruct.NestedObject).Assembly;
            var includeSecondAssembly = false;
            var calls = 0;

            try
            {
                // Gate the second assembly on an explicit flag rather than the call count: an unrelated
                // assembly load can bump the generation and make ResolveType retry, so the provider may be
                // invoked more than once per lookup.
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return includeSecondAssembly ? [firstAssembly, secondAssembly] : [firstAssembly];
                });

                Action firstLookup = () => InstanceOfHelper.ResolveType("Missing.TypeForInstanceOf");
                firstLookup.Should().Throw<Exception>().WithMessage("*unknown type*");
                var callsAfterFirstLookup = calls;

                includeSecondAssembly = true;
                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();
                Action secondLookup = () => InstanceOfHelper.ResolveType("Missing.TypeForInstanceOf");
                secondLookup.Should().Throw<Exception>().WithMessage("*unknown type*");

                // Assert the delta rather than an absolute count: the second lookup must rescan
                // (re-invoke the provider) after the new assembly appears rather than serve the cached
                // miss. Both lookups throw *unknown type*, so an unrelated retry inflating the first
                // lookup's count must not be able to satisfy this on its own.
                calls.Should().BeGreaterThan(callsAfterFirstLookup);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_LargeMissCacheScansOnlyNewAssemblies()
        {
            var initialAssemblies = new Assembly[9];
            for (var i = 0; i < initialAssemblies.Length; i++)
            {
                initialAssemblies[i] = CreateDynamicAssembly(
                    $"InstanceOfLargeMissCacheAssembly{i}",
                    $"LargeMissCache.IgnoredType{i}");
            }

            var resolvedAssembly = CreateDynamicAssembly(
                "InstanceOfLargeMissCacheResolvedAssembly",
                "LargeMissCache.ResolvedType");
            var includeResolvedAssembly = false;
            var calls = 0;

            try
            {
                // Gate the resolved assembly on an explicit flag rather than the call count: an unrelated
                // assembly load can bump the generation and make ResolveType retry, so the provider may be
                // invoked more than once per lookup.
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    return includeResolvedAssembly ? [.. initialAssemblies, resolvedAssembly] : initialAssemblies;
                });

                Action firstLookup = () => InstanceOfHelper.ResolveType("LargeMissCache.ResolvedType");
                firstLookup.Should().Throw<Exception>().WithMessage("*unknown type*");
                var callsAfterFirstLookup = calls;

                includeResolvedAssembly = true;
                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();
                InstanceOfHelper.ResolveType("LargeMissCache.ResolvedType").Should().Be(resolvedAssembly.GetType("LargeMissCache.ResolvedType"));

                calls.Should().BeGreaterThan(callsAfterFirstLookup);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_CacheClearDuringMerge_PreservesScannedSnapshot()
        {
            var assembly = CreateDynamicAssembly(
                "InstanceOfCacheClearAssembly",
                "CacheClear.TypeForInstanceOf");

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() => [assembly]);

                InstanceOfHelper.ResolveType("CacheClear.TypeForInstanceOf").Should().Be(assembly.GetType("CacheClear.TypeForInstanceOf"));

                for (var i = 0; i < 511; i++)
                {
                    Action fillCache = () => InstanceOfHelper.ResolveType($"Missing.CacheFill{i}");
                    fillCache.Should().Throw<Exception>().WithMessage("*unknown type*");
                }

                InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();

                InstanceOfHelper.ResolveType("CacheClear.TypeForInstanceOf").Should().Be(assembly.GetType("CacheClear.TypeForInstanceOf"));
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_InstanceOf_ContinuousAssemblyLoadChurn_StopsAfterBoundedRetries()
        {
            var calls = 0;

            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(() =>
                {
                    calls++;
                    InstanceOfHelper.IncrementAssemblyLoadGenerationForTests();
                    return [typeof(string).Assembly];
                });

                Action lookup = () => InstanceOfHelper.ResolveType("Missing.ChurningTypeForInstanceOf");

                lookup.Should().Throw<Exception>().WithMessage("*unknown type*");
                calls.Should().Be(3);
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Theory]
        [MemberData(nameof(SupportedSensitiveDictionaries))]
        public void ProbeExpressionParser_DictionaryIteratorValue_RedactsSensitiveKeys(object dictionary)
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                dictionary.GetType(),
                dictionary,
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "index": [
                                        {
                                          "filter": [
                                            { "ref": "SafeDictionaryLocal" },
                                            { "eq": [ { "ref": "@key" }, "password" ] }
                                          ]
                                        },
                                        0
                                      ]
                                    },
                                    "Value"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.NotEqual(secret, result);
            Assert.Equal("{redacted}", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Theory]
        [MemberData(nameof(SupportedSensitiveDictionaries))]
        public void ProbeExpressionParser_DictionaryIteratorEntry_RedactsSensitiveKeys(object dictionary)
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                dictionary.GetType(),
                dictionary,
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "index": [
                                    {
                                      "filter": [
                                        { "ref": "SafeDictionaryLocal" },
                                        { "eq": [ { "ref": "@key" }, "password" ] }
                                      ]
                                    },
                                    0
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.NotEqual(secret, result);
            Assert.Equal("{redacted}", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_DoesNotCallUnsafeKeyToString()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<ThrowsOnToStringKey, string>),
                new Dictionary<ThrowsOnToStringKey, string>
                {
                    { new ThrowsOnToStringKey(), "hello" },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "any": [
                                    { "ref": "SafeDictionaryLocal" },
                                    { "eq": [ "@value", "hello" ] }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_UsesSafeObjectEquality()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Hashtable),
                new Hashtable
                {
                    { "public", "hello" },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "any": [
                                    { "ref": "SafeDictionaryLocal" },
                                    { "eq": [ "@value", "hello" ] }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_DoesNotCallUnsafeObjectEquals()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Hashtable),
                new Hashtable
                {
                    { "public", new ThrowsOnEqualsValue() },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "any": [
                                    { "ref": "SafeDictionaryLocal" },
                                    { "eq": [ "@value", "public" ] }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0, string.Join(Environment.NewLine, compiled.Errors?.Select(e => $"{e.Expression}: {e.Message}") ?? []));
            Assert.False(result);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_RedactsStringPredicatesWithSensitiveKeys()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, string>),
                new Dictionary<string, string>
                {
                    { "password", "hello" },
                    { "public", "hello" },
                },
                ScopeMemberKind.Local));

            const string publicJson = """
                                      {
                                        "any": [
                                          {
                                            "filter": [
                                              { "ref": "SafeDictionaryLocal" },
                                              { "eq": [ { "ref": "@key" }, "public" ] }
                                            ]
                                          },
                                          { "eq": [ "@value", "hello" ] }
                                        ]
                                      }
                                      """;

            const string sensitiveJson = """
                                         {
                                           "any": [
                                             {
                                               "filter": [
                                                 { "ref": "SafeDictionaryLocal" },
                                                 { "eq": [ { "ref": "@key" }, "password" ] }
                                               ]
                                             },
                                             { "eq": [ "@value", "hello" ] }
                                           ]
                                         }
                                         """;

            var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.True(publicResult);
            Assert.True(publicCompiled.Errors == null || publicCompiled.Errors.Length == 0);

            var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            Assert.False(sensitiveResult);
            Assert.True(sensitiveCompiled.Errors == null || sensitiveCompiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_PreservesNumericValueTypeForComparisons()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, int>),
                new Dictionary<string, int>
                {
                    { "password", 42 },
                    { "public", 42 },
                },
                ScopeMemberKind.Local));

            const string publicJson = """
                                      {
                                        "any": [
                                          {
                                            "filter": [
                                              { "ref": "SafeDictionaryLocal" },
                                              { "eq": [ { "ref": "@key" }, "public" ] }
                                            ]
                                          },
                                          { "gt": [ "@value", 10 ] }
                                        ]
                                      }
                                      """;

            const string sensitiveJson = """
                                         {
                                           "any": [
                                             {
                                               "filter": [
                                                 { "ref": "SafeDictionaryLocal" },
                                                 { "eq": [ { "ref": "@key" }, "password" ] }
                                               ]
                                             },
                                             { "gt": [ "@value", 10 ] }
                                           ]
                                         }
                                         """;

            var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.True(publicResult);
            Assert.True(publicCompiled.Errors == null || publicCompiled.Errors.Length == 0);

            var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            Assert.False(sensitiveResult);
            Assert.True(sensitiveCompiled.Errors == null || sensitiveCompiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_PreservesRedactionAfterNumericConversion()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, int>),
                new Dictionary<string, int>
                {
                    { "password", 42 },
                    { "public", 42 },
                },
                ScopeMemberKind.Local));

            const string publicJson = """
                                      {
                                        "any": [
                                          {
                                            "filter": [
                                              { "ref": "SafeDictionaryLocal" },
                                              { "eq": [ { "ref": "@key" }, "public" ] }
                                            ]
                                          },
                                          { "gt": [ "@value", 10.5 ] }
                                        ]
                                      }
                                      """;

            const string sensitiveJson = """
                                         {
                                           "any": [
                                             {
                                               "filter": [
                                                 { "ref": "SafeDictionaryLocal" },
                                                 { "eq": [ { "ref": "@key" }, "password" ] }
                                               ]
                                             },
                                             { "gt": [ "@value", 10.5 ] }
                                           ]
                                         }
                                         """;

            var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.True(publicResult);
            Assert.True(publicCompiled.Errors == null || publicCompiled.Errors.Length == 0);

            var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            Assert.False(sensitiveResult);
            Assert.True(sensitiveCompiled.Errors == null || sensitiveCompiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValue_RedactsNestedValuesBeforeMemberAccess()
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            const string publicValue = "hello";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, SensitiveValueHolder>),
                new Dictionary<string, SensitiveValueHolder>
                {
                    { "password", new SensitiveValueHolder { Data = secret } },
                    { "public", new SensitiveValueHolder { Data = publicValue } },
                },
                ScopeMemberKind.Local));

            const string sensitiveJson = """
                                {
                                  "getmember": [
                                    {
                                      "getmember": [
                                        {
                                          "index": [
                                            {
                                              "filter": [
                                                { "ref": "SafeDictionaryLocal" },
                                                { "eq": [ { "ref": "@key" }, "password" ] }
                                              ]
                                            },
                                            0
                                          ]
                                        },
                                        "Value"
                                      ]
                                    },
                                    "Data"
                                  ]
                                }
                                """;

            const string publicJson = """
                                      {
                                        "getmember": [
                                          {
                                            "getmember": [
                                              {
                                                "index": [
                                                  {
                                                    "filter": [
                                                      { "ref": "SafeDictionaryLocal" },
                                                      { "eq": [ { "ref": "@key" }, "public" ] }
                                                    ]
                                                  },
                                                  0
                                                ]
                                              },
                                              "Value"
                                            ]
                                          },
                                          "Data"
                                        ]
                                      }
                                      """;

            var sensitiveCompiled = ProbeExpressionParser<object>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            Assert.NotEqual(secret, sensitiveResult);
            Assert.Equal("{redacted}", sensitiveResult);

            var publicCompiled = ProbeExpressionParser<object>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.Equal(publicValue, publicResult);
        }

        [Fact]
        public void ProbeExpressionParser_PrivateAutoPropertyBackingFieldExpression_CompilesAndExecutes()
        {
            var target = new AutoPropertyTarget { Value = "hello" };
            var backingField = typeof(AutoPropertyTarget).GetField("<Value>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            backingField.Should().NotBeNull();

            var source = System.Linq.Expressions.Expression.Parameter(typeof(AutoPropertyTarget), "source");
            var field = System.Linq.Expressions.Expression.Field(source, backingField);
            var compiled = System.Linq.Expressions.Expression.Lambda<Func<AutoPropertyTarget, string>>(field, source).Compile();

            compiled(target).Should().Be("hello");
        }

        [Fact]
        public void ProbeExpressionParser_GetMember_AutoPropertyReadsBackingField()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("TargetLocal", typeof(AutoPropertyTarget), new AutoPropertyTarget { Value = "hello" }, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "TargetLocal"
                                    },
                                    "Value"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal("hello", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_GetMember_InheritedAutoPropertyReadsBaseBackingField()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("TargetLocal", typeof(DerivedAutoPropertyTarget), new DerivedAutoPropertyTarget { BaseValue = "base-value" }, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "TargetLocal"
                                    },
                                    "BaseValue"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal("base-value", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_GetMember_DoesNotInvokeSideEffectingPropertyGetter()
        {
            SideEffectingPropertyTarget.Reset();
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("TargetLocal", typeof(SideEffectingPropertyTarget), new SideEffectingPropertyTarget(), ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "TargetLocal"
                                    },
                                    "UnsafeValue"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            Assert.Equal(0, SideEffectingPropertyTarget.GetterCalls);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("cannot be safely read", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_GetReference_DoesNotInvokeThisPropertyGetter()
        {
            SideEffectingPropertyTarget.Reset();
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(SideEffectingPropertyTarget), new SideEffectingPropertyTarget(), ScopeMemberKind.This);

            const string json = """
                                {
                                  "ref": "UnsafeValue"
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            Assert.Equal(0, SideEffectingPropertyTarget.GetterCalls);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("cannot be safely read", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_GetMember_StaticAutoPropertyDoesNotInvokeGetterOnTypeWithCctor()
        {
            _staticExpressionInitializedCount = 0;
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(StaticExpressionWithCctor), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "this"
                                    },
                                    "StaticProperty"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            Assert.Equal(0, _staticExpressionInitializedCount);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("could trigger the declaring type initializer", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValueMember_UsesSafeResolverAndPreservesRedaction()
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            const string publicValue = "hello";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, SideEffectingValueHolder>),
                new Dictionary<string, SideEffectingValueHolder>
                {
                    { "password", new SideEffectingValueHolder(secret) },
                    { "public", new SideEffectingValueHolder(publicValue) },
                },
                ScopeMemberKind.Local));

            const string sensitiveJson = """
                                {
                                  "getmember": [
                                    {
                                      "getmember": [
                                        {
                                          "index": [
                                            {
                                              "filter": [
                                                { "ref": "SafeDictionaryLocal" },
                                                { "eq": [ { "ref": "@key" }, "password" ] }
                                              ]
                                            },
                                            0
                                          ]
                                        },
                                        "Value"
                                      ]
                                    },
                                    "Data"
                                  ]
                                }
                                """;

            const string publicJson = """
                                      {
                                        "getmember": [
                                          {
                                            "getmember": [
                                              {
                                                "index": [
                                                  {
                                                    "filter": [
                                                      { "ref": "SafeDictionaryLocal" },
                                                      { "eq": [ { "ref": "@key" }, "public" ] }
                                                    ]
                                                  },
                                                  0
                                                ]
                                              },
                                              "Value"
                                            ]
                                          },
                                          "Data"
                                        ]
                                      }
                                      """;

            SideEffectingValueHolder.Reset();
            var sensitiveCompiled = ProbeExpressionParser<object>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            var publicCompiled = ProbeExpressionParser<object>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.Equal("{redacted}", sensitiveResult);
            Assert.Equal(publicValue, publicResult);
            Assert.Equal(0, SideEffectingValueHolder.GetterCalls);
            Assert.True(sensitiveCompiled.Errors == null || sensitiveCompiled.Errors.Length == 0);
            Assert.True(publicCompiled.Errors == null || publicCompiled.Errors.Length == 0);
        }

        [Theory]
        [CombinatorialData]
        public void ProbeExpressionParser_DictionaryValueUnderSensitiveKey_IsRedactedInEveryOperand(
            [CombinatorialValues(
                @"{""any"":[{""ref"":""BoolDictionaryLocal""},{""and"":[""@value"",true]}]}",
                @"{""any"":[{""ref"":""BoolDictionaryLocal""},{""or"":[""@value"",false]}]}",
                @"{""any"":[{""ref"":""BoolDictionaryLocal""},""@value""]}",
                @"{""any"":[{""ref"":""StringDictionaryLocal""},{""matches"":[""TOP_SECRET_VALUE"",""@value""]}]}",
                @"{""any"":[{""ref"":""StringDictionaryLocal""},{""contains"":[""xTOP_SECRET_VALUEx"",""@value""]}]}",
                @"{""any"":[{""ref"":""IntDictionaryLocal""},{""eq"":[{""substring"":[""abcdef"",0,""@value""]},""abc""]}]}",
                @"{""any"":[{""ref"":""ListDictionaryLocal""},{""any"":[""@value"",{""eq"":[""@it"",""TOP_SECRET_VALUE""]}]}]}",
                @"{""any"":[{""ref"":""ListDictionaryLocal""},{""all"":[""@value"",{""eq"":[""@it"",""TOP_SECRET_VALUE""]}]}]}",
                @"{""gt"":[{""len"":{""filter"":[{""getmember"":[{""index"":[{""filter"":[{""ref"":""ListDictionaryLocal""},{""isDefined"":""@key""}]},0]},""Value""]},{""eq"":[""@it"",""TOP_SECRET_VALUE""]}]}},0]}",
                @"{""any"":[{""ref"":""ListDictionaryLocal""},{""eq"":[{""index"":[""@value"",0]},""TOP_SECRET_VALUE""]}]}",
                @"{""any"":[{""ref"":""StringDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""LookupDictionaryLocal""},""@value""]},""found""]}]}")]
            string json,
            bool isSensitiveKey)
        {
            // Each expression is true for the value under a public key. Under a sensitive key the value is redacted
            // wherever it is used, so the expression is false and can't reveal it.
            var scopeMembers = CreateScopeMembersWithDictionaries(isSensitiveKey ? "password" : "public");

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);

            compiled.Errors.Should().BeNullOrEmpty();
            EvaluateCompiled(compiled, scopeMembers).Should().Be(!isSensitiveKey);
        }

        [Theory]
        [InlineData(@"{""any"":[{""ref"":""PairListDictionaryLocal""},{""eq"":[{""getmember"":[{""index"":[""@value"",0]},""Key""]},""password""]}]}", true)]
        [InlineData(@"{""any"":[{""ref"":""PairListDictionaryLocal""},{""eq"":[{""getmember"":[{""index"":[""@value"",0]},""Value""]},""TOP_SECRET_VALUE""]}]}", false)]
        public void ProbeExpressionParser_EntryReadFromGuardedValue_RedactsOnlyItsSensitiveValue(string json, bool expected)
        {
            // The entry is read from a value under a public key: its Key only carries that value's guard, while its
            // Value is also redacted by its own sensitive key.
            var scopeMembers = CreateScopeMembersWithDictionaries("public");

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);

            compiled.Errors.Should().BeNullOrEmpty();
            EvaluateCompiled(compiled, scopeMembers).Should().Be(expected);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorEntry_CanUseExplicitKeyMemberInPredicate()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, string>),
                new Dictionary<string, string>
                {
                    { "hello", "world" },
                    { "goodbye", "moon" },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "any": [
                                    {
                                      "ref": "SafeDictionaryLocal"
                                    },
                                    {
                                      "eq": [
                                        {
                                          "getmember": [
                                            {
                                              "ref": "@it"
                                            },
                                            "Key"
                                          ]
                                        },
                                        "missing"
                                      ]
                                    }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.False(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorEntry_CanUseExplicitKeyMemberAfterIndex()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, string>),
                new Dictionary<string, string>
                {
                    { "hello", "world" },
                    { "goodbye", "moon" },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "index": [
                                        {
                                          "filter": [
                                            { "ref": "SafeDictionaryLocal" },
                                            { "eq": [ { "ref": "@key" }, "goodbye" ] }
                                          ]
                                        },
                                        0
                                      ]
                                    },
                                    "Key"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal("goodbye", result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValueMember_RedactsUnsafeMemberAccess()
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, SideEffectingValueHolder>),
                new Dictionary<string, SideEffectingValueHolder>
                {
                    { "password", new SideEffectingValueHolder(secret) },
                },
                ScopeMemberKind.Local));

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "getmember": [
                                        {
                                          "index": [
                                            {
                                              "filter": [
                                                { "ref": "SafeDictionaryLocal" },
                                                { "eq": [ { "ref": "@key" }, "password" ] }
                                              ]
                                            },
                                            0
                                          ]
                                        },
                                        "Value"
                                      ]
                                    },
                                    "UnsafeData"
                                  ]
                                }
                                """;

            SideEffectingValueHolder.Reset();
            var objectCompiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var objectResult = EvaluateCompiled(objectCompiled, scopeMembers);

            var stringCompiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var stringResult = EvaluateCompiled(stringCompiled, scopeMembers);

            Assert.Equal("{redacted}", objectResult);
            Assert.Equal("{redacted}", stringResult);
            Assert.Equal(0, SideEffectingValueHolder.GetterCalls);
            var objectError = Assert.Single(objectCompiled.Errors);
            Assert.Contains("cannot be safely read", objectError.Message);
            var stringError = Assert.Single(stringCompiled.Errors);
            Assert.Contains("cannot be safely read", stringError.Message);
        }

        [Fact]
        public void ProbeExpressionParser_DictionaryIteratorValueMember_SuppressesUnsafeMemberConditionForSensitiveKey()
        {
            var scopeMembers = CreateScopeMembers();
            const string secret = "TOP_SECRET_VALUE";
            const string publicValue = "hello";
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, SideEffectingValueHolder>),
                new Dictionary<string, SideEffectingValueHolder>
                {
                    { "password", new SideEffectingValueHolder(secret) },
                    { "public", new SideEffectingValueHolder(publicValue) },
                },
                ScopeMemberKind.Local));

            const string sensitiveJson = """
                                         {
                                           "eq": [
                                             {
                                               "getmember": [
                                                 {
                                                   "getmember": [
                                                     {
                                                       "index": [
                                                         {
                                                           "filter": [
                                                             { "ref": "SafeDictionaryLocal" },
                                                             { "eq": [ { "ref": "@key" }, "password" ] }
                                                           ]
                                                         },
                                                         0
                                                       ]
                                                     },
                                                     "Value"
                                                   ]
                                                 },
                                                 "UnsafeData"
                                               ]
                                             },
                                             "TOP_SECRET_VALUE"
                                           ]
                                         }
                                         """;

            const string publicJson = """
                                      {
                                        "eq": [
                                          {
                                            "getmember": [
                                              {
                                                "getmember": [
                                                  {
                                                    "index": [
                                                      {
                                                        "filter": [
                                                          { "ref": "SafeDictionaryLocal" },
                                                          { "eq": [ { "ref": "@key" }, "public" ] }
                                                        ]
                                                      },
                                                      0
                                                    ]
                                                  },
                                                  "Value"
                                                ]
                                              },
                                              "UnsafeData"
                                            ]
                                          },
                                          "hello"
                                        ]
                                      }
                                      """;

            SideEffectingValueHolder.Reset();
            var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.False(sensitiveResult);
            Assert.True(publicResult);
            Assert.Equal(0, SideEffectingValueHolder.GetterCalls);
            var sensitiveError = Assert.Single(sensitiveCompiled.Errors);
            Assert.Contains("cannot be safely read", sensitiveError.Message);
            var publicError = Assert.Single(publicCompiled.Errors);
            Assert.Contains("cannot be safely read", publicError.Message);
        }

        [Theory]
        [MemberData(nameof(SensitiveDictionaryValueOperations))]
        public void ProbeExpressionParser_DictionaryIteratorValue_RedactsSensitiveKeysBeforeDerivedOperations(string operationJson)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember(
                "SafeDictionaryLocal",
                typeof(Dictionary<string, string>),
                new Dictionary<string, string>
                {
                    { "password", "TOP_SECRET_VALUE" },
                    { "public", "TOP_SECRET_VALUE" },
                },
                ScopeMemberKind.Local));

            var publicJson = $$"""
                               {
                                 "any": [
                                   {
                                     "filter": [
                                       { "ref": "SafeDictionaryLocal" },
                                       { "eq": [ { "ref": "@key" }, "public" ] }
                                     ]
                                   },
                                   {{operationJson}}
                                 ]
                               }
                               """;

            var sensitiveJson = $$"""
                                  {
                                    "any": [
                                      {
                                        "filter": [
                                          { "ref": "SafeDictionaryLocal" },
                                          { "eq": [ { "ref": "@key" }, "password" ] }
                                        ]
                                      },
                                      {{operationJson}}
                                    ]
                                  }
                                  """;

            var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(publicJson, scopeMembers);
            var publicResult = EvaluateCompiled(publicCompiled, scopeMembers);

            Assert.True(publicResult);
            Assert.True(publicCompiled.Errors == null || publicCompiled.Errors.Length == 0);

            var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(sensitiveJson, scopeMembers);
            var sensitiveResult = EvaluateCompiled(sensitiveCompiled, scopeMembers);

            Assert.False(sensitiveResult);
            Assert.True(sensitiveCompiled.Errors == null || sensitiveCompiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_ConstructedOpenGenericReferenceTypeParameter_CanCompileExpression()
        {
            var scopeMembers = CreateScopeMembers();
            var collection = new List<string> { "value" };
            var openCollectionType = typeof(GenericReferenceTypeTarget<>).GetProperty(nameof(GenericReferenceTypeTarget<string>.Collection)).PropertyType;
            scopeMembers.Return = new ScopeMember("return", openCollectionType, collection, ScopeMemberKind.Return);

            const string json = """
                                {
                                  "ref": "@return"
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(collection, result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_NullConstructedOpenGenericArgument_CanCompileExpression()
        {
            var scopeMembers = CreateScopeMembers();
            var openCollectionType = typeof(GenericReferenceTypeTarget<>).GetProperty(nameof(GenericReferenceTypeTarget<string>.Collection)).PropertyType;
            scopeMembers.AddMember(new ScopeMember("OpenCollectionArg", openCollectionType, null, ScopeMemberKind.Argument));

            const string json = """
                                {
                                  "eq": [
                                    { "ref": "OpenCollectionArg" },
                                    null
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_OpenGenericValueTypeParameter_ReturnsEvaluationError()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(GenericValueTypeTarget<>), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "ref": "this"
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers, typeof(GenericValueTypeTarget<>));
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("generic value type parameter", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_RecursiveGenericConstraint_ReturnsEvaluationError()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(RecursiveGenericConstraintTarget<>), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "ref": "this"
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers, typeof(RecursiveGenericConstraintTarget<>));
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("recursive generic parameter constraints", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_ValueTypeReferenceTypeComparison_ReturnsFriendlyError()
        {
            var scopeMembers = CreateScopeMembers();

            const string json = """
                                {
                                  "gt": [
                                    { "ref": "IntLocal" },
                                    "value"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            var error = Assert.Single(compiled.Errors);
            Assert.Equal("A reference type cannot be compared to a not nullable value type.", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_NullableValueTypeComparedToNull_DoesNotThrow()
        {
            var scopeMembers = CreateScopeMembers();

            const string json = """
                                {
                                  "eq": [
                                    { "ref": "NullableNullValueLocal" },
                                    null
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_NullableValueTypeReferenceTypeComparison_KeepsOriginalError()
        {
            var scopeMembers = CreateScopeMembers();

            const string json = """
                                {
                                  "eq": [
                                    { "ref": "NullableNullValueLocal" },
                                    "value"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("The binary operator Equal is not defined for the types", error.Message);
        }

        [Theory]
        [InlineData("""
                    {
                      "any": [
                        {
                          "ref": "HashtableLocal"
                        },
                        {
                          "and": [
                            {
                              "eq": [
                                "@key",
                                "hello"
                              ]
                            },
                            {
                              "eq": [
                                "@value",
                                "world"
                              ]
                            }
                          ]
                        }
                      ]
                    }
                    """)]
        [InlineData("""
                    {
                      "all": [
                        {
                          "ref": "HashtableLocal"
                        },
                        {
                          "ne": [
                            "@value",
                            "sun"
                          ]
                        }
                      ]
                    }
                    """)]
        [InlineData("""
                    {
                      "any": [
                        {
                          "filter": [
                            {
                              "ref": "HashtableLocal"
                            },
                            {
                              "eq": [
                                "@key",
                                "hello"
                              ]
                            }
                          ]
                        },
                        {
                          "eq": [
                            "@value",
                            "world"
                          ]
                        }
                      ]
                    }
                    """)]
        public void ProbeExpressionParser_NonGenericDictionaryPredicates_CanUseKeyAndValue(string json)
        {
            var hashtable = new Hashtable
            {
                { "hello", "world" },
                { "goodbye", "moon" },
            };

            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("HashtableLocal", typeof(Hashtable), hashtable, ScopeMemberKind.Local));

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.True(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_NonGenericDictionaryPredicates_CanUseExplicitKeyMember()
        {
            var hashtable = new Hashtable
            {
                { "hello", "world" },
                { "goodbye", "moon" },
            };

            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("HashtableLocal", typeof(Hashtable), hashtable, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "any": [
                                    {
                                      "ref": "HashtableLocal"
                                    },
                                    {
                                      "eq": [
                                        {
                                          "getmember": [
                                            {
                                              "ref": "@it"
                                            },
                                            "Key"
                                          ]
                                        },
                                        "missing"
                                      ]
                                    }
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.False(result);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_NonGenericDictionaryDump_AllowsNullValues()
        {
            var scopeMembers = CreateScopeMembers();
            var holder = new HashtableHolder();
            scopeMembers.AddMember(new ScopeMember("HashtableHolderLocal", typeof(HashtableHolder), holder, ScopeMemberKind.Local));

            const string json = """
                                {
                                  "ref": "HashtableHolderLocal"
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            result.Should().Be("dictionary={[hello, ]}");
            compiled.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(@"{""ref"":""password""}")]
        [InlineData(@"{""getmember"":[{""ref"":""PiiLocal""},""password""]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},""password""]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""xpasswordx"",1,9]}]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[{""substring"":[""xxpasswordxx"",1,11]},1,9]}]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""xpasswordx"",1,{""len"":""abcdefghi""}]}]}")]
        [InlineData(@"{""len"":{""ref"":""password""}}")]
        [InlineData(@"{""eq"":[{""ref"":""pin""},1234]}")]
        [InlineData(@"{""getmember"":[{""ref"":""session""},""Id""]}")]
        public void ProbeExpressionEvaluator_TemplateRedaction_PreservesRenderedPlaceholderAndError(string json)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("PiiLocal", typeof(object), new object(), ScopeMemberKind.Local));
            scopeMembers.AddMember(
                new ScopeMember(
                    "SafeDictionaryLocal",
                    typeof(Dictionary<string, string>),
                    new Dictionary<string, string> { { "password", "TOP_SECRET_VALUE" } },
                    ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(null, null, "value="),
                    new DebuggerExpression(string.Empty, json, null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("value={redacted}");
            var error = result.Errors.Should().ContainSingle().Subject;
            error.Message.Should().Be("The property or field is redacted.");
            error.IsRedaction.Should().BeTrue();
            error.ToString().Should().NotContain(nameof(EvaluationError.IsRedaction));
            result.HasConditionError.Should().BeFalse();
        }

        [Theory]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""xpublicx"",1,7]}]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[{""substring"":[""xxpublicxx"",1,9]},1,7]}]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""xpublicx"",1,{""len"":""abcdefg""}]}]}")]
        public void ProbeExpressionParser_ConstantComputedKey_IsFoldedAndReturnsValue(string json)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(
                new ScopeMember(
                    "SafeDictionaryLocal",
                    typeof(Dictionary<string, string>),
                    new Dictionary<string, string> { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } },
                    ScopeMemberKind.Local));

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);

            EvaluateCompiled(compiled, scopeMembers).Should().Be("hello");
            compiled.Errors.Should().BeNullOrEmpty();
            var parsedExpression = compiled.ParsedExpression.ToReadableString();
            parsedExpression.Should().NotContain(nameof(string.Substring));
            parsedExpression.Should().Contain(@"""public""");
        }

        [Fact]
        public void ProbeExpressionEvaluator_ConstantKeyThatThrowsWhenFolded_KeepsRuntimeError()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(
                new ScopeMember(
                    "SafeDictionaryLocal",
                    typeof(Dictionary<string, string>),
                    new Dictionary<string, string> { { "public", "hello" } },
                    ScopeMemberKind.Local));
            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(null, null, "value="),
                    new DebuggerExpression(string.Empty, @"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""abc"",5,9]}]}", null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);
            var expectedError = Record.Exception(() => "abc".Substring(5, 4));

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("value=");
            var error = result.Errors.Should().ContainSingle().Subject;
            error.Message.Should().Be(expectedError.Message);
            error.IsRedaction.Should().BeFalse();
            evaluator.CompiledTemplates[1].ParsedExpression.ToReadableString().Should().Contain(nameof(string.Substring));
        }

        [Fact]
        public void ProbeExpressionParser_ConstantComputedListIndex_IsEvaluatedAtRuntime()
        {
            var scopeMembers = CreateScopeMembers();
            const string json = @"{""index"":[{""ref"":""CollectionLocal""},{""len"":""ab""}]}";

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);

            EvaluateCompiled(compiled, scopeMembers).Should().Be("2nd item");
            compiled.Errors.Should().BeNullOrEmpty();
            compiled.ParsedExpression.ToReadableString().Should().Contain(@"""ab""");
        }

        [Fact]
        public void ProbeExpressionParser_ConstantKeyOutsideFoldAllowlist_IsEvaluatedAtRuntime()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(
                new ScopeMember(
                    "SafeDictionaryLocal",
                    typeof(Dictionary<string, string>),
                    new Dictionary<string, string> { { typeof(string).FullName, "hello" } },
                    ScopeMemberKind.Local));
            const string json = @"{""index"":[{""ref"":""SafeDictionaryLocal""},{""typeof"":""abc""}]}";

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);

            EvaluateCompiled(compiled, scopeMembers).Should().Be("hello");
            compiled.Errors.Should().BeNullOrEmpty();
            compiled.ParsedExpression.ToReadableString().Should().Contain(@"""abc""");
        }

        [Fact]
        public void ProbeExpressionParser_RuntimeComputedKey_IsEvaluatedOnEachCall()
        {
            const string json = @"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[{""ref"":""KeyLocal""},1,7]}]}";
            var dictionary = new Dictionary<string, string> { { "public", "hello" }, { "others", "world" } };

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, CreateKeyScopeMembers("xpublicx"));

            EvaluateCompiled(compiled, CreateKeyScopeMembers("xpublicx")).Should().Be("hello");
            EvaluateCompiled(compiled, CreateKeyScopeMembers("xothersx")).Should().Be("world");
            compiled.Errors.Should().BeNullOrEmpty();
            compiled.ParsedExpression.ToReadableString().Should().Contain(nameof(string.Substring));

            MethodScopeMembers CreateKeyScopeMembers(string key)
            {
                var scopeMembers = CreateScopeMembers();
                scopeMembers.AddMember(new ScopeMember("SafeDictionaryLocal", dictionary.GetType(), dictionary, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("KeyLocal", typeof(string), key, ScopeMemberKind.Local));
                return scopeMembers;
            }
        }

        [Theory]
        [InlineData(@"{""getmember"":[{""ref"":""TargetLocal""},""<Password>k__BackingField""]}")]
        [InlineData(@"{""getmember"":[{""ref"":""TargetLocal""},""<ApiKey>k__BackingField""]}")]
        [InlineData(@"{""ref"":""<Password>k__BackingField""}")]
        [InlineData(@"{""eq"":[{""getmember"":[{""ref"":""TargetLocal""},""<Password>k__BackingField""]},""TOP_SECRET_VALUE""]}")]
        public void ProbeExpressionEvaluator_TemplateBackingFieldOfSensitiveAutoProperty_IsRedacted(string json)
        {
            var result = EvaluateTemplateOnTarget(CreateSensitiveAutoPropertyHolder(), json);

            result.Template.Should().Be("value={redacted}");
            result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateBackingFieldOfNonSensitiveAutoProperty_IsRendered()
        {
            var result = EvaluateTemplateOnTarget(CreateSensitiveAutoPropertyHolder(), @"{""getmember"":[{""ref"":""TargetLocal""},""<Data>k__BackingField""]}");

            result.Template.Should().Be("value=PUBLIC_VALUE");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [MemberData(nameof(CompilerGeneratedSensitiveFields))]
        public void ProbeExpressionEvaluator_TemplateCompilerGeneratedFieldOfSensitiveName_IsRedacted(object target, string fieldNamePrefix)
        {
            var fieldName = GetFieldName(target, fieldNamePrefix);

            var result = EvaluateTemplateOnTarget(target, @"{""getmember"":[{""ref"":""TargetLocal""},""" + fieldName + @"""]}");

            result.Template.Should().Be("value={redacted}");
            result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
        }

        [Theory]
        [MemberData(nameof(CompilerGeneratedSensitiveFields))]
        public void ProbeExpressionEvaluator_TemplateDumpOfCompilerGeneratedFieldOfSensitiveName_IsRedacted(object target, string fieldNamePrefix)
        {
            var fieldName = GetFieldName(target, fieldNamePrefix);

            var result = EvaluateTemplateOnTarget(target, @"{""ref"":""TargetLocal""}");

            result.Template.Should().Contain(fieldName + "={redacted}").And.NotContain("TOP_SECRET_VALUE");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateRedaction_KeepsOtherSegmentsEvaluated()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(null, null, "secret="),
                    new DebuggerExpression(string.Empty, @"{""len"":{""ref"":""password""}}", null),
                    new DebuggerExpression(null, null, ", length="),
                    new DebuggerExpression(string.Empty, @"{""len"":{""ref"":""StringLocal""}}", null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be($"secret={{redacted}}, length={TestObject.String.Length}");
            result.Errors.Should().ContainSingle();
        }

        [Fact]
        public void ProbeExpressionEvaluator_ConditionRedaction_IsConditionError()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(null, null, "message")],
                condition: new DebuggerExpression(string.Empty, @"{""eq"":[{""ref"":""password""},""TOP_SECRET_VALUE""]}", null),
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.HasConditionError.Should().BeTrue();
            var error = result.Errors.Should().ContainSingle().Subject;
            error.IsRedaction.Should().BeTrue();
        }

        [Theory]
        [InlineData(@"{""ref"":""password""}")]
        [InlineData(@"{""len"":{""ref"":""password""}}")]
        [InlineData(@"{""getmember"":[{""ref"":""session""},""Id""]}")]
        public void ProbeExpressionEvaluator_CaptureExpressionRedaction_CapturesPlaceholder(string json)
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: [new CaptureExpressionDefinition("secret", new DebuggerExpression(string.Empty, json, null), default)]);

            ExpressionEvaluationResult result = default;
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);

            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions[0].Value.Should().Be("{redacted}");
            var error = result.Errors.Should().ContainSingle().Subject;
            error.IsRedaction.Should().BeTrue();
            result.HasConditionError.Should().BeFalse();
        }

        [Theory]
        [InlineData(@"{""len"":{""ref"":""password""}}")]
        [InlineData(@"{""getmember"":[{""ref"":""session""},""Id""]}")]
        public void ProbeExpressionEvaluator_SpanDecorationRedaction_TagsPlaceholder(string json)
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations:
                [
                    new KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>(
                        null,
                        [new KeyValuePair<string, DebuggerExpression?[]>("tag", [new DebuggerExpression(string.Empty, json, null)])])
                ],
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            var decoration = result.Decorations.Should().ContainSingle().Subject;
            decoration.Value.Should().Be("{redacted}");
            decoration.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
        }

        [Theory]
        [InlineData(@"{""ref"":""password""}")]
        [InlineData(@"{""getmember"":[{""ref"":""PiiLocal""},""password""]}")]
        [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},""password""]}")]
        [InlineData(@"{""len"":{""ref"":""password""}}")]
        public void ProbeExpressionEvaluator_MetricRedaction_ReportsErrorWithoutValue(string json)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("PiiLocal", typeof(object), new object(), ScopeMemberKind.Local));
            scopeMembers.AddMember(
                new ScopeMember(
                    "SafeDictionaryLocal",
                    typeof(Dictionary<string, string>),
                    new Dictionary<string, string> { { "password", "TOP_SECRET_VALUE" } },
                    ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: new DebuggerExpression(string.Empty, json, null),
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Metric.Should().BeNull();
            evaluator.CompiledMetric.Should().NotBeNull();
            evaluator.CompiledMetric.Value.BudgetedDelegate.Should().BeNull();
            var error = result.Errors.Should().ContainSingle().Subject;
            error.Message.Should().Be("The property or field is redacted.");
            error.IsRedaction.Should().BeTrue();
            result.HasConditionError.Should().BeFalse();
        }

        [Fact]
        public void ProbeExpressionEvaluator_MetricRedactionThatFailsToParse_ReportsErrorsWithoutValue()
        {
            // The filter result is a list, so assigning it to the metric result throws while parsing. The
            // default delegate would then report 0.
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: new DebuggerExpression(string.Empty, @"{""filter"":[{""ref"":""CollectionLocal""},{""eq"":[""@it"",{""ref"":""password""}]}]}", null),
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Metric.Should().BeNull();
            evaluator.CompiledMetric.Value.BudgetedDelegate.Should().BeNull();
            result.Errors.Should().Contain(error => error.IsRedaction);
            result.Errors.Should().Contain(error => !error.IsRedaction);
        }

        [Fact]
        public void ProbeExpressionEvaluator_ConditionTimeout_SetsConditionError()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: new DebuggerExpression(string.Empty, @"{""ref"":""BooleanValue""}", null),
                metric: null,
                spanDecorations: null,
                captureExpressions: null,
                maxEvaluationTimeInMilliseconds: 0);

            var result = evaluator.Evaluate(scopeMembers);

            result.Condition.Should().BeTrue();
            result.HasConditionError.Should().BeTrue();
            result.Errors.Should().Contain(error => error.Message == EvaluationTimeBudgetExceededException.ErrorMessage);
        }

        [Fact]
        public void ProbeExpressionEvaluator_CaptureExpressionsResumePausedSharedBudget()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition("value", new DebuggerExpression(string.Empty, @"{""ref"":""StringArg""}", null), default)
                ]);

            var result = evaluator.Evaluate(scopeMembers, out var entry);
            result.EvaluationBudget.IsPaused.Should().BeTrue();
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers, entry);
            result.EvaluationBudget.IsPaused.Should().BeFalse();
            result.CaptureExpressionCount.Should().Be(1);
            result.CaptureExpressions.Should().ContainSingle().Which.Value.Should().Be("Hello world!");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TimeoutStopsRemainingExpressionsAndCapture()
        {
            var scopeMembers = CreateScopeMembers();
            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(string.Empty, @"{""ref"":""StringLocal""}", null),
                    new DebuggerExpression(string.Empty, @"{""ref"":""StringLocal""}", null)
                ],
                condition: new DebuggerExpression(string.Empty, @"{""ref"":""BooleanValue""}", null),
                metric: new DebuggerExpression(string.Empty, @"{""ref"":""DoubleLocal""}", null),
                spanDecorations: null,
                captureExpressions:
                [
                    new CaptureExpressionDefinition("value", new DebuggerExpression(string.Empty, @"{""ref"":""StringLocal""}", null), default)
                ],
                maxEvaluationTimeInMilliseconds: 0);

            var result = evaluator.Evaluate(scopeMembers, out var entry);
            evaluator.EvaluateCaptureExpressions(ref result, scopeMembers, entry);

            result.Template.Should().BeEmpty();
            result.Condition.Should().BeTrue();
            result.HasConditionError.Should().BeTrue();
            result.Metric.Should().BeNull();
            result.CaptureExpressionCount.Should().Be(0);
            result.EvaluationBudget.TimedOut.Should().BeTrue();
            result.Errors.Should().ContainSingle().Which.Message.Should().Be(EvaluationTimeBudgetExceededException.ErrorMessage);
        }

#if NET6_0_OR_GREATER
        [Theory]
        [InlineData(50, 49, 49)]
        [InlineData(50, 10, 6)]
        public void EvaluationBudget_RegexMatchTimeout_HalvesUntilItFitsInTheTimeLeft(int budgetMilliseconds, int remainingMilliseconds, int expectedMilliseconds)
        {
            EvaluationBudget.GetRegexMatchTimeoutMilliseconds(budgetMilliseconds, remainingMilliseconds).Should().Be(expectedMilliseconds);
        }
#endif

        [Fact]
        public void ProbeExpressionParser_ExpiredBudgetAtRoot_ThrowsBeforeEvaluatingTrivialExpression()
        {
            var scopeMembers = CreateScopeMembers();
            const string json = """
                                {
                                  "ref": "StringLocal"
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var budget = EvaluationBudget.Create(0);
            var act = () => compiled.BudgetedDelegate(
                scopeMembers.InvocationTarget,
                scopeMembers.Return,
                scopeMembers.Duration,
                scopeMembers.Exception,
                scopeMembers.Members,
                ref budget);

            act.Should().Throw<EvaluationTimeBudgetExceededException>();
        }

        [Fact]
        public void ProbeExpressionParser_ExpiredBudgetAtFallbackRoot_ThrowsBeforeReturningDefault()
        {
            var scopeMembers = CreateScopeMembers();
            var compiled = ProbeExpressionParser<bool>.ParseExpression("{", scopeMembers);
            var budget = EvaluationBudget.Create(0);
            var act = () => compiled.BudgetedDelegate(
                scopeMembers.InvocationTarget,
                scopeMembers.Return,
                scopeMembers.Duration,
                scopeMembers.Exception,
                scopeMembers.Members,
                ref budget);

            compiled.Errors.Should().NotBeNullOrEmpty();
            act.Should().Throw<EvaluationTimeBudgetExceededException>();
        }

        [Fact]
        public void InstanceOfHelper_ExpiredBudgetStopsBeforeAssemblyScan()
        {
            var assemblyProviderCalled = false;
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(
                    () =>
                    {
                        assemblyProviderCalled = true;
                        return AppDomain.CurrentDomain.GetAssemblies();
                    });
                var budget = EvaluationBudget.Create(0);

                var act = () => InstanceOfHelper.ResolveType("Unknown.Namespace.Type", ref budget);

                act.Should().Throw<EvaluationTimeBudgetExceededException>();
                assemblyProviderCalled.Should().BeFalse();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void InstanceOfHelper_ExpiredBudgetStopsGenericArgumentAssemblyScan()
        {
            var assemblyProviderCalled = false;
            try
            {
                InstanceOfHelper.SetAssemblyProviderForTests(
                    () =>
                    {
                        assemblyProviderCalled = true;
                        return AppDomain.CurrentDomain.GetAssemblies();
                    });
                var typeName = $"{typeof(List<>).FullName}[[Unknown.Namespace.Type, Unknown.Assembly]], {typeof(List<>).Assembly.GetName().Name}";
                var budget = EvaluationBudget.Create(0);

                var act = () => InstanceOfHelper.ResolveType(typeName, ref budget);

                act.Should().Throw<EvaluationTimeBudgetExceededException>();
                assemblyProviderCalled.Should().BeFalse();
            }
            finally
            {
                InstanceOfHelper.ResetForTests();
            }
        }

        [Fact]
        public void ProbeExpressionParser_StaticPropertyOnCctorFreeType_IsUndefinedWithoutInvokingGetter()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(StaticExpressionWithoutCctor), new StaticExpressionWithoutCctor(), ScopeMemberKind.This);

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "this"
                                    },
                                    "StaticProperty"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal(nameof(UndefinedValue), result);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("cannot be safely read", error.Message);
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_RedactsSensitiveObjectFields()
        {
            const string passwordSecret = "DD_PASSWORD_SECRET";
            const string apiKeySecret = "DD_API_KEY_SECRET";
            const string publicValue = "DD_PUBLIC_VALUE";
            var scopeMembers = CreateScopeMembers();
            var holder = new DumpRedactionObjectHolder(passwordSecret, apiKeySecret, publicValue);
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpRedactionObjectHolder), holder, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().NotContain(passwordSecret);
            result.Template.Should().NotContain(apiKeySecret);
            result.Template.Should().Contain("{redacted}");
            result.Template.Should().Contain(publicValue);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_RedactsSensitiveRootTypeBeforeDispatch()
        {
            var scopeMembers = CreateScopeMembers();
            using var credential = new System.Security.SecureString();
            scopeMembers.AddMember(new ScopeMember("CredentialLocal", typeof(System.Security.SecureString), credential, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""CredentialLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("{redacted}");
            result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_RedactsSensitiveCollectionFieldBeforeDispatch()
        {
            const string authorizationSecret = "Bearer DD_AUTHORIZATION_SECRET";
            const string authorizationPublicValue = "DD_AUTHORIZATION_PUBLIC_VALUE";
            var scopeMembers = CreateScopeMembers();
            var holder = new DumpRedactionCollectionFieldHolder(authorizationSecret, authorizationPublicValue);
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpRedactionCollectionFieldHolder), holder, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Contain("Authorization={redacted}");
            result.Template.Should().NotContain(authorizationSecret);
            result.Template.Should().NotContain(authorizationPublicValue);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_RedactsSensitiveDictionaryValues()
        {
            const string authorizationSecret = "Bearer DD_AUTHORIZATION_SECRET";
            const string publicValue = "DD_PUBLIC_VALUE";
            var scopeMembers = CreateScopeMembers();
            var holder = new DumpRedactionDictionaryHolder(authorizationSecret, publicValue);
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpRedactionDictionaryHolder), holder, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Contain("Authorization");
            result.Template.Should().Contain("{redacted}");
            result.Template.Should().NotContain(authorizationSecret);
            result.Template.Should().Contain(publicValue);
            result.Errors.Should().BeNullOrEmpty();
        }

        // Fields and collection items show the declared type name. A getmember or index result gets the subclass's field dump.
        [Theory]
        [InlineData(@"{""ref"":""HolderLocal""}", "_uri=System.Uri, _stackTrace=System.Diagnostics.StackTrace")]
        [InlineData(@"{""ref"":""UriListLocal""}", "[System.Uri]")]
        [InlineData(@"{""ref"":""StackTraceListLocal""}", "[System.Diagnostics.StackTrace]")]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_uri""]}", "_toStringCalls=0")]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_stackTrace""]}", "_toStringCalls=0")]
        [InlineData(@"{""index"":[{""ref"":""UriListLocal""},0]}", "_toStringCalls=0")]
        [InlineData(@"{""index"":[{""ref"":""StackTraceListLocal""},0]}", "_toStringCalls=0")]
        public void ProbeExpressionEvaluator_TemplateDump_DoesNotCallToStringOverrideOfAllowedTypeSubclass(string json, string expectedTemplate)
        {
            var uri = new CountingToStringUri("https://example.com/path");
            var stackTrace = new CountingToStringStackTrace();

            var result = EvaluateAllowedToStringTypesTemplate(json, uri, stackTrace);

            uri.ToStringCalls.Should().Be(0);
            stackTrace.ToStringCalls.Should().Be(0);
            result.Template.Should().Be(expectedTemplate);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(@"{""ref"":""HolderLocal""}", "_uri={0}, _stackTrace={1}")]
        [InlineData(@"{""ref"":""UriListLocal""}", "[{0}]")]
        [InlineData(@"{""ref"":""StackTraceListLocal""}", "[{1}]")]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_uri""]}", "{0}")]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_stackTrace""]}", "{1}")]
        [InlineData(@"{""index"":[{""ref"":""UriListLocal""},0]}", "{0}")]
        [InlineData(@"{""index"":[{""ref"":""StackTraceListLocal""},0]}", "{1}")]
        public void ProbeExpressionEvaluator_TemplateDump_CallsToStringOfExactAllowedType(string json, string expectedTemplateFormat)
        {
            var uri = new Uri("https://example.com/path");
            var stackTrace = new StackTrace(false);

            var result = EvaluateAllowedToStringTypesTemplate(json, uri, stackTrace);

            result.Template.Should().Be(string.Format(expectedTemplateFormat, uri.ToString(), stackTrace.ToString()));
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_uri""]}")]
        [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""_stackTrace""]}")]
        [InlineData(@"{""index"":[{""ref"":""UriListLocal""},0]}")]
        [InlineData(@"{""index"":[{""ref"":""StackTraceListLocal""},0]}")]
        public void ProbeExpressionEvaluator_TemplateDump_DumpsNullForNullAllowedNonSealedType(string json)
        {
            var result = EvaluateAllowedToStringTypesTemplate(json, uri: null, stackTrace: null);

            result.Template.Should().Be("null");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [MemberData(nameof(SupportedSensitiveDictionaries))]
        public void ProbeExpressionEvaluator_TemplateDump_RedactsSensitiveRootDictionaryValues(object dictionary)
        {
            var result = EvaluateTemplateOnTarget(dictionary, DumpTarget);

            result.Template.Should().Contain("[password, {redacted}]");
            result.Template.Should().Contain("[public, hello]");
            result.Template.Should().NotContain("TOP_SECRET_VALUE");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(DumpTarget, "value=headers=System.Collections.IDictionary")]
        [InlineData(GetMemberHeaders, "value=<GetEnumeratorCallCount>k__BackingField=0")]
        public void ProbeExpressionEvaluator_TemplateDump_DoesNotEnumerateCustomDictionaryBehindIDictionaryField(string expression, string expected)
        {
            // With getmember the expression keeps the declared IDictionary type, so only the runtime
            // IsSupportedDictionary check keeps the custom enumerator from running.
            var customDictionary = new EnumeratorTrackingDictionary();

            var result = EvaluateTemplateOnTarget(new DumpIDictionaryFieldHolder(customDictionary), expression);

            customDictionary.GetEnumeratorCallCount.Should().Be(0);
            result.Template.Should().Be(expected);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(DumpTarget, true)]
        [InlineData(GetMemberHeaders, false)]
        public void ProbeExpressionEvaluator_TemplateDump_DoesNotEnumerateCustomDictionarySubclass(string expression, bool dumpHolder)
        {
            // Only the exact dictionary types snapshot capture supports are enumerated, so a subclass of Dictionary<,> isn't.
            var customDictionary = new EnumeratorTrackingGenericDictionary { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } };

            var result = EvaluateTemplateOnTarget(new DumpGenericIDictionaryFieldHolder(customDictionary), expression);

            customDictionary.GetEnumeratorCallCount.Should().Be(0);
            result.Template.Should().Be(dumpHolder ? "value=headers=" + typeof(IDictionary<string, string>).FullName : "value=<GetEnumeratorCallCount>k__BackingField=0");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_NullDictionary_RendersNull()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("NullDictionaryLocal", typeof(Dictionary<string, string>), null, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""NullDictionaryLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("null");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [MemberData(nameof(DictionaryFieldHolders))]
        public void ProbeExpressionEvaluator_TemplateDump_DictionaryField_RedactsSensitiveValues(object holder, string expression)
        {
            var result = EvaluateTemplateOnTarget(holder, expression);

            result.Template.Should().Contain("[password, {redacted}]");
            result.Template.Should().Contain("[public, hello]");
            result.Template.Should().NotContain("TOP_SECRET_VALUE");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(true, DumpTarget, "")]
        [InlineData(false, GetMemberHeaders, "")]
        [InlineData(false, DumpTarget, "headers=")]
        public void ProbeExpressionEvaluator_TemplateDump_DoesNotEnumerateCustomDictionaryBehindReadOnlyDictionary(bool dumpWrapper, string expression, string fieldPrefix)
        {
            // ReadOnlyDictionary is a Microsoft type, but its enumerator calls the wrapped dictionary's enumerator.
            var customDictionary = new EnumeratorTrackingGenericDictionary { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } };
            var wrapper = new ReadOnlyDictionary<string, string>(customDictionary);
            var renderedType = dumpWrapper ? wrapper.GetType() : typeof(IDictionary<string, string>);

            var result = EvaluateTemplateOnTarget(dumpWrapper ? wrapper : new DumpGenericIDictionaryFieldHolder(wrapper), expression);

            customDictionary.GetEnumeratorCallCount.Should().Be(0);
            result.Template.Should().Be("value=" + fieldPrefix + renderedType.FullName);
            result.Errors.Should().BeNullOrEmpty();
        }

#if NET8_0_OR_GREATER
        [Theory]
        [InlineData(true, DumpTarget, "")]
        [InlineData(false, GetMemberHeaders, "")]
        [InlineData(false, DumpTarget, "headers=")]
        public void ProbeExpressionEvaluator_TemplateDump_UnsupportedMicrosoftDictionary_RendersTypeName(bool dumpDictionary, string expression, string fieldPrefix)
        {
            // FrozenDictionary keeps its values in an array field, which a field dump would print without key redaction.
            var dictionary = new Dictionary<string, string> { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } }.ToFrozenDictionary();
            var renderedType = dumpDictionary ? dictionary.GetType() : typeof(IReadOnlyDictionary<string, string>);

            var result = EvaluateTemplateOnTarget(dumpDictionary ? dictionary : new DumpGenericIReadOnlyDictionaryFieldHolder(dictionary), expression);

            result.Template.Should().Be("value=" + fieldPrefix + renderedType.FullName);
            result.Errors.Should().BeNullOrEmpty();
        }
#endif

#if !NETFRAMEWORK
        [Theory]
        [MemberData(nameof(UnsupportedMicrosoftKeyValueCollections))]
        public void ProbeExpressionEvaluator_TemplateDump_UnsupportedMicrosoftKeyValueCollection_RendersTypeName(object target, string expression, Type renderedType)
        {
            var result = EvaluateTemplateOnTarget(target, expression);

            result.Template.Should().Be("value=" + renderedType.FullName);
            result.Errors.Should().BeNullOrEmpty();
        }
#endif

        [Theory]
        [InlineData("_items")]
        [InlineData("_itemsInterface")]
        [InlineData("_readOnlyItems")]
        [InlineData("_headers")]
        public void ProbeExpressionEvaluator_TemplateDump_GetMemberDumpsFieldsOfCustomerRuntimeType(string memberName)
        {
            // getmember keeps the declared collection type, but the runtime type's enumerator is customer code.
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(CustomerRuntimeTypesHolder), new CustomerRuntimeTypesHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, $@"{{""getmember"":[{{""ref"":""DumpHolderLocal""}},""{memberName}""]}}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("<CustomerField>k__BackingField=1");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_FieldsOfCustomerRuntimeTypeDumpDeclaredTypeName()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(CustomerRuntimeTypesHolder), new CustomerRuntimeTypesHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().StartWith("_items=System.Collections.Generic.List`1");
            result.Template.Should().Contain(", _itemsInterface=System.Collections.Generic.IList`1");
            result.Template.Should().Contain(", _readOnlyItems=System.Collections.Generic.IReadOnlyList`1");
            result.Template.Should().Contain(", _headers=System.Collections.Generic.Dictionary`2");
            result.Template.Should().NotContain(CustomerDumpMarker);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_GetMemberDumpsAllowedRuntimeType()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(CollectionFieldsHolder), new CollectionFieldsHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""getmember"":[{""ref"":""DumpHolderLocal""},""items""]}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("[a, b]");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""coreLib""]}", "System.InvalidOperationException, operation failed, ")]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""customer""]}", "Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+ThrowingMessageException, customer message")]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""customerWithoutMessage""]}", "Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+CustomerException")]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""outsideCoreLib""]}", "System.Xml.XmlException, bad xml")]
        [InlineData(@"{""ref"":""DumpHolderLocal""}", "coreLib=System.InvalidOperationException, operation failed, , customer=Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+ThrowingMessageException, customer message, customerWithoutMessage=Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+CustomerException, outsideCoreLib=System.Xml.XmlException, bad xml")]
        [InlineData(@"{""ref"":""CustomerExceptionLocal""}", "Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+ThrowingMessageException, customer message")]
        [InlineData(@"{""ref"":""CustomerExceptionItemsLocal""}", "[Datadog.Trace.Tests.Debugger.DebuggerExpressionLanguageTests+ThrowingMessageException, customer message]")]
        public void ProbeExpressionEvaluator_TemplateDump_ExceptionCallsMembersOnlyOnCoreLibRuntimeType(string json, string expected)
        {
            // Any runtime type outside CoreLib shows the _message field, so the throwing overrides never run.
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpExceptionFieldsHolder), new DumpExceptionFieldsHolder(), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("CustomerExceptionLocal", typeof(ThrowingMessageException), new ThrowingMessageException("customer message"), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("CustomerExceptionItemsLocal", typeof(List<Exception>), new List<Exception> { new ThrowingMessageException("customer message") }, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, json, null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be(expected);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(typeof(InvalidOperationException))]
        [InlineData(typeof(CustomerException))]
        public void ProbeExpressionEvaluator_TemplateDump_NullExceptionRootShowsDeclaredTypeName(Type declaredType)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("ExceptionLocal", declaredType, null, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""ExceptionLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be(declaredType.FullName);
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(new[] { "a", "b" }, "[a, b]", "{[a, a], [b, b]}")]
        [InlineData(new[] { "a", "b", "c" }, "[a, b, c]", "{[a, a], [b, b], [c, c]}")]
        [InlineData(new[] { "a", "b", "c", "d" }, "[a, b, c, ...]", "{[a, a], [b, b], [c, c], ...}")]
        public void ProbeExpressionEvaluator_TemplateDump_CollectionDumpSeparatorsAndFieldNames(string[] items, string expectedList, string expectedDictionary)
        {
            var list = new List<string>(items);
            var dictionary = items.ToDictionary(item => item);
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("FormatListLocal", typeof(List<string>), list, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("FormatDictionaryLocal", typeof(Dictionary<string, string>), dictionary, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpCollectionFieldsHolder), new DumpCollectionFieldsHolder(list, dictionary, missing: null), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(string.Empty, @"{""ref"":""FormatListLocal""}", null),
                    new DebuggerExpression(null, null, " | "),
                    new DebuggerExpression(string.Empty, @"{""ref"":""FormatDictionaryLocal""}", null),
                    new DebuggerExpression(null, null, " | "),
                    new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be($"{expectedList} | {expectedDictionary} | _list={expectedList}, _map={expectedDictionary}, _missing=null");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_ArrayAndInterfaceFields_AreEnumerated()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("InterfaceHolderLocal", typeof(DumpCollectionInterfaceFieldsHolder), new DumpCollectionInterfaceFieldsHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""InterfaceHolderLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("_array=[a, b, c, ...], _readOnlyList=[x, y], _genericDictionary={[k, v]}");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_ReflectionTypeLoadExceptionDoesNotReadLoaderExceptionMessages()
        {
            // On .NET Core, ReflectionTypeLoadException.Message reads each loader exception's Message.
            var exception = new ReflectionTypeLoadException(Type.EmptyTypes, [new ThrowingMessageException("loader")], "loader failed");
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("ExceptionLocal", typeof(ReflectionTypeLoadException), exception, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(SingleExceptionFieldHolder), new SingleExceptionFieldHolder(exception), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(string.Empty, @"{""ref"":""ExceptionLocal""}", null),
                    new DebuggerExpression(null, null, " | "),
                    new DebuggerExpression(string.Empty, @"{""getmember"":[{""ref"":""DumpHolderLocal""},""error""]}", null),
                    new DebuggerExpression(null, null, " | "),
                    new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            const string expected = "System.Reflection.ReflectionTypeLoadException, loader failed";
            result.Template.Should().Be($"{expected} | {expected} | error={expected}");
            result.Errors.Should().BeNullOrEmpty();
        }

#if NETCOREAPP3_0_OR_GREATER
        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_SwitchExpressionExceptionDoesNotFormatUnmatchedValue()
        {
            // SwitchExpressionException.Message formats the unmatched value, which calls its ToString.
            var exception = new SwitchExpressionException(new ThrowsOnToStringKey());
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(SingleExceptionFieldHolder), new SingleExceptionFieldHolder(exception), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""getmember"":[{""ref"":""DumpHolderLocal""},""error""]}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().StartWith("System.Runtime.CompilerServices.SwitchExpressionException, ");
            result.Errors.Should().BeNullOrEmpty();
        }
#endif

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_GetMemberCollectionClassOutsideAllowlistDumpsFields()
        {
            // Collection<T> isn't on the snapshot allowlist, so its fields are dumped, not its items.
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(CollectionFieldsHolder), new CollectionFieldsHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""getmember"":[{""ref"":""DumpHolderLocal""},""collection""]}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().StartWith("items=");
            result.Template.Should().NotContain("[a, b]");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionEvaluator_TemplateDump_NullCheckDoesNotInvokeEqualityOperator()
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("CustomerValueLocal", typeof(ThrowingEqualityOperator), new ThrowingEqualityOperator(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, @"{""ref"":""CustomerValueLocal""}", null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be("_value=1");
            result.Errors.Should().BeNullOrEmpty();
        }

        [Theory]
        [InlineData(@"{""ref"":""StructLocal""}", "count=1, password={redacted}", false)]
        [InlineData(@"{""ref"":""PublicEntryLocal""}", "key=public, value=hello", false)]
        [InlineData(@"{""ref"":""SensitiveEntryLocal""}", "{redacted}", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""entry""]}", "{redacted}", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""nullableEntry""]}", "{redacted}", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""dictionaryEntry""]}", "{redacted}", false)]
        [InlineData(@"{""ref"":""NullEntryLocal""}", "null", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""boxedEntry""]}", "{redacted}", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""boxedDictionaryEntry""]}", "{redacted}", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""boxedPublicEntry""]}", "key=public, value=hello", false)]
        [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""valueTypeEntry""]}", "{redacted}", false)]
        // An entry read from a typed list is guarded by its key, so its redaction is reported. The dump redacts the
        // other entries without reporting them.
        [InlineData(@"{""index"":[{""ref"":""EntriesLocal""},0]}", "{redacted}", true)]
        [InlineData(@"{""index"":[{""ref"":""EntriesLocal""},1]}", "key=public, value=hello", false)]
        [InlineData(@"{""index"":[{""ref"":""BoxedEntriesLocal""},0]}", "{redacted}", false)]
        public void ProbeExpressionEvaluator_TemplateDump_StructRootDumpsFieldsAndRedactsEntryBySensitiveKey(string json, string expected, bool isReported)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("NullEntryLocal", typeof(KeyValuePair<string, string>?), null, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("EntriesLocal", typeof(List<KeyValuePair<string, string>>), new List<KeyValuePair<string, string>> { new("password", "TOP_SECRET_VALUE"), new("public", "hello") }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("BoxedEntriesLocal", typeof(List<object>), new List<object> { new KeyValuePair<string, string>("password", "TOP_SECRET_VALUE") }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("StructLocal", typeof(DumpSensitiveStruct), new DumpSensitiveStruct(1, "TOP_SECRET_VALUE"), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("PublicEntryLocal", typeof(KeyValuePair<string, string>), new KeyValuePair<string, string>("public", "hello"), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("SensitiveEntryLocal", typeof(KeyValuePair<string, string>), new KeyValuePair<string, string>("password", "TOP_SECRET_VALUE"), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpDictionaryEntryFieldsHolder), new DumpDictionaryEntryFieldsHolder(), ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, json, null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);

            result.Template.Should().Be(expected);
            AssertRedactionError(result, isReported);
        }

        [Fact]
        public void ProbeExpressionEvaluator_SpanDecorationDump_RedactsSensitiveObjectFields()
        {
            const string passwordSecret = "DD_PASSWORD_SECRET";
            const string apiKeySecret = "DD_API_KEY_SECRET";
            const string publicValue = "DD_PUBLIC_VALUE";
            var scopeMembers = CreateScopeMembers();
            var holder = new DumpRedactionObjectHolder(passwordSecret, apiKeySecret, publicValue);
            scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpRedactionObjectHolder), holder, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: null,
                condition: null,
                metric: null,
                spanDecorations:
                [
                    new KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>(
                        null,
                        [new KeyValuePair<string, DebuggerExpression?[]>("tag", [new DebuggerExpression(string.Empty, @"{""ref"":""DumpHolderLocal""}", null)])])
                ],
                captureExpressions: null);

            var result = evaluator.Evaluate(scopeMembers);
            var decoration = result.Decorations.Should().ContainSingle().Subject;

            decoration.TagName.Should().Be("tag");
            decoration.Value.Should().NotContain(passwordSecret);
            decoration.Value.Should().NotContain(apiKeySecret);
            decoration.Value.Should().Contain("{redacted}");
            decoration.Value.Should().Contain(publicValue);
            decoration.Errors.Should().BeNullOrEmpty();
            result.Errors.Should().BeNullOrEmpty();
        }

        [Fact]
        public void ProbeExpressionParser_StaticMemberOnTypeWithCctor_IsUndefinedWithoutInitializingType()
        {
            _staticExpressionInitializedCount = 0;

            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(StaticExpressionWithCctor), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "this"
                                    },
                                    "StaticProperty"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Same(UndefinedValue.Instance, result);
            Assert.Equal(0, _staticExpressionInitializedCount);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("could trigger the declaring type initializer", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_UndefinedValueStringDump_PreservesLegacyMarker()
        {
            var scopeMembers = CreateScopeMembers();

            const string json = """
                                {
                                  "ref": "missing"
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal(nameof(UndefinedValue), result);
            var error = Assert.Single(compiled.Errors);
            Assert.Contains("The property or field does not exist", error.Message);
        }

        [Fact]
        public void ProbeExpressionParser_StaticConstantOnTypeWithCctor_StillEvaluatesWithoutInitializingType()
        {
            _staticExpressionInitializedCount = 0;

            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(StaticExpressionWithCctor), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "this"
                                    },
                                    "ConstantField"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal("constant-value", result);
            Assert.Equal(0, _staticExpressionInitializedCount);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        [Fact]
        public void ProbeExpressionParser_StaticEnumConstantOnTypeWithCctor_PreservesFieldType()
        {
            _staticExpressionInitializedCount = 0;

            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", typeof(StaticExpressionWithCctor), null, ScopeMemberKind.This);

            const string json = """
                                {
                                  "getmember": [
                                    {
                                      "ref": "this"
                                    },
                                    "EnumConstantField"
                                  ]
                                }
                                """;

            var compiled = ProbeExpressionParser<StaticExpressionEnum>.ParseExpression(json, scopeMembers);
            var result = EvaluateCompiled(compiled, scopeMembers);

            Assert.Equal(StaticExpressionEnum.One, result);
            Assert.Equal(0, _staticExpressionInitializedCount);
            Assert.True(compiled.Errors == null || compiled.Errors.Length == 0);
        }

        private static string CreateInstanceOfJson(string valueJson, string typeName)
        {
            return $$"""
                    {
                      "instanceof": [
                        {{valueJson}},
                        "{{typeName}}"
                      ]
                    }
                    """;
        }

        private static Assembly CreateDynamicAssembly(string assemblyName, params string[] typeNames)
        {
            var source = new StringBuilder();
            for (var i = 0; i < typeNames.Length; i++)
            {
                var typeName = typeNames[i];
                var lastDotIndex = typeName.LastIndexOf('.');
                source.Append("namespace ")
                      .Append(typeName.Substring(0, lastDotIndex))
                      .Append(" { public class ")
                      .Append(CreateDynamicTypeDeclaration(typeName.Substring(lastDotIndex + 1)))
                      .Append(" { } }");
            }

            var compilation = CSharpCompilation.Create(
                assemblyName,
                syntaxTrees: [CSharpSyntaxTree.ParseText(source.ToString())],
                references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var stream = new MemoryStream();
            var result = compilation.Emit(stream);
            result.Success.Should().BeTrue(string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
            return Assembly.Load(stream.ToArray());
        }

        private static string CreateDynamicTypeDeclaration(string typeName)
        {
            var arityIndex = typeName.IndexOf('`');
            if (arityIndex < 0)
            {
                return typeName;
            }

            var arity = int.Parse(typeName.Substring(arityIndex + 1));
            var builder = new StringBuilder(typeName.Substring(0, arityIndex));
            builder.Append('<');
            for (var i = 0; i < arity; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                builder.Append('T').Append(i);
            }

            builder.Append('>');
            return builder.ToString();
        }

        private static (T Value, bool IsRedacted) EvaluateCompiledWithRedaction<T>(CompiledExpression<T> compiled, MethodScopeMembers scopeMembers)
        {
            var value = EvaluateCompiledWithBudget(compiled, scopeMembers, out var budget);
            return (value, budget.TakeRuntimeRedaction());
        }

        private static T EvaluateCompiledWithBudget<T>(CompiledExpression<T> compiled, MethodScopeMembers scopeMembers, out EvaluationBudget budget)
        {
            compiled.BudgetedDelegate.Should().NotBeNull();
            budget = EvaluationBudget.Create(TestMaxEvaluationTimeInMilliseconds);
            return compiled.BudgetedDelegate(
                scopeMembers.InvocationTarget,
                scopeMembers.Return,
                scopeMembers.Duration,
                scopeMembers.Exception,
                scopeMembers.Members,
                ref budget);
        }

        // A logger that writes every level and records the skipped-item line.
        private static Mock<IDatadogLogger> CreateSkippedItemLog()
        {
            var log = new Mock<IDatadogLogger>();
            log.Setup(l => l.IsEnabled(It.IsAny<LogEventLevel>())).Returns(true);
            return log;
        }

        private static void VerifySkippedItemLog(Mock<IDatadogLogger> log, Times times)
        {
            // ReSharper disable ExplicitCallerInfoArgument
            log.Verify(
                l => l.Information(
                    It.Is<string>(message => message.Contains("skipped an item")),
                    SkippedItemProbeId,
                    It.IsAny<int>(),
                    It.IsAny<string>()),
                times);
            // ReSharper restore ExplicitCallerInfoArgument
        }

        private static void AssertRedactionError(ExpressionEvaluationResult result, bool isReported)
        {
            if (isReported)
            {
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }
            else
            {
                result.Errors.Should().BeNullOrEmpty();
            }
        }

        private static void AssertCaptureFilterPredicateIsConstant(Expression expression)
        {
            var filter = new CallFinder(nameof(FilterEvaluationHelpers.FilterForCapture));
            filter.Visit(expression);
            filter.Found.Should().NotBeNull();
            filter.Found.Arguments[1].Should().BeAssignableTo<ConstantExpression>();
        }

        private async Task Test(string expressionTestFilePath)
        {
            // Arrange
            var evaluator = GetEvaluator(expressionTestFilePath);
            var settings = ConfigureVerifySettings(expressionTestFilePath);

            // Act
            var result = Evaluate(evaluator);

            // Assert
            var toVerify = GetStringToVerify(evaluator.Evaluator, result);
            await Verifier.Verify(toVerify, settings);
        }

        private (ProbeExpressionEvaluator Evaluator, MethodScopeMembers ScopeMembers) GetEvaluator(string expressionTestFilePath)
        {
            var jsonExpression = File.ReadAllText(expressionTestFilePath);
            var dsl = GetDslPart(jsonExpression);
            var json = GetJsonPart(jsonExpression);
            var scopeMembers = CreateScopeMembers();
            DebuggerExpression? condition = null;
            DebuggerExpression?[] templates;
            DebuggerExpression? metrics = null;
            KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>[] spanDecorations = null;
            var dirName = new DirectoryInfo(Path.GetDirectoryName(expressionTestFilePath)).Name;
            if (dirName == ConditionsFolder)
            {
                condition = new DebuggerExpression(dsl, json, null);
                templates = new DebuggerExpression?[] { new(DefaultDslTemplate, DefaultJsonTemplate, null) };
            }
            else if (dirName == TemplatesFolder)
            {
                templates = new DebuggerExpression?[] { new(null, null, "The result of the expression is: "), new(dsl, json, null) };
            }
            else if (dirName == MetricsFolder)
            {
                metrics = new DebuggerExpression(dsl, json, null);
                templates = new DebuggerExpression?[] { new(DefaultDslTemplate, DefaultJsonTemplate, null) };
            }
            else
            {
                throw new Exception($"{nameof(DebuggerExpressionLanguageTests)}.{nameof(GetEvaluator)}: Incorrect folder name");
            }

            return (CreateEvaluator(templates, condition, metrics, spanDecorations, captureExpressions: null), scopeMembers);
        }

        private VerifySettings ConfigureVerifySettings(string expressionTestFilePath)
        {
            var settings = new VerifySettings();
            settings.UseFileName($"{nameof(DebuggerExpressionLanguageTests)}.{Path.GetFileNameWithoutExtension(expressionTestFilePath)}");
            settings.DisableRequireUniquePrefix();
            settings.UseDirectory("ProbeExpressionsResources/Approvals");
            return settings;
        }

        private string GetDslPart(string json)
        {
            var reader = new JsonTextReader(new StringReader(json));

            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.PropertyName)
                {
                    continue;
                }

                if (reader.Value?.ToString() == "dsl")
                {
                    reader.Read();
                    return reader.Value?.ToString();
                }
            }

            throw new InvalidOperationException("DSL part not found in the json file");
        }

        private string GetJsonPart(string json)
        {
            int startsFrom = json.IndexOf($",{Environment.NewLine}", StringComparison.Ordinal);
            return $"{Environment.NewLine}{{{json.Substring(startsFrom + 1)}";
        }

        private MethodScopeMembers CreateScopeMembers()
        {
            var scope = new MethodScopeMembers();
            scope.Set(new MethodScopeMembersParameters(10, 5));
            // Add locals
            scope.AddMember(new ScopeMember("IntLocal", TestObject.IntNumber.GetType(), TestObject.IntNumber, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("DoubleLocal", TestObject.DoubleNumber.GetType(), TestObject.DoubleNumber, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("StringLocal", TestObject.String.GetType(), TestObject.String, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("CollectionLocal", TestObject.Collection.GetType(), TestObject.Collection, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("CollectionIntLocal", TestObject.CollectionInt.GetType(), TestObject.CollectionInt, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("HashIntLocal", TestObject.HashInt.GetType(), TestObject.HashInt, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("ArrayLocal", TestObject.Array.GetType(), TestObject.Array, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("CustomArrayLocal", TestObject.CustomArray.GetType(), TestObject.CustomArray, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("DictionaryLocal", TestObject.Dictionary.GetType(), TestObject.Dictionary, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("NestedObjectLocal", TestObject.Nested.GetType(), TestObject.Nested, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("NullLocal", TestObject.Nested.GetType(), TestObject.Null, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("BooleanValue", TestObject.BooleanValue.GetType(), TestObject.BooleanValue, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("Char", TestObject.Char.GetType(), TestObject.Char, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("AnotherChar", TestObject.AnotherChar.GetType(), TestObject.AnotherChar, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("NullableNotNullValueLocal", typeof(Guid?), TestObject.NullableNotNullValue, ScopeMemberKind.Local));
            scope.AddMember(new ScopeMember("NullableNullValueLocal", typeof(Guid?), TestObject.NullableNullValue, ScopeMemberKind.Local));

            // Add arguments
            scope.AddMember(new ScopeMember("IntArg", TestObject.IntNumber.GetType(), TestObject.IntNumber, ScopeMemberKind.Argument));
            scope.AddMember(new ScopeMember("DoubleArg", TestObject.DoubleNumber.GetType(), TestObject.DoubleNumber, ScopeMemberKind.Argument));
            scope.AddMember(new ScopeMember("StringArg", TestObject.String.GetType(), TestObject.String, ScopeMemberKind.Argument));
            scope.AddMember(new ScopeMember("CollectionArg", TestObject.Collection.GetType(), TestObject.Collection, ScopeMemberKind.Argument));
            scope.AddMember(new ScopeMember("NestedObjectArg", TestObject.Nested.GetType(), TestObject.Nested, ScopeMemberKind.Argument));

            // Add "this" member
            scope.InvocationTarget = new ScopeMember("this", TestObject.GetType(), TestObject, ScopeMemberKind.This);

            // Add "return" member
            scope.Return = new ScopeMember("Dummy Return", typeof(string), "I'm a return value", ScopeMemberKind.Return);

            // Add "duration" member
            scope.Duration = new ScopeMember("@duration", typeof(TimeSpan), TimeSpan.FromMilliseconds(20), ScopeMemberKind.Duration);

            // Add "exception" member
            scope.Exception = new InvalidCastException("Can not cast X to Y");

            return scope;
        }

        private ProbeExpressionEvaluator CreateEvaluator(
            DebuggerExpression?[] templates,
            DebuggerExpression? condition,
            DebuggerExpression? metric,
            KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>[] spanDecorations,
            CaptureExpressionDefinition[] captureExpressions,
            int maxEvaluationTimeInMilliseconds = TestMaxEvaluationTimeInMilliseconds,
            IDatadogLogger log = null)
        {
            return new ProbeExpressionEvaluator(templates, condition, metric, spanDecorations, captureExpressions, maxEvaluationTimeInMilliseconds, SkippedItemProbeId, log);
        }

        // A probe template: a "value=" literal, then the template expression when there is one.
        private ProbeExpressionEvaluator CreateTemplateEvaluator(string template, string condition, IDatadogLogger log = null)
        {
            DebuggerExpression?[] templates = template is null
                                                  ? [new DebuggerExpression(null, null, "value=")]
                                                  : [new DebuggerExpression(null, null, "value="), new DebuggerExpression(string.Empty, template, null)];
            return CreateEvaluator(
                templates: templates,
                condition: condition is null ? null : new DebuggerExpression(string.Empty, condition, null),
                metric: null,
                spanDecorations: null,
                captureExpressions: null,
                log: log);
        }

        private T EvaluateCompiled<T>(CompiledExpression<T> compiled, MethodScopeMembers scopeMembers)
        {
            return EvaluateCompiledWithRedaction(compiled, scopeMembers).Value;
        }

        private ExpressionEvaluationResult EvaluateAllowedToStringTypesTemplate(string json, Uri uri, StackTrace stackTrace)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("HolderLocal", typeof(AllowedToStringTypesHolder), new AllowedToStringTypesHolder(uri, stackTrace), ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("UriListLocal", typeof(List<Uri>), new List<Uri> { uri }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("StackTraceListLocal", typeof(List<StackTrace>), new List<StackTrace> { stackTrace }, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates: [new DebuggerExpression(string.Empty, json, null)],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            return evaluator.Evaluate(scopeMembers);
        }

        private MethodScopeMembers CreateScopeMembersWithDictionaries(string key)
        {
            const string secret = "TOP_SECRET_VALUE";
            var scopeMembers = CreateScopeMembers();
            scopeMembers.AddMember(new ScopeMember("BoolDictionaryLocal", typeof(Dictionary<string, bool>), new Dictionary<string, bool> { { key, true } }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("StringDictionaryLocal", typeof(Dictionary<string, string>), new Dictionary<string, string> { { key, secret } }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("IntDictionaryLocal", typeof(Dictionary<string, int>), new Dictionary<string, int> { { key, 3 } }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("ListDictionaryLocal", typeof(Dictionary<string, List<string>>), new Dictionary<string, List<string>> { { key, [secret] } }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember("LookupDictionaryLocal", typeof(Dictionary<string, string>), new Dictionary<string, string> { { secret, "found" } }, ScopeMemberKind.Local));
            scopeMembers.AddMember(new ScopeMember(
                "PairListDictionaryLocal",
                typeof(Dictionary<string, List<KeyValuePair<string, string>>>),
                new Dictionary<string, List<KeyValuePair<string, string>>> { { key, [new KeyValuePair<string, string>("password", secret)] } },
                ScopeMemberKind.Local));
            return scopeMembers;
        }

        private SensitiveAutoPropertyHolder CreateSensitiveAutoPropertyHolder()
        {
            return new SensitiveAutoPropertyHolder { Password = "TOP_SECRET_VALUE", ApiKey = "TOP_SECRET_VALUE", Data = "PUBLIC_VALUE" };
        }

        private string GetFieldName(object target, string fieldNamePrefix)
        {
            return target.GetType()
                         .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .Single(field => field.Name.StartsWith(fieldNamePrefix, StringComparison.Ordinal))
                         .Name;
        }

        private ExpressionEvaluationResult EvaluateTemplateOnTarget(object target, string json)
        {
            var scopeMembers = CreateScopeMembers();
            scopeMembers.InvocationTarget = new ScopeMember("this", target.GetType(), target, ScopeMemberKind.This);
            scopeMembers.AddMember(new ScopeMember("TargetLocal", target.GetType(), target, ScopeMemberKind.Local));

            var evaluator = CreateEvaluator(
                templates:
                [
                    new DebuggerExpression(null, null, "value="),
                    new DebuggerExpression(string.Empty, json, null)
                ],
                condition: null,
                metric: null,
                spanDecorations: null,
                captureExpressions: null);

            return evaluator.Evaluate(scopeMembers);
        }

        private (string Template, bool? Condition, double? Metric, List<EvaluationError> Errors) Evaluate((ProbeExpressionEvaluator Evaluator, MethodScopeMembers ScopeMembers) evaluator)
        {
            var result = evaluator.Evaluator.Evaluate(evaluator.ScopeMembers);
            return (result.Template, result.Condition, result.Metric, result.Errors);
        }

        private string GetStringToVerify(ProbeExpressionEvaluator evaluator, (string Template, bool? Condition, double? Metric, List<EvaluationError> Errors) evaluationResult)
        {
            var builder = new StringBuilder();
            if (evaluationResult.Condition.HasValue)
            {
                builder.AppendLine("Condition:");
                builder.AppendLine($"Json:{evaluator.Condition.Value.Json}");
                builder.AppendLine($"Expression: {SanitizeExpression(evaluator.CompiledCondition.Value.ParsedExpression)}");
                builder.AppendLine($"Result: {evaluationResult.Condition}");
            }

            if (evaluator.Templates.Any(t => t?.Dsl != DefaultDslTemplate))
            {
                builder.AppendLine("Template:");
                AppendLabelledLine(builder, "Segments", string.Join(Environment.NewLine, evaluator.Templates.Select(t => t?.Json)));
                AppendLabelledLine(builder, "Expressions", string.Join(Environment.NewLine, evaluator.CompiledTemplates.Where(t => t.ParsedExpression != null).Select(t => SanitizeExpression(t.ParsedExpression))));
                builder.AppendLine($"Result: {SanitizeEvaluationResult(evaluationResult.Template)}");
            }

            if (evaluationResult.Metric.HasValue)
            {
                builder.AppendLine("Metric:");
                builder.AppendLine($"Json:{evaluator.Metric.Value.Json}");
                builder.AppendLine($"Expression: {SanitizeExpression(evaluator.CompiledMetric.Value.ParsedExpression)}");
                builder.AppendLine($"Result: {evaluationResult.Metric}");
            }

            if (evaluationResult.Errors is { Count: > 0 })
            {
                builder.AppendLine("Errors:");
                builder.AppendLine($"{string.Join(Environment.NewLine, evaluationResult.Errors.Select(SanitizeEvaluationErrorStrings))}");
            }

            return builder.ToString();
        }

        private void AppendLabelledLine(StringBuilder builder, string label, string value)
        {
            if (StringUtil.IsNullOrEmpty(value))
            {
                builder.Append(label).AppendLine(":");
                return;
            }

            if (value.StartsWith(Environment.NewLine))
            {
                builder.Append(label).AppendLine(":");
                builder.AppendLine();
                builder.AppendLine(value.TrimStart('\r', '\n'));
                return;
            }

            builder.Append(label).Append(": ").AppendLine(value);
        }

        private string SanitizeExpression(System.Linq.Expressions.Expression expression)
        {
            return SanitizeExpression(ToReadableExpressionString(BudgetExpressionRenderingVisitor.Strip(expression)));
        }

        private string SanitizeExpression(string expression)
        {
            if (expression == null)
            {
                return string.Empty;
            }

            string pattern = @",(?=\d*d\b)";
            expression = Regex.Replace(expression, pattern, ".");
            expression = Regex.Replace(expression, @",\s*ref EvaluationBudget evaluationBudget", string.Empty);
            expression = Regex.Replace(expression, @",\s*ref evaluationBudget", string.Empty);
            expression = Regex.Replace(expression, @"[ \t]*EvaluationBudget\.ThrowIfExceeded\(ref evaluationBudget\);\r?\n", string.Empty);
            expression = Regex.Replace(expression, @"\bScopeMember scopeMember\b", "scopeMember");
            expression = Regex.Replace(expression, @"\bException exception\b", "exception");
            expression = Regex.Replace(expression, @"\bScopeMember\[\] scopeMemberArray\b", "scopeMemberArray");
            var filterLocalsReplacement =
                "${indent}string @string;" + Environment.NewLine +
                "${indent}var enumerable = (IEnumerable<string>)CollectionLocal;" + Environment.NewLine +
                "${indent}var enumerator = enumerable.GetEnumerator();" + Environment.NewLine +
                "${indent}var filterResult = new List<string>();";
            expression = Regex.Replace(
                expression,
                @"(?m)^(?<indent>[ \t]+)List<string> filterResult;\r?\n\k<indent>IEnumerable<string> enumerable;\r?\n\k<indent>IEnumerator<string> enumerator;\r?\n\k<indent>string @string;\r?\n\k<indent>enumerable = \(IEnumerable<string>\)CollectionLocal;\r?\n\k<indent>enumerator = enumerable\.GetEnumerator\(\);\r?\n\k<indent>filterResult = new List<string>\(\);",
                filterLocalsReplacement);
            expression = Regex.Replace(expression, @"[ \t]+(?=\r?\n)", string.Empty);
            return expression;
        }

        private string ToReadableExpressionString(System.Linq.Expressions.Expression expression)
        {
            try
            {
                return expression.ToReadableString();
            }
            catch (ArgumentException)
            {
                return expression.ToString();
            }
        }

        private string SanitizeEvaluationResult(string template)
        {
            // remove corlib assembly name
            template = template.Replace("mscorlib, ", string.Empty).Replace("System.Private.CoreLib, ", string.Empty);
            template = template.Replace("Empty=00000000-0000-0000-0000-000000000000, ", string.Empty);
            template = template.Replace("_a=0, _b=0, _c=0, _d=0, _e=0, ...", "_a=0, _b=0, _c=0, _d=0, ...");

            // remove assembly PublicKeyToken
            var tokenStartString = ", PublicKeyToken=";
            var tokenIndex = template.IndexOf(tokenStartString);
            if (tokenIndex >= 0)
            {
                const int guidLength = 16;
                template = template.Substring(0, tokenIndex) + template.Substring(tokenIndex + tokenStartString.Length + guidLength, template.Length - (tokenIndex + tokenStartString.Length + guidLength));
            }

            // remove assembly version
            const string versionExample = "Version=0.0.0.0, ";
            var versionIndex = template.IndexOf("Version=");
            if (versionIndex >= 0)
            {
                template = template.Substring(0, versionIndex) + template.Substring(versionIndex + versionExample.Length, template.Length - (versionIndex + versionExample.Length));
            }

            template = template.Replace(",  Culture=", ", Culture=");

            return template;
        }

        private EvaluationError SanitizeEvaluationErrorStrings(EvaluationError error)
        {
            // The exception.Message returns different string depend on runtime version

            var parameterNameIndex = error.Message.LastIndexOf($"{Environment.NewLine}Parameter name: ", StringComparison.CurrentCultureIgnoreCase);
            if (parameterNameIndex > 0 && parameterNameIndex + 1 < error.Message.Length)
            {
                error.Message = error.Message.Substring(0, parameterNameIndex);
            }
            else
            {
                parameterNameIndex = error.Message.LastIndexOf(" (Parameter ", StringComparison.CurrentCultureIgnoreCase);
                if (parameterNameIndex > 0 && parameterNameIndex + 1 < error.Message.Length)
                {
                    error.Message = error.Message.Substring(0, parameterNameIndex);
                }
            }

            // The expression.ToString returns different string depend on runtime version
            error.Expression = error.Expression.Replace("Convert(CollectionLocal.get_Item(100), String))", "Convert(CollectionLocal.get_Item(100)))");
            error.Expression = error.Expression.Replace(", ref evaluationBudget", string.Empty);
            return error;
        }

        internal struct TestStruct
        {
            public int IntNumber;

            public List<string> Collection;

            public List<int> CollectionInt;

            public HashSet<int> HashInt;

            public string[] Array;

            public NestedObject[] CustomArray;

            public Dictionary<string, string> Dictionary;

            public double DoubleNumber;

            public string String;

            public char Char;

            public char AnotherChar;

            public NestedObject Nested;

            public ChildNestedObject ChildNested;

            public NestedObject ParentAsChildNested;

            public NestedObject Null;

            public bool BooleanValue;

            public Guid? NullableNullValue;

            public Guid? NullableNotNullValue;

            public string EmptyString { get; set; }

            internal class NestedObject
            {
#pragma warning disable SA1401
#pragma warning disable SA1306
                // ReSharper disable once UnusedMember.Global
                protected static string ParentProtectedStaticMember = "Hello from parent protected static member";
#pragma warning restore SA1401 // Field is assigned but its value is never used
#pragma warning restore SA1306

#pragma warning disable CS0414 // Field is assigned but its value is never used
                private string _parentPrivateMember = "Hello from parent private member";
#pragma warning restore CS0414 // Field is assigned but its value is never used

                private NestedObject _circleRef;

                private TimeSpan _timeSpan = new TimeSpan();

                private Dictionary<string, int> _dictionary = new Dictionary<string, int>() { { "one", 1 }, { "two", 2 }, { "three", 3 }, { "four", 4 } };

                private IEnumerable<int> _ienumerable = Enumerable.Range(0, 4);

                private IReadOnlyList<int> _readonlyList = new ArraySegment<int>(new int[] { 1, 2, 3, 4 });

                private string _string = "I'm a string field";

                private List<List<int>> _listOfLists = new List<List<int>>()
                {
                    new List<int>()
                    {
                        1,
                        2,
                        3,
                        4,
                    },
                    new List<int>()
                    {
                        1,
                        2,
                        3,
                        4,
                    },
                    new List<int>()
                    {
                        1,
                        2,
                        3,
                        4,
                    },
                    new List<int>()
                    {
                        1,
                        2,
                        3,
                        4,
                    }
                };

                public string NestedString { get; set; }

                public NestedObject Nested { get; set; }

                public void CreateCircleRef()
                {
                    _circleRef = new NestedObject();
                    _circleRef._circleRef = new NestedObject();
                }

                public override string ToString()
                {
                    return _string + _timeSpan.ToString() + _dictionary.ToString() + _ienumerable.ToString() + _listOfLists.ToString() + _readonlyList.ToString();
                }
            }

            internal class ChildNestedObject : NestedObject
            {
#pragma warning disable SA1401
                // ReSharper disable once UnusedMember.Global
                public static string ChildPublicStaticMember = "Hello from child public static static member";
#pragma warning restore SA1401

#pragma warning disable CS0414 // Field is assigned but its value is never used
                private string _childPrivateMember = "Hello from child private member";
#pragma warning restore CS0414 // Field is assigned but its value is never used
            }
        }

        private readonly struct DumpSensitiveStruct
        {
            private readonly int count;

            private readonly string password;

            public DumpSensitiveStruct(int count, string password)
            {
                this.count = count;
                this.password = password;
            }
        }

        [Collection(nameof(RedactionTests))]
        public class RedactedTypeTests : IDisposable
        {
            private const string Secret = "TOP_SECRET_VALUE";
            private const string PublicValue = "PUBLIC_VALUE";
            private const string BaseItemAtIndex = @"{""index"":[{""ref"":""BaseListLocal""},INDEX]}";
            private const string ChainItemAtIndex = @"{""index"":[{""ref"":""ChainListLocal""},INDEX]}";
            private const string PairValueAtIndex = @"{""getmember"":[{""index"":[{""ref"":""BasePairListLocal""},INDEX]},""Value""]}";

            private readonly DebuggerExpressionLanguageTests _tests = new();

            public RedactedTypeTests()
            {
                Redaction.Instance.ResetInstance();
            }

            private interface ITarget
            {
            }

            // A value read from outside the items of a predicate, and whether it is redacted. The index rows read an item
            // of a guarded array, so their guards read the array's guard variable.
            public static IEnumerable<object[]> ValuesReadFromOutsideTheItems()
            {
                yield return [@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}", true];
                yield return [@"{""getmember"":[{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""BaseArrayWithRedactedItem""]},0]},""TestValue""]}", true];
                yield return [@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBasePublic""]},""TestValue""]}", false];
                yield return [@"{""getmember"":[{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""PublicBaseArray""]},0]},""TestValue""]}", false];
            }

            public void Dispose()
            {
                Redaction.Instance.ResetInstance();
            }

            [Theory]
            [InlineData(@"{""ref"":""PiiLocal""}")]
            [InlineData(@"{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""PiiLocal""},""TestValue""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""PiiAsBaseLocal""},""TestValue""]}")]
            [InlineData(@"{""eq"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""len"":{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}}")]
            [InlineData(@"{""index"":[{""ref"":""PiiListLocal""},0]}")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""PiiListLocal""},0]},""CustomKey""]}")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""PiiDictionaryLocal""},""first""]},""CustomKey""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""Redacted""]}")]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Redacted""]},""CustomKey""]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""eq"":[{""getmember"":[""@it"",""CustomKey""]},""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""CustomKey""]},""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiKeyDictionaryLocal""},{""eq"":[{""getmember"":[""@key"",""CustomKey""]},""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiKeyDictionaryLocal""},{""isDefined"":{""getmember"":[""@it"",""Key""]}}]}")]
            [InlineData(@"{""any"":[{""ref"":""HolderDictionaryLocal""},{""isDefined"":{""getmember"":[""@value"",""Redacted""]}}]}")]
            [InlineData(@"{""getmember"":[{""ref"":""this""},""CustomKey""]}")]
            [InlineData(@"{""ref"":""CustomKey""}")]
            [InlineData(@"{""getmember"":[{""ref"":""@return""},""CustomKey""]}")]
            public void ProbeExpressionEvaluator_TemplateReadingRedactedType_IsRedacted(string json)
            {
                var result = Evaluate(new RedactedTarget { TestValue = Secret, CustomKey = Secret }, template: json, condition: null);

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""eq"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""eq"":[{""getmember"":[{""index"":[{""ref"":""PiiListLocal""},0]},""CustomKey""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Redacted""]},""CustomKey""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""eq"":[{""getmember"":[""@it"",""CustomKey""]},""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""eq"":[{""ref"":""CustomKey""},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""gt"":[{""len"":{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}},0]}")]
            [InlineData(@"{""or"":[{""eq"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},""x""]},true]}")]
            [InlineData(@"{""instanceof"":[{""ref"":""@exception""},""System.InvalidCastException""]}")]
            [InlineData(@"{""gt"":[{""getmember"":[{""ref"":""PiiLocal""},""Age""]},30]}")]
            [InlineData(@"{""not"":{""getmember"":[{""ref"":""PiiLocal""},""Enabled""]}}")]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""getmember"":[""@it"",""Enabled""]}]}")]
            [InlineData(@"{""isEmpty"":{""filter"":[{""ref"":""RedactedListLocal""},{""isDefined"":""@it""}]}}")]
            [InlineData(@"{""isEmpty"":{""filter"":[{""ref"":""PiiListLocal""},{""getmember"":[""@it"",""Enabled""]}]}}")]
            [InlineData(@"{""eq"":[{""getmember"":[{""index"":[{""ref"":""PublicListLocal""},{""getmember"":[{""ref"":""PiiLocal""},""Age""]}]},""CustomKey""]},""x""]}")]
            [InlineData(@"{""isDefined"":{""index"":[{""ref"":""RedactedListLocal""},0]}}")]
            [InlineData(@"{""eq"":[{""substring"":[""abcdef"",{""getmember"":[{""ref"":""PiiLocal""},""Age""]},3]},""abc""]}")]
            [InlineData(@"{""eq"":[{""substring"":[""abcdef"",0,{""getmember"":[{""ref"":""PiiLocal""},""Age""]}]},""abc""]}")]
            public void ProbeExpressionEvaluator_ConditionReadingRedactedType_IsRedactionError(string json)
            {
                var result = Evaluate(new RedactedTarget { TestValue = Secret, CustomKey = Secret }, template: null, condition: json);

                result.Condition.Should().BeFalse();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""ref"":""PublicLocal""},""CustomKey""]}", PublicValue)]
            [InlineData(@"{""getmember"":[{""ref"":""PublicLocal""},""TestValue""]}", PublicValue)]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""PublicListLocal""},0]},""CustomKey""]}", PublicValue)]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""PublicDictionaryLocal""},""first""]},""CustomKey""]}", PublicValue)]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Public""]},""CustomKey""]}", PublicValue)]
            [InlineData(@"{""any"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""CustomKey""]},""PUBLIC_VALUE""]}]}", "True")]
            [InlineData(@"{""any"":[{""ref"":""PublicDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""CustomKey""]},""PUBLIC_VALUE""]}]}", "True")]
            [InlineData(@"{""len"":{""ref"":""PublicListLocal""}}", "1")]
            [InlineData(@"{""getmember"":[{""ref"":""this""},""CustomKey""]}", PublicValue)]
            [InlineData(@"{""ref"":""CustomKey""}", PublicValue)]
            [InlineData(@"{""getmember"":[{""ref"":""@return""},""CustomKey""]}", PublicValue)]
            public void ProbeExpressionEvaluator_TemplateReadingNonRedactedType_IsUnchanged(string json, string expected)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null);

                result.Template.Should().Be("value=" + expected);
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""RedactedListLocal""},{""isDefined"":""@it""}]}")]
            [InlineData(@"{""all"":[{""ref"":""RedactedListLocal""},{""eq"":[{""getmember"":[""@it"",""Name""]},""x""]}]}")]
            [InlineData(@"{""filter"":[{""ref"":""RedactedListLocal""},{""isDefined"":""@it""}]}")]
            [InlineData(@"{""len"":{""filter"":[{""ref"":""RedactedListLocal""},{""isDefined"":""@it""}]}}")]
            [InlineData(@"{""len"":{""ref"":""RedactedListLocal""}}")]
            [InlineData(@"{""isEmpty"":{""ref"":""RedactedListLocal""}}")]
            [InlineData(@"{""index"":[{""ref"":""RedactedListLocal""},0]}")]
            [InlineData(@"{""index"":[{""ref"":""PublicDictionaryLocal""},{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}]}")]
            [InlineData(@"{""index"":[{""ref"":""PublicListLocal""},{""getmember"":[{""ref"":""PiiLocal""},""Age""]}]}")]
            [InlineData(@"{""contains"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},""SECRET""]}")]
            [InlineData(@"{""contains"":[""TOP_SECRET_VALUE"",{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}]}")]
            [InlineData(@"{""matches"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},""TOP_.*""]}")]
            [InlineData(@"{""matches"":[""TOP_SECRET_VALUE"",{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]}]}")]
            [InlineData(@"{""substring"":[{""getmember"":[{""ref"":""PiiLocal""},""CustomKey""]},0,3]}")]
            [InlineData(@"{""substring"":[""abcdef"",0,{""getmember"":[{""ref"":""PiiLocal""},""Age""]}]}")]
            [InlineData(@"{""substring"":[""abcdef"",{""getmember"":[{""ref"":""PiiLocal""},""Age""]},3]}")]
            [InlineData(@"{""gt"":[{""getmember"":[{""ref"":""PiiLocal""},""Age""]},30]}")]
            [InlineData(@"{""not"":{""getmember"":[{""ref"":""PiiLocal""},""Enabled""]}}")]
            [InlineData(@"{""and"":[{""getmember"":[{""ref"":""PiiLocal""},""Enabled""]},true]}")]
            [InlineData(@"{""and"":[{""any"":[{""ref"":""RedactedListLocal""},{""eq"":[""@it"",5]}]},{""eq"":[1,1]}]}")]
            [InlineData(@"{""and"":[{""any"":[{""getmember"":[{""ref"":""HolderLocal""},""Redacted""]},""#comment"",{""eq"":[""@it"",5]}]},{""eq"":[1,1]}]}")]
            [InlineData(@"{""or"":[{""all"":[{""ref"":""RedactedListLocal""},{""eq"":[""@it"",5]}]},{""eq"":[1,1]}]}")]
            [InlineData(@"{""eq"":[{""len"":{""filter"":[{""ref"":""RedactedListLocal""},{""eq"":[""@it"",5]}]}},3]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""getmember"":[""@it"",""Enabled""]}]}")]
            [InlineData(@"{""all"":[{""ref"":""PiiListLocal""},{""getmember"":[""@it"",""Enabled""]}]}")]
            public void ProbeExpressionEvaluator_TemplateOperationOnRedactedValue_KeepsTemplateAsMessage(string json)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null);

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().NotBeEmpty().And.OnlyContain(error => error.IsRedaction);
                result.HasConditionError.Should().BeFalse();
                RenderSnapshotMessage(result).Should().Be("value={redacted}");
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]}")]
            [InlineData(@"{""len"":{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}}")]
            [InlineData(@"{""contains"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""SECRET""]}")]
            [InlineData(@"{""contains"":[""TOP_SECRET_VALUE"",{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}")]
            [InlineData(@"{""typeof"":{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]}}")]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""AsInterface""]}")]
            [InlineData(@"{""isDefined"":{""getmember"":[{""ref"":""HolderLocal""},""AsInterface""]}}")]
            [InlineData(@"{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""NamesAsList""]},0]}")]
            [InlineData(@"{""len"":{""getmember"":[{""ref"":""HolderLocal""},""NamesAsList""]}}")]
            [InlineData(@"{""any"":[{""getmember"":[{""ref"":""HolderLocal""},""NamesAsList""]},{""eq"":[""@it"",""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""filter"":[{""getmember"":[{""ref"":""HolderLocal""},""NamesAsList""]},{""isDefined"":""@it""}]}")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""BaseListLocal""},0]},""TestValue""]}")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""BaseDictionaryLocal""},""first""]},""TestValue""]}")]
            [InlineData(@"{""len"":{""getmember"":[{""ref"":""HolderLocal""},""BaseArray""]}}")]
            [InlineData(@"{""and"":[{""isDefined"":{""ref"":""HolderLocal""}},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""Enabled""]}]}")]
            [InlineData(@"{""or"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""Enabled""]},true]}")]
            public void ProbeExpressionEvaluator_TemplateReadingRedactedRuntimeType_IsRedacted(string json)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null);

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""ne"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""startsWith"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""TOP""]}")]
            [InlineData(@"{""gt"":[{""len"":{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}},0]}")]
            [InlineData(@"{""and"":[{""isDefined"":{""ref"":""HolderLocal""}},{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""TOP_SECRET_VALUE""]}]}")]
            [InlineData(@"{""or"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""Enabled""]},false]}")]
            [InlineData(@"{""eq"":[{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""NamesAsList""]},0]},""TOP_SECRET_VALUE""]}")]
            [InlineData(@"{""or"":[{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""x""]},true]}")]
            [InlineData(@"{""not"":{""and"":[{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""x""]},true]}}")]
            public void ProbeExpressionEvaluator_ConditionReadingRedactedRuntimeType_IsFalseWithRedactionError(string json)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: null, condition: json);

                result.Condition.Should().BeFalse();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            // In a predicate, an item of a redacted runtime type doesn't match and isn't reported: any skips it, filter
            // drops it and all is false. The redacted item's TestValue is TOP_SECRET_VALUE and its Enabled is true.
            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]}]}", "True")]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""TOP_SECRET_VALUE""]}]}", "False")]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""getmember"":[""@it"",""Enabled""]}]}", "False")]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", "False")]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""not"":{""eq"":[{""getmember"":[""@it"",""TestValue""]},""x""]}}]}", "False")]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""not"":{""and"":[{""eq"":[{""getmember"":[""@it"",""TestValue""]},""x""]},true]}}]}", "False")]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""not"":{""and"":[{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]},true]}}]}", "False")]
            [InlineData(@"{""len"":{""filter"":[{""ref"":""BaseListLocal""},{""not"":{""and"":[{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]},true]}}]}}", "0")]
            [InlineData(@"{""len"":{""filter"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}}", "1")]
            [InlineData(@"{""len"":{""filter"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""TOP_SECRET_VALUE""]}]}}", "0")]
            [InlineData(@"{""any"":[{""ref"":""BaseDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""TestValue""]},""PUBLIC_VALUE""]}]}", "True")]
            [InlineData(@"{""any"":[{""ref"":""BaseDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""TestValue""]},""TOP_SECRET_VALUE""]}]}", "False")]
            public void ProbeExpressionEvaluator_TemplateOverItemsOfRedactedRuntimeType_SkipsThemWithoutError(string json, string expected)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null);

                result.Template.Should().Be("value=" + expected);
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]}]}", true)]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""TOP_SECRET_VALUE""]}]}", false)]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""getmember"":[""@it"",""Enabled""]}]}", false)]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", false)]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""not"":{""and"":[{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]},true]}}]}", false)]
            [InlineData(@"{""any"":[{""ref"":""BaseDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""TestValue""]},""TOP_SECRET_VALUE""]}]}", false)]
            public void ProbeExpressionEvaluator_ConditionOverItemsOfRedactedRuntimeType_SkipsThemWithoutError(string json, bool expected)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: null, condition: json);

                result.Condition.Should().Be(expected);
                result.HasConditionError.Should().BeFalse();
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBasePublic""]},""TestValue""]}", PublicValue)]
            [InlineData(@"{""isDefined"":{""getmember"":[{""ref"":""HolderLocal""},""AsInterfacePublic""]}}", "True")]
            [InlineData(@"{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""PublicNamesAsList""]},0]}", PublicValue)]
            [InlineData(@"{""len"":{""getmember"":[{""ref"":""HolderLocal""},""PublicNamesAsList""]}}", "1")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""BaseListLocal""},1]},""TestValue""]}", PublicValue)]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""BaseDictionaryLocal""},""second""]},""TestValue""]}", PublicValue)]
            [InlineData(@"{""len"":{""getmember"":[{""ref"":""HolderLocal""},""PublicBaseArray""]}}", "1")]
            public void ProbeExpressionEvaluator_TemplateReadingNonRedactedRuntimeType_IsUnchanged(string json, string expected)
            {
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null);

                result.Template.Should().Be("value=" + expected);
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [InlineData(true, @"{""getmember"":[""@exception"",""_message""]}", "{redacted}")]
            [InlineData(true, @"{""len"":{""getmember"":[""@exception"",""_message""]}}", "{redacted}")]
            [InlineData(false, @"{""getmember"":[""@exception"",""_message""]}", Secret)]
            [InlineData(false, @"{""len"":{""getmember"":[""@exception"",""_message""]}}", "16")]
            public void ProbeExpressionEvaluator_TemplateReadingException_RedactsRedactedSubtype(bool isRedactedType, string json, string expected)
            {
                Exception exception = isRedactedType ? new SecretException(Secret) : new InvalidOperationException(Secret);

                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: json, condition: null, exception: exception);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, isRedactedType);
            }

            [Fact]
            public void ProbeExpressionEvaluator_TemplateReadingExceptionMessage_IsRedactedForRedactedSubtype()
            {
                // Message has no backing field, so it is never read; for a redacted subtype even that is redacted.
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: @"{""getmember"":[""@exception"",""Message""]}",
                    condition: null,
                    exception: new SecretException(Secret));

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().Contain(error => error.IsRedaction);
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_ConditionReadingException_IsFalseForRedactedSubtype(bool isRedactedType)
            {
                Exception exception = isRedactedType ? new SecretException(Secret) : new InvalidOperationException(Secret);

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: null,
                    condition: @"{""eq"":[{""getmember"":[""@exception"",""_message""]},""TOP_SECRET_VALUE""]}",
                    exception: exception);

                result.Condition.Should().Be(!isRedactedType);
                result.HasConditionError.Should().Be(isRedactedType);
                AssertRedactionError(result, isRedactedType);
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""Sealed""]}")]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Sealed""]},""TestValue""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""Count""]}")]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Point""]},""X""]}")]
            [InlineData(@"{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""NameArray""]},0]}")]
            [InlineData(@"{""any"":[{""getmember"":[{""ref"":""HolderLocal""},""NameArray""]},{""eq"":[""@it"",""x""]}]}")]
            [InlineData(@"{""getmember"":[{""ref"":""PublicLocal""},""CustomKey""]}")]
            public void ProbeExpressionParser_SealedOrValueDeclaredType_BuildsNoRuntimeGuard(string json)
            {
                CountRuntimeGuards(Compile(json)).Should().Be(0);
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]}")]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""BaseArray""]}")]
            [InlineData(@"{""getmember"":[""@exception"",""_message""]}")]
            public void ProbeExpressionParser_WithoutRedactedTypes_BuildsNoGuardForTypesThatCantHoldADeniedType(string json)
            {
                // Without configured redacted types only SecureString is redacted, which only object and IDisposable can hold.
                CountRuntimeGuards(Compile(json, configureRedactedTypes: false)).Should().Be(0);
            }

            [Fact]
            public void ProbeExpressionEvaluator_DeniedTypeBehindObjectMember_IsRedactedWithoutConfiguredTypes()
            {
                using var secureString = new SecureString();

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: @"{""getmember"":[{""ref"":""HolderLocal""},""AsObject""]}",
                    condition: null,
                    asObject: secureString,
                    configureRedactedTypes: false);

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Fact]
            public void ProbeExpressionEvaluator_ConditionOnDeniedTypeBehindObjectMember_IsFalseWithoutConfiguredTypes()
            {
                using var secureString = new SecureString();

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: null,
                    condition: @"{""isDefined"":{""getmember"":[{""ref"":""HolderLocal""},""AsObject""]}}",
                    asObject: secureString,
                    configureRedactedTypes: false);

                result.Condition.Should().BeFalse();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""ref"":""HolderLocal""},""AsBasePublic""]}", "HolderLocal.<AsBasePublic>k__BackingField.Missing")]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""Sealed""]},""Inner""]}", "HolderLocal.<Sealed>k__BackingField.<Inner>k__BackingField.Missing")]
            public void ProbeExpressionEvaluator_MissingMemberOfGuardedValue_NamesTheSourceExpression(string guardedValue, string expected)
            {
                CountRuntimeGuards(Compile(guardedValue)).Should().Be(1);

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: @"{""getmember"":[" + guardedValue + @",""Missing""]}",
                    condition: null);

                // The same text as for a missing member of an unguarded member.
                result.Errors.Should().ContainSingle().Which.Expression.Should().Be(expected);
            }

            [Theory]
            [InlineData(true, @"{""getmember"":[""@return"",""TestValue""]}", "{redacted}")]
            [InlineData(true, @"{""len"":{""getmember"":[""@return"",""TestValue""]}}", "{redacted}")]
            [InlineData(false, @"{""getmember"":[""@return"",""TestValue""]}", PublicValue)]
            [InlineData(false, @"{""len"":{""getmember"":[""@return"",""TestValue""]}}", "12")]
            public void ProbeExpressionEvaluator_ReturnWithBaseDeclaredType_RedactsRedactedRuntimeType(bool isRedactedType, string json, string expected)
            {
                TargetBase target = isRedactedType
                                        ? new RedactedTarget { TestValue = Secret, CustomKey = Secret }
                                        : new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue };

                var result = Evaluate(target, template: json, condition: null, returnType: typeof(TargetBase));

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, isRedactedType);
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_ConditionOnReturnWithBaseDeclaredType_IsFalseForRedactedRuntimeType(bool isRedactedType)
            {
                TargetBase target = isRedactedType
                                        ? new RedactedTarget { TestValue = Secret, CustomKey = Secret }
                                        : new PublicTarget { TestValue = Secret, CustomKey = PublicValue };

                var result = Evaluate(
                    target,
                    template: null,
                    condition: @"{""eq"":[{""getmember"":[""@return"",""TestValue""]},""TOP_SECRET_VALUE""]}",
                    returnType: typeof(TargetBase));

                result.Condition.Should().Be(!isRedactedType);
                result.HasConditionError.Should().Be(isRedactedType);
                AssertRedactionError(result, isRedactedType);
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_ReturnGuardedInsideAndOutsidePredicate_CompilesAndSkipsRedactedItem(bool isRedactedType)
            {
                // @return is guarded outside the predicate (the any source) and inside it (the index). Both share the
                // root block's guard, so the any operation outside the predicate never reads a predicate variable. The
                // item of a redacted runtime type doesn't match, and isn't reported.
                TargetBase item = isRedactedType
                                      ? new RedactedTarget { TestValue = Secret, CustomKey = Secret }
                                      : new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue };

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: null,
                    condition: @"{""any"":[""@return"",{""eq"":[""@it"",{""index"":[""@return"",0]}]}]}",
                    returnType: typeof(List<TargetBase>),
                    returnValue: new List<TargetBase> { item });

                result.Condition.Should().Be(!isRedactedType);
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_ReturnReadInsidePredicate_ReportsItsRedaction(bool isRedactedType)
            {
                // @return is checked by the root block, so a predicate that reads it reports its redaction like a read
                // outside a predicate does.
                TargetBase target = isRedactedType
                                        ? new RedactedTarget { TestValue = Secret, CustomKey = Secret }
                                        : new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue };

                var result = Evaluate(
                    target,
                    template: null,
                    condition: @"{""any"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[""@return"",""TestValue""]}]}]}",
                    returnType: typeof(TargetBase));

                result.Condition.Should().Be(!isRedactedType);
                result.HasConditionError.Should().Be(isRedactedType);
                AssertRedactionError(result, isRedactedType);
            }

            [Theory]
            [MemberData(nameof(ValuesReadFromOutsideTheItems))]
            public void ProbeExpressionEvaluator_TemplateOverItemsReadingAValueFromOutsideThem_ReportsItsRedaction(string value, bool isRedacted)
            {
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: $$"""{"any":[{"ref":"PublicListLocal"},{"eq":[{"getmember":["@it","TestValue"]},{{value}}]}]}""",
                    condition: null);

                result.Template.Should().Be("value=" + (isRedacted ? "{redacted}" : "True"));
                AssertRedactionError(result, isRedacted);
            }

            [Theory]
            [MemberData(nameof(ValuesReadFromOutsideTheItems))]
            public void ProbeExpressionEvaluator_ConditionOverItemsReadingAValueFromOutsideThem_ReportsItsRedaction(string value, bool isRedacted)
            {
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: null,
                    condition: $$"""{"all":[{"ref":"PublicListLocal"},{"eq":[{"getmember":["@it","TestValue"]},{{value}}]}]}""");

                result.Condition.Should().Be(!isRedacted);
                result.HasConditionError.Should().Be(isRedacted);
                AssertRedactionError(result, isRedacted);
            }

            [Theory]
            [MemberData(nameof(ValuesReadFromOutsideTheItems))]
            public void ProbeExpressionEvaluator_CaptureFilterReadingAValueFromOutsideTheItems_ReportsItsRedaction(string value, bool isRedacted)
            {
                // A capture filter's predicate runs as its own delegate, which reports through the budget it is passed.
                var result = EvaluateProbe(
                    captures:
                    [
                        new CaptureExpressionDefinition(
                            "captured",
                            ExpressionSegment($$"""{"filter":[{"ref":"PublicListLocal"},{"eq":[{"getmember":["@it","TestValue"]},{{value}}]}]}"""),
                            new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 10, MaxLength: 255, MaxFieldCount: 20))
                    ]);

                result.CaptureExpressionCount.Should().Be(1);
                if (isRedacted)
                {
                    result.CaptureExpressions[0].Value.Should().Be("{redacted}");
                }
                else
                {
                    ((IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value).Count.Should().Be(1);
                }

                AssertRedactionError(result, isRedacted);
            }

            // The guard of the value goes to the root block through nested predicates and dictionary items, and not can't
            // turn its redacted default into a result.
            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_NestedNegatedOrDictionaryPredicateReadingAValueFromOutsideTheItems_ReportsItsRedaction(
                [CombinatorialValues(
                    @"{""any"":[{""ref"":""PublicListLocal""},{""any"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""VALUE""]},""TestValue""]}]}]}]}",
                    @"{""any"":[{""ref"":""PublicListLocal""},{""not"":{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""VALUE""]},""TestValue""]},""x""]}}]}",
                    @"{""any"":[{""ref"":""PublicDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""VALUE""]},""TestValue""]}]}]}")]
                string template,
                bool isRedacted)
            {
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: template.Replace("VALUE", isRedacted ? "AsBase" : "AsBasePublic"),
                    condition: null);

                result.Template.Should().Be("value=" + (isRedacted ? "{redacted}" : "True"));
                AssertRedactionError(result, isRedacted);
            }

            [Fact]
            public void ProbeExpressionEvaluator_ValueReadThroughAGuardedMemberOfTheItem_IsCheckedOnEveryItem()
            {
                // @value[0] reads the guard variable that holds @value, not the item. The first item holds a redacted value
                // and doesn't match, and the second one does.
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: @"{""any"":[{""ref"":""BaseArrayDictionaryLocal""},{""eq"":[{""getmember"":[{""index"":[""@value"",0]},""TestValue""]},""PUBLIC_VALUE""]}]}",
                    condition: null);

                result.Template.Should().Be("value=True");
                result.Errors.Should().BeNullOrEmpty();
            }

            [Fact]
            public void ProbeExpressionEvaluator_ValueFromOutsideTheItemsOfAnEmptyCollection_IsNotReadOrReported()
            {
                // The check runs the first time an item reads the value, so a predicate that never runs reads nothing.
                CountingList<TargetBase> countedItems = [new RedactedTarget { TestValue = Secret, CustomKey = Secret }];
                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: @"{""any"":[{""filter"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""x""]}]},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""index"":[{""ref"":""CountedLocal""},0]},""TestValue""]}]}]}",
                    condition: null,
                    countedItems: countedItems);

                result.Template.Should().Be("value=False");
                result.Errors.Should().BeNullOrEmpty();
                countedItems.Reads.Should().Be(0);
            }

            // gt and len both guard the value: the first guard reads it and checks its runtime type, and the other one reads
            // the stored result. With a public value, all runs the predicate on every item, and only the first one reads
            // and checks the value read from outside the items. A redacted one makes all stop at the first item.
            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_GuardedValue_IsReadOncePerEvaluation(
                [CombinatorialValues(
                    @"{""gt"":[{""len"":{""getmember"":[{""index"":[{""ref"":""CountedLocal""},0]},""TestValue""]}},0]}",
                    @"{""all"":[{""ref"":""BaseListLocal""},{""ne"":[{""getmember"":[{""index"":[{""ref"":""CountedLocal""},0]},""TestValue""]},""x""]}]}")]
                string condition,
                bool isRedactedType)
            {
                TargetBase item = isRedactedType
                                      ? new RedactedTarget { TestValue = Secret, CustomKey = Secret }
                                      : new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue };
                CountingList<TargetBase> countedItems = [item];

                var result = Evaluate(
                    new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue },
                    template: null,
                    condition: condition,
                    countedItems: countedItems);

                result.Condition.Should().Be(!isRedactedType);
                AssertRedactionError(result, isRedactedType);
                countedItems.Reads.Should().Be(1);
            }

            // A capture filter's predicate reads a local or @return of the root block, so its delegate closes over the root
            // block either way.
            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[""@return"",""TestValue""]}]}]}", false)]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]}", false)]
            [InlineData(@"{""filter"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[""@return"",""TestValue""]}]}]}", true)]
            [InlineData(@"{""filter"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]}", true)]
            public void ProbeExpressionParser_GuardOfValueFromOutsideTheItems_IsDeclaredInRootBlock(string json, bool isCaptureExpression)
            {
                var lambda = isCaptureExpression
                                 ? CompileCapture(json, returnType: typeof(TargetBase))
                                 : Compile(json, returnType: typeof(TargetBase));

                var states = new GuardStateCounter(lambda.Body);
                states.Visit(lambda.Body);

                // The check of the value read from outside the items is stored once per evaluation, and the @it check is
                // reset on every item.
                states.Root.Should().Be(1);
                states.Nested.Should().Be(1);
            }

            // @value and @it are read from the loop, which no test double can observe, so these count the checks built.
            // HolderLocal.AsBase is read inside and outside a predicate, in either order.
            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseDictionaryLocal""},{""and"":[{""eq"":[{""getmember"":[""@value"",""TestValue""]},""x""]},{""eq"":[{""getmember"":[""@value"",""TestValue""]},""y""]}]}]}", 1)]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""and"":[{""eq"":[{""getmember"":[""@it"",""TestValue""]},""x""]},{""getmember"":[""@it"",""Enabled""]}]}]}", 1)]
            [InlineData(@"{""and"":[{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]},{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""x""]}]}", 2)]
            [InlineData(@"{""and"":[{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""x""]},{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]}]}", 2)]
            public void ProbeExpressionParser_RepeatedReadsOfGuardedValue_ShareOneRuntimeGuard(string json, int guardedValues)
            {
                CountRuntimeGuards(Compile(json)).Should().Be(guardedValues);
            }

            [Theory]
            [InlineData("metric")]
            [InlineData("decoration condition")]
            [InlineData("decoration value")]
            [InlineData("capture expression")]
            [InlineData("exception after the redaction")]
            public void ProbeExpressionEvaluator_RuntimeRedaction_IsReportedWhereEachProbePartReportsErrors(string part)
            {
                const string redactedValue = @"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}";
                DebuggerExpression? condition = null;
                DebuggerExpression? metric = null;
                KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>[] decorations = null;
                CaptureExpressionDefinition[] captures = null;
                switch (part)
                {
                    case "metric":
                        metric = new DebuggerExpression(string.Empty, @"{""len"":" + redactedValue + "}", null);
                        break;
                    case "decoration condition":
                        // The or is true either way, so only the redaction skips the decoration.
                        decorations = [Decoration(@"{""or"":[{""eq"":[" + redactedValue + @",""x""]},true]}", new DebuggerExpression(null, null, "decorated"))];
                        break;
                    case "decoration value":
                        decorations = [Decoration(@"{""isDefined"":{""ref"":""HolderLocal""}}", new DebuggerExpression(null, null, "value="), new DebuggerExpression(string.Empty, redactedValue, null))];
                        break;
                    case "capture expression":
                        captures = [new CaptureExpressionDefinition("captured", new DebuggerExpression(string.Empty, redactedValue, null), default)];
                        break;
                    case "exception after the redaction":
                        // The or reads the redacted value first, then the index throws.
                        condition = new DebuggerExpression(
                            string.Empty,
                            @"{""or"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""Enabled""]},{""eq"":[{""index"":[{""getmember"":[{""ref"":""HolderLocal""},""PublicNamesAsList""]},5]},""x""]}]}",
                            null);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(part), part, null);
                }

                var result = EvaluateProbe(condition, metric, decorations, captures);

                switch (part)
                {
                    case "metric":
                        result.Metric.Should().BeNull();
                        result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                        break;
                    case "decoration condition":
                        result.Decorations.Should().BeNullOrEmpty();
                        result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                        break;
                    case "decoration value":
                        result.Decorations.Should().ContainSingle();
                        result.Decorations[0].Value.Should().Be("value={redacted}");
                        result.Decorations[0].Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                        result.Errors.Should().BeNullOrEmpty();
                        break;
                    case "capture expression":
                        result.CaptureExpressionCount.Should().Be(1);
                        result.CaptureExpressions[0].Value.Should().Be("{redacted}");
                        result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                        break;
                    case "exception after the redaction":
                        result.Condition.Should().BeTrue();
                        result.HasConditionError.Should().BeTrue();
                        result.Errors.Should().HaveCount(2);
                        result.Errors.Should().ContainSingle(error => error.IsRedaction);
                        result.HasNonRedactionError.Should().BeTrue();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(part), part, null);
                }
            }

            [Fact]
            public void ProbeExpressionEvaluator_DecorationConditionWithRedactionAndCompileError_ReportsBoth()
            {
                // The and reads the redacted value first, and its other operand compares to a member that doesn't exist.
                var decoration = Decoration(
                    @"{""and"":[{""eq"":[{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]},""x""]},{""eq"":[""y"",{""getmember"":[{""ref"":""HolderLocal""},""Missing""]}]}]}",
                    LiteralSegment("decorated"));

                var result = EvaluateProbe(decorations: [decoration]);

                result.Decorations.Should().BeNullOrEmpty();
                result.Errors.Should().HaveCount(2);
                result.Errors.Should().ContainSingle(error => error.IsRedaction);
                result.HasNonRedactionError.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}")]
            [InlineData(@"{""len"":{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}}")]
            [InlineData(@"{""and"":[{""isDefined"":{""ref"":""HolderLocal""}},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""Enabled""]}]}")]
            public void ProbeExpressionEvaluator_CaptureExpressionReadingRedactedRuntimeType_CapturesRedactedPlaceholder(string json)
            {
                // Like a capture redacted at compile time, an operator over a redacted value can't capture a made-up
                // result, such as and() being false because its operand is redacted.
                var result = EvaluateProbe(captures: [new CaptureExpressionDefinition("captured", ExpressionSegment(json), default)]);

                result.CaptureExpressionCount.Should().Be(1);
                result.CaptureExpressions[0].Value.Should().Be("{redacted}");
                result.CaptureExpressions[0].Type.Should().Be(typeof(string));
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""PUBLIC_VALUE""]}]}", true)]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", false)]
            public void ProbeExpressionEvaluator_CaptureExpressionOverItemsOfRedactedRuntimeType_CapturesTheResultWithoutError(string json, bool expected)
            {
                var result = EvaluateProbe(captures: [new CaptureExpressionDefinition("captured", ExpressionSegment(json), default)]);

                result.CaptureExpressionCount.Should().Be(1);
                result.CaptureExpressions[0].Value.Should().Be(expected);
                result.Errors.Should().BeNullOrEmpty();
            }

            [Fact]
            public void ProbeExpressionEvaluator_TemplateWithTwoRuntimeCheckedSegments_CollapsesOnlyTheRedactedOne()
            {
                // Both segments read values whose runtime type is checked, and only the second one reads a redacted one.
                var result = EvaluateProbe(
                    templates:
                    [
                        LiteralSegment("public="),
                        ExpressionSegment(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBasePublic""]},""TestValue""]}"),
                        LiteralSegment(", secret="),
                        ExpressionSegment(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}")
                    ]);

                result.Template.Should().Be("public=PUBLIC_VALUE, secret={redacted}");
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                result.HasNonRedactionError.Should().BeFalse();
            }

            [Fact]
            public void ProbeExpressionEvaluator_DecorationWithTwoTags_CollapsesOnlyTheRedactedSegment()
            {
                // The second tag first dumps an object, which uses the cached string builder, then collapses its last
                // segment. The segments before it, and the first tag, keep their text.
                DebuggerExpression?[] first =
                [
                    LiteralSegment("public="),
                    ExpressionSegment(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBasePublic""]},""TestValue""]}")
                ];
                DebuggerExpression?[] second =
                [
                    LiteralSegment("object="),
                    ExpressionSegment(@"{""getmember"":[{""ref"":""HolderLocal""},""AsObject""]}"),
                    LiteralSegment(", secret="),
                    ExpressionSegment(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}")
                ];
                var decoration = Decoration(
                    @"{""isDefined"":{""ref"":""HolderLocal""}}",
                    new KeyValuePair<string, DebuggerExpression?[]>("first", first),
                    new KeyValuePair<string, DebuggerExpression?[]>("second", second));

                var result = EvaluateProbe(decorations: [decoration], asObject: new HashtableHolder());

                result.Decorations.Should().HaveCount(2);
                result.Decorations[0].TagName.Should().Be("first");
                result.Decorations[0].Value.Should().Be("public=PUBLIC_VALUE");
                result.Decorations[0].Errors.Should().BeNullOrEmpty();
                result.Decorations[1].TagName.Should().Be("second");
                result.Decorations[1].Value.Should().Be("object=dictionary={[hello, ]}, secret={redacted}");
                result.Decorations[1].Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
                result.Errors.Should().BeNullOrEmpty();
            }

            [Theory]
            [InlineData(ChainItemAtIndex, 2, "ab", false)]
            [InlineData(ChainItemAtIndex, 0, "{redacted}", true)]
            [InlineData(ChainItemAtIndex, 1, "{redacted}", true)]
            [InlineData(PairValueAtIndex, 0, PublicValue, false)]
            [InlineData(PairValueAtIndex, 3, "{redacted}", true)]
            [InlineData(PairValueAtIndex, 1, "{redacted}", true)]
            [InlineData(PairValueAtIndex, 2, "{redacted}", true)]
            public void ProbeExpressionEvaluator_ItemIndexedByGuardedItem_IsRedactedWhenEitherItemIs(string itemAtIndex, int first, string expected, bool isReported)
            {
                // The length of a ChainListLocal item's value is an index: item 0 gives 1, item 2 gives 2 and item 3 gives 0.
                // ChainListLocal[1] and BasePairListLocal[0] hold a redacted type. BasePairListLocal[2] has a sensitive key.
                var index = @"{""len"":{""getmember"":[{""index"":[{""ref"":""ChainListLocal""}," + first + @"]},""TestValue""]}}";
                var result = Evaluate(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, template: @"{""getmember"":[" + itemAtIndex.Replace("INDEX", index) + @",""TestValue""]}", condition: null);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, isReported);
            }

            [Theory]
            [InlineData(BaseItemAtIndex)]
            [InlineData(PairValueAtIndex)]
            public void ProbeExpressionParser_NestedGuardedItems_GrowLinearlyWithConstantNames(string itemAtIndex)
            {
                // Each item is read at an index computed from the previous item, so its guard derives from that item's.
                var item = itemAtIndex.Replace("INDEX", "0");
                List<int> sizes = [];
                List<string> names = [];
                for (var level = 0; level < 6; level++)
                {
                    item = itemAtIndex.Replace("INDEX", @"{""len"":{""getmember"":[" + item + @",""TestValue""]}}");
                    var counter = new NodeCounter();
                    counter.Visit(Compile(@"{""getmember"":[" + item + @",""TestValue""]}"));
                    sizes.Add(counter.Nodes);
                    names.Add(string.Join(",", counter.Names.OrderBy(name => name, StringComparer.Ordinal)));
                }

                sizes.Zip(sizes.Skip(1), (smaller, larger) => larger - smaller).Distinct().Should().ContainSingle();
                names.Distinct().Should().ContainSingle();
            }

            [Fact]
            public void ProbeExpressionParser_CaptureFilterOverGuardedItems_KeepsAConstantPredicate()
            {
                // The item guard's variables are declared by the predicate's block, so the predicate is compiled once
                // instead of closing over the outer block on every evaluation.
                AssertCaptureFilterPredicateIsConstant(CompileCapture(@"{""filter"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}"));
            }

            // Only a check of a predicate's block marks the skip that the evaluator logs. A redaction in the root block is
            // reported instead, and a value redacted at compile time runs no check. BaseListLocal's first item is redacted.
            [Theory]
            [InlineData(@"{""any"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", false, true)]
            [InlineData(@"{""all"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", false, true)]
            [InlineData(@"{""len"":{""filter"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}}", false, true)]
            [InlineData(@"{""any"":[{""ref"":""BaseDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""TestValue""]},""x""]}]}", false, true)]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""eq"":[{""getmember"":[""@it"",""CustomKey""]},""x""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""PublicListLocal""},{""isDefined"":""@it""}]}", false, false)]
            public void ProbeExpressionParser_OnlyACheckOfAPredicateItem_MarksASkippedItem(string json, bool isRuntimeRedaction, bool hasSkippedItem)
            {
                Redaction.Instance.ResetInstance();
                try
                {
                    ConfigureRedactedTypes();
                    var scopeMembers = CreateScopeMembers(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue });

                    EvaluateCompiledWithBudget(ProbeExpressionParser<string>.ParseExpression(json, scopeMembers), scopeMembers, out var budget);

                    budget.TakeRuntimeRedaction().Should().Be(isRuntimeRedaction);
                    budget.TakeSkippedItem().Should().Be(hasSkippedItem);
                }
                finally
                {
                    Redaction.Instance.ResetInstance();
                }
            }

            [Fact]
            public void ProbeExpressionEvaluator_ItemSkippedInAPredicate_IsLoggedOncePerProbe()
            {
                var log = CreateSkippedItemLog();
                var evaluator = _tests.CreateTemplateEvaluator(
                    template: @"{""any"":[{""ref"":""BaseListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},""TOP_SECRET_VALUE""]}]}",
                    condition: @"{""all"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}",
                    log.Object);

                for (var i = 0; i < 3; i++)
                {
                    var result = EvaluateWithRedactedTypes(evaluator);

                    result.Template.Should().Be("value=False");
                    result.Condition.Should().BeFalse();
                    result.Errors.Should().BeNullOrEmpty();
                }

                VerifySkippedItemLog(log, Times.Once());

                // The line names the probe only, never the item's value or type.
                log.Invocations.SelectMany(invocation => invocation.Arguments)
                   .OfType<string>()
                   .Should()
                   .NotContain(argument => argument.Contains(Secret) || argument.Contains(nameof(RedactedTarget)));
            }

            [Fact]
            public void ProbeExpressionEvaluator_ItemSkippedByACaptureFilter_IsLogged()
            {
                // A capture filter's predicate runs as its own delegate, which marks the budget it is passed.
                var log = CreateSkippedItemLog();
                var evaluator = _tests.CreateEvaluator(
                    templates: null,
                    condition: null,
                    metric: null,
                    spanDecorations: null,
                    captureExpressions:
                    [
                        new CaptureExpressionDefinition(
                            "captured",
                            ExpressionSegment(@"{""filter"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}"),
                            new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 10, MaxLength: 255, MaxFieldCount: 20))
                    ],
                    log: log.Object);

                var result = EvaluateWithRedactedTypes(evaluator);

                result.CaptureExpressionCount.Should().Be(1);
                ((IBoundedCaptureCollectionResult)result.CaptureExpressions[0].Value).Count.Should().Be(1);
                result.Errors.Should().BeNullOrEmpty();
                VerifySkippedItemLog(log, Times.Once());
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""PublicListLocal""},{""isDefined"":""@it""}]}")]
            [InlineData(@"{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}")]
            [InlineData(@"{""any"":[{""ref"":""PublicListLocal""},{""eq"":[{""getmember"":[""@it"",""TestValue""]},{""getmember"":[{""getmember"":[{""ref"":""HolderLocal""},""AsBase""]},""TestValue""]}]}]}")]
            [InlineData(@"{""any"":[{""ref"":""PiiListLocal""},{""eq"":[{""getmember"":[""@it"",""CustomKey""]},""x""]}]}")]
            public void ProbeExpressionEvaluator_WithoutASkippedItem_LogsNothing(string json)
            {
                var log = CreateSkippedItemLog();

                EvaluateWithRedactedTypes(_tests.CreateTemplateEvaluator(json, condition: null, log.Object));

                VerifySkippedItemLog(log, Times.Never());
            }

            [Fact]
            public void ProbeExpressionEvaluator_SkippedItemWhileInformationIsDisabled_IsLoggedOnceItIsEnabled()
            {
                var log = new Mock<IDatadogLogger>();
                var evaluator = _tests.CreateTemplateEvaluator(@"{""any"":[{""ref"":""BaseListLocal""},{""isDefined"":""@it""}]}", condition: null, log.Object);

                EvaluateWithRedactedTypes(evaluator);
                VerifySkippedItemLog(log, Times.Never());

                log.Setup(l => l.IsEnabled(It.IsAny<LogEventLevel>())).Returns(true);
                EvaluateWithRedactedTypes(evaluator);
                EvaluateWithRedactedTypes(evaluator);
                VerifySkippedItemLog(log, Times.Once());
            }

            private static KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]> Decoration(string when, params DebuggerExpression?[] value)
            {
                return Decoration(when, new KeyValuePair<string, DebuggerExpression?[]>("tag", value));
            }

            private static KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]> Decoration(string when, params KeyValuePair<string, DebuggerExpression?[]>[] tags)
            {
                return new KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>(
                    new DebuggerExpression(string.Empty, when, null),
                    tags);
            }

            private static DebuggerExpression LiteralSegment(string text)
            {
                return new DebuggerExpression(null, null, text);
            }

            private static DebuggerExpression ExpressionSegment(string json)
            {
                return new DebuggerExpression(string.Empty, json, null);
            }

            private static void ConfigureRedactedTypes()
            {
                Redaction.Instance.SetConfig(
                    [],
                    [],
                    [
                        typeof(RedactedTarget).FullName,
                        typeof(RedactedTarget[]).FullName,
                        typeof(List<RedactedListItem>).FullName,
                        typeof(SecretNames).FullName,
                        typeof(SecretException).FullName,
                        // The scope's @exception is an InvalidCastException, declared as Exception.
                        typeof(InvalidCastException).FullName
                    ]);
            }

            private static int CountRuntimeGuards(LambdaExpression lambda)
            {
                var counter = new RuntimeGuardCounter();
                counter.Visit(lambda.Body);
                return counter.Count;
            }

            private LambdaExpression CompileCapture(string json, Type returnType = null)
            {
                ConfigureRedactedTypes();
                var compiled = ProbeExpressionParser<object>.ParseCaptureExpression(
                    json,
                    CreateScopeMembers(new PublicTarget(), returnType: returnType),
                    new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 100, MaxLength: 255, MaxFieldCount: 20));
                compiled.Errors.Should().BeNullOrEmpty();
                return (LambdaExpression)compiled.ParsedExpression;
            }

            private LambdaExpression Compile(string json, bool configureRedactedTypes = true, Type returnType = null)
            {
                if (configureRedactedTypes)
                {
                    ConfigureRedactedTypes();
                }

                var compiled = ProbeExpressionParser<string>.ParseExpression(json, CreateScopeMembers(new PublicTarget(), returnType: returnType));
                compiled.Errors.Should().BeNullOrEmpty();
                return (LambdaExpression)compiled.ParsedExpression;
            }

            private ExpressionEvaluationResult EvaluateProbe(
                DebuggerExpression? condition = null,
                DebuggerExpression? metric = null,
                KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>[] decorations = null,
                CaptureExpressionDefinition[] captures = null,
                DebuggerExpression?[] templates = null,
                object asObject = null)
            {
                ConfigureRedactedTypes();
                var evaluator = _tests.CreateEvaluator(
                    templates: templates,
                    condition: condition,
                    metric: metric,
                    spanDecorations: decorations,
                    captureExpressions: captures);
                var scopeMembers = CreateScopeMembers(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue }, asObject: asObject);
                var result = evaluator.Evaluate(scopeMembers);
                if (captures is not null)
                {
                    evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);
                }

                return result;
            }

            private ExpressionEvaluationResult Evaluate(
                TargetBase target,
                string template,
                string condition,
                Exception exception = null,
                object asObject = null,
                bool configureRedactedTypes = true,
                Type returnType = null,
                object returnValue = null,
                CountingList<TargetBase> countedItems = null)
            {
                if (configureRedactedTypes)
                {
                    ConfigureRedactedTypes();
                }

                return _tests.CreateTemplateEvaluator(template, condition)
                             .Evaluate(CreateScopeMembers(target, exception, asObject, returnType, returnValue, countedItems));
            }

            // Evaluates the expressions, then the capture expressions, as the probe processor does.
            private ExpressionEvaluationResult EvaluateWithRedactedTypes(ProbeExpressionEvaluator evaluator)
            {
                Redaction.Instance.ResetInstance();
                try
                {
                    ConfigureRedactedTypes();
                    var scopeMembers = CreateScopeMembers(new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue });
                    var result = evaluator.Evaluate(scopeMembers);
                    evaluator.EvaluateCaptureExpressions(ref result, scopeMembers);
                    return result;
                }
                finally
                {
                    Redaction.Instance.ResetInstance();
                }
            }

            private MethodScopeMembers CreateScopeMembers(
                TargetBase target,
                Exception exception = null,
                object asObject = null,
                Type returnType = null,
                object returnValue = null,
                CountingList<TargetBase> countedItems = null)
            {
                var redacted = new RedactedTarget { TestValue = Secret, CustomKey = Secret, Enabled = true };
                var @public = new PublicTarget { TestValue = PublicValue, CustomKey = PublicValue };
                var holder = new TargetHolder
                {
                    Redacted = redacted,
                    Public = @public,
                    AsBase = redacted,
                    AsBasePublic = @public,
                    AsInterface = redacted,
                    AsInterfacePublic = @public,
                    NamesAsList = new SecretNames { Secret },
                    PublicNamesAsList = [PublicValue],
                    AsObject = asObject,
                    Sealed = new SealedTarget { TestValue = PublicValue, Inner = @public },
                    NameArray = [PublicValue],
                    BaseArray = new RedactedTarget[] { redacted },
                    BaseArrayWithRedactedItem = [redacted],
                    PublicBaseArray = [@public]
                };
                var scopeMembers = _tests.CreateScopeMembers();
                if (exception is not null)
                {
                    scopeMembers.Exception = exception;
                }

                scopeMembers.InvocationTarget = new ScopeMember("this", target.GetType(), target, ScopeMemberKind.This);
                scopeMembers.Return = new ScopeMember("@return", returnType ?? target.GetType(), returnValue ?? target, ScopeMemberKind.Return);
                scopeMembers.AddMember(new ScopeMember("PiiLocal", typeof(RedactedTarget), redacted, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PiiAsBaseLocal", typeof(TargetBase), redacted, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PiiListLocal", typeof(List<RedactedTarget>), new List<RedactedTarget> { redacted }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PiiDictionaryLocal", typeof(Dictionary<string, RedactedTarget>), new Dictionary<string, RedactedTarget> { { "first", redacted } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PiiKeyDictionaryLocal", typeof(Dictionary<RedactedTarget, string>), new Dictionary<RedactedTarget, string> { { redacted, "first" } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("RedactedListLocal", typeof(List<RedactedListItem>), new List<RedactedListItem> { new() }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PublicLocal", typeof(PublicTarget), @public, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PublicListLocal", typeof(List<PublicTarget>), new List<PublicTarget> { @public }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("PublicDictionaryLocal", typeof(Dictionary<string, PublicTarget>), new Dictionary<string, PublicTarget> { { "first", @public } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("HolderLocal", typeof(TargetHolder), holder, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("HolderDictionaryLocal", typeof(Dictionary<string, TargetHolder>), new Dictionary<string, TargetHolder> { { "first", holder } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("BaseListLocal", typeof(List<TargetBase>), new List<TargetBase> { redacted, @public }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("ChainListLocal", typeof(List<TargetBase>), new List<TargetBase> { new PublicTarget { TestValue = "x" }, redacted, new PublicTarget { TestValue = "ab" }, new PublicTarget { TestValue = string.Empty } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("BasePairListLocal", typeof(List<KeyValuePair<string, TargetBase>>), new List<KeyValuePair<string, TargetBase>> { new("first", redacted), new("second", @public), new("password", @public) }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("BaseDictionaryLocal", typeof(Dictionary<string, TargetBase>), new Dictionary<string, TargetBase> { { "first", redacted }, { "second", @public } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("BaseArrayDictionaryLocal", typeof(Dictionary<string, TargetBase[]>), new Dictionary<string, TargetBase[]> { { "first", [redacted] }, { "second", [@public] } }, ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("CountedLocal", typeof(Collection<TargetBase>), new Collection<TargetBase>(countedItems ?? []), ScopeMemberKind.Local));
                return scopeMembers;
            }

            private string RenderSnapshotMessage(ExpressionEvaluationResult result)
            {
                var snapshotCreator = new DebuggerSnapshotCreator(
                    isFullSnapshot: false,
                    Datadog.Trace.Debugger.Expressions.ProbeLocation.Method,
                    hasCondition: false,
                    tags: [],
                    limitInfo: new CaptureLimitInfo(MaxReferenceDepth: 3, MaxCollectionSize: 100, MaxLength: 255, MaxFieldCount: 20),
                    processTagsProvider: static () => null,
                    serviceNameProvider: static () => "test-service");
                snapshotCreator.SetEvaluationResult(ref result);

                var captureInfo = new CaptureInfo<object>(
                    methodMetadataIndex: 0,
                    methodState: MethodState.EntryEnd,
                    value: new object(),
                    method: typeof(RedactedTypeTests).GetMethod(nameof(RenderSnapshotMessage), BindingFlags.NonPublic | BindingFlags.Instance),
                    type: typeof(object),
                    invocationTargetType: typeof(object),
                    memberKind: ScopeMemberKind.This);

                return JObject.Parse(snapshotCreator.FinalizeMethodSnapshot("probe-id", 1, ref captureInfo))["message"]?.Value<string>();
            }

            private struct TargetPoint
            {
                public int X { get; set; }
            }

            private class TargetBase
            {
                public string TestValue { get; set; }

                public int Age { get; set; }

                public bool Enabled { get; set; }
            }

            private class RedactedTarget : TargetBase, ITarget
            {
                public string CustomKey { get; set; }
            }

            private class PublicTarget : TargetBase, ITarget
            {
                public string CustomKey { get; set; }
            }

            private class TargetHolder
            {
                public RedactedTarget Redacted { get; set; }

                public PublicTarget Public { get; set; }

                public TargetBase AsBase { get; set; }

                public TargetBase AsBasePublic { get; set; }

                public ITarget AsInterface { get; set; }

                public ITarget AsInterfacePublic { get; set; }

                public List<string> NamesAsList { get; set; }

                public List<string> PublicNamesAsList { get; set; }

                public object AsObject { get; set; }

                public SealedTarget Sealed { get; set; }

                public int Count { get; set; }

                public TargetPoint Point { get; set; }

                public string[] NameArray { get; set; }

                public TargetBase[] BaseArray { get; set; }

                public TargetBase[] BaseArrayWithRedactedItem { get; set; }

                public TargetBase[] PublicBaseArray { get; set; }
            }

            private sealed class SealedTarget
            {
                public string TestValue { get; set; }

                public TargetBase Inner { get; set; }
            }

            private class RedactedListItem
            {
            }

            private class SecretNames : List<string>
            {
            }

            private class SecretException(string message) : Exception(message)
            {
            }

            // Counts the runtime type checks that memoized guards run, which are the ones assigned to a check state variable:
            // a guard shared by nested operations is one check. Dumping a value runs the same check outside a guard, and
            // string, enum and object key guards run other checks.
            private sealed class RuntimeGuardCounter : ExpressionVisitor
            {
                private readonly HashSet<MethodCallExpression> _guards = [];
                private bool _inCheck;

                internal int Count => _guards.Count;

                protected override Expression VisitBinary(BinaryExpression node)
                {
                    if (node.NodeType != ExpressionType.Assign ||
                        node.Left is not ParameterExpression { Name: ProbeExpressionParserHelper.RedactionCheckStateVariableName })
                    {
                        return base.VisitBinary(node);
                    }

                    var wasInCheck = _inCheck;
                    _inCheck = true;
                    try
                    {
                        return base.VisitBinary(node);
                    }
                    finally
                    {
                        _inCheck = wasInCheck;
                    }
                }

                protected override Expression VisitMethodCall(MethodCallExpression node)
                {
                    if (_inCheck &&
                        node.Method.DeclaringType == typeof(Redaction) &&
                        node.Method.Name == nameof(Redaction.IsRedactedRuntimeValue))
                    {
                        _guards.Add(node);
                    }

                    return base.VisitMethodCall(node);
                }
            }

            // Counts the check states declared by the root block and by nested (predicate) blocks. Every memoized guard
            // declares one.
            private sealed class GuardStateCounter(Expression rootBlock) : ExpressionVisitor
            {
                internal int Root { get; private set; }

                internal int Nested { get; private set; }

                protected override Expression VisitBlock(BlockExpression node)
                {
                    var states = node.Variables.Count(variable => variable.Name == ProbeExpressionParserHelper.RedactionCheckStateVariableName);
                    if (ReferenceEquals(node, rootBlock))
                    {
                        Root += states;
                    }
                    else
                    {
                        Nested += states;
                    }

                    return base.VisitBlock(node);
                }
            }
        }

        // These tests change the process-wide redaction config, so they run in the RedactionTests
        // collection, which doesn't run in parallel with other tests.
        [Collection(nameof(RedactionTests))]
        public class RuntimeTypeRedactionTests : IDisposable
        {
            // The guard redacts the first operand before the index in the second one throws.
            private const string RedactionThenIndexFailureJson = @"{""or"":[{""eq"":[{""getmember"":[{""ref"":""DumpHolderLocal""},""value""]},null]},{""eq"":[{""index"":[{""ref"":""ListLocal""},100]},""x""]}]}";

            private readonly DebuggerExpressionLanguageTests _tests = new();

            public RuntimeTypeRedactionTests()
            {
                Redaction.Instance.ResetInstance();
            }

            public void Dispose()
            {
                Redaction.Instance.ResetInstance();
            }

            [Fact]
            public void ProbeExpressionEvaluator_TemplateDump_GetMemberIDictionaryField_RedactsConfiguredRuntimeType()
            {
                var holder = new DumpIDictionaryFieldHolder(new Hashtable { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } });

                var result = EvaluateWithRedactedType(typeof(Hashtable), holder, GetMemberHeaders);

                result.Template.Should().Be("value={redacted}");
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData(GetMemberHeaders, "value={redacted}", true)]
            [InlineData(DumpTarget, "value=headers={redacted}", false)]
            public void ProbeExpressionEvaluator_TemplateDump_IDictionaryField_RedactsConfiguredCustomRuntimeType(string json, string expected, bool isReported)
            {
                var customDictionary = new EnumeratorTrackingDictionary();

                var result = EvaluateWithRedactedType(typeof(EnumeratorTrackingDictionary), new DumpIDictionaryFieldHolder(customDictionary), json);

                customDictionary.GetEnumeratorCallCount.Should().Be(0);
                result.Template.Should().Be(expected);
                AssertRedactionError(result, isReported);
            }

            [Fact]
            public void ProbeExpressionEvaluator_TemplateDump_IListField_RedactsConfiguredRuntimeType()
            {
                // The field is declared IList, so only its runtime type shows that it holds a redacted List<string>.
                var holder = new DumpIListFieldHolder(new List<string> { "TOP_SECRET_VALUE" });

                var result = EvaluateWithRedactedType(typeof(List<string>), holder, DumpTarget);

                result.Template.Should().Be("value=items={redacted}");
                result.Errors.Should().BeNullOrEmpty();
            }

            [Fact]
            public void ProbeExpressionEvaluator_TemplateDump_IDictionaryField_RedactsConfiguredRuntimeType()
            {
                var holder = new DumpIDictionaryFieldHolder(new Hashtable { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } });

                var result = EvaluateWithRedactedType(typeof(Hashtable), holder, DumpTarget);

                result.Template.Should().Be("value=headers={redacted}");
                result.Errors.Should().BeNullOrEmpty();
            }

            // A getmember that reads a redacted value reports the redaction. A dump redacts inside the rendered value
            // and doesn't.
            [Theory]
            [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""value""]}", "{redacted}", true)]
            [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""items""]}", "{redacted}", true)]
            [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""other""]}", "_data=visible", false)]
            [InlineData(@"{""getmember"":[{""ref"":""DumpHolderLocal""},""error""]}", "{redacted}", true)]
            [InlineData(@"{""ref"":""DumpHolderLocal""}", "value={redacted}, items={redacted}, other=System.Object, error={redacted}", false)]
            public void ProbeExpressionEvaluator_TemplateDump_NonSealedField_RedactsConfiguredRuntimeType(string json, string expected, bool isReported)
            {
                // getmember and the field dump keep the declared type (object, IList<string>, Exception), so only
                // the runtime type shows that the value is a redacted type.
                var scopeMembers = _tests.CreateScopeMembers();
                scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpNonSealedFieldsHolder), new DumpNonSealedFieldsHolder(), ScopeMemberKind.Local));
                ConfigureRedactedTypes(typeof(RedactedRuntimeTypeValue).FullName, typeof(List<string>).FullName, typeof(InvalidOperationException).FullName);

                var result = EvaluateTemplate(scopeMembers, json);

                result.Template.Should().Be(expected);
                AssertRedactionError(result, isReported);
            }

            [Fact]
            public void ProbeExpressionEvaluator_ConditionReadingExceptionOfRedactedDeclaredType_IsRedactionError()
            {
                // @exception is declared as Exception, so it is redacted at compile time whatever its runtime type.
                ConfigureRedactedTypes(typeof(Exception).FullName);
                var evaluator = _tests.CreateEvaluator(
                    templates: null,
                    condition: new DebuggerExpression(string.Empty, @"{""instanceof"":[{""ref"":""@exception""},""System.InvalidCastException""]}", null),
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);

                var result = evaluator.Evaluate(_tests.CreateScopeMembers());

                result.Condition.Should().BeFalse();
                result.HasConditionError.Should().BeTrue();
                result.Errors.Should().ContainSingle().Which.IsRedaction.Should().BeTrue();
            }

            [Theory]
            [InlineData("value")]
            [InlineData("items")]
            public void ProbeExpressionEvaluator_TemplateDump_GetMemberNullNonSealedField_RendersNull(string memberName)
            {
                var scopeMembers = _tests.CreateScopeMembers();
                scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpNullNonSealedFieldsHolder), new DumpNullNonSealedFieldsHolder(null, null, null), ScopeMemberKind.Local));
                ConfigureRedactedTypes(typeof(RedactedRuntimeTypeValue).FullName, typeof(List<string>).FullName, typeof(InvalidOperationException).FullName);

                var result = EvaluateTemplate(scopeMembers, $@"{{""getmember"":[{{""ref"":""DumpHolderLocal""}},""{memberName}""]}}");

                result.Template.Should().Be("null");
                result.Errors.Should().BeNullOrEmpty();
            }

            [Fact]
            public void ProbeExpressionEvaluator_ExceptionAfterRedaction_ReportsAFixedMessage()
            {
                var result = EvaluateTemplate(CreateScopeMembersWithRedactedValue(), RedactionThenIndexFailureJson);

                // The exception text can include a value, so it must not reach the errors.
                result.Errors.Should().HaveCount(2);
                result.Errors.Should().ContainSingle(error => error.IsRedaction);
                result.Errors.Should().ContainSingle(error => !error.IsRedaction).Which.Message.Should().Be("The expression failed after a value it uses was redacted.");
            }

            [Fact]
            public void ProbeExpressionEvaluator_SpanDecorationExceptionAfterRedaction_ReportsAFixedMessage()
            {
                var scopeMembers = CreateScopeMembersWithRedactedValue();
                var evaluator = _tests.CreateEvaluator(
                    templates: null,
                    condition: null,
                    metric: null,
                    spanDecorations:
                    [
                        new KeyValuePair<DebuggerExpression?, KeyValuePair<string, DebuggerExpression?[]>[]>(
                            new DebuggerExpression(string.Empty, @"{""eq"":[1,1]}", null),
                            [new KeyValuePair<string, DebuggerExpression?[]>("tag", [new DebuggerExpression(string.Empty, RedactionThenIndexFailureJson, null)])])
                    ],
                    captureExpressions: null);

                var result = evaluator.Evaluate(scopeMembers);

                var errors = result.Decorations.Should().ContainSingle().Which.Errors;
                errors.Should().HaveCount(2);
                errors.Should().ContainSingle(error => error.IsRedaction);
                errors.Should().ContainSingle(error => !error.IsRedaction).Which.Message.Should().Be("The expression failed after a value it uses was redacted.");
            }

            private static void ConfigureRedactedTypes(params string[] redactedTypes)
            {
                Redaction.Instance.SetConfig([], [], [.. redactedTypes]);
            }

            private ExpressionEvaluationResult EvaluateWithRedactedType(Type redactedType, object target, string json)
            {
                ConfigureRedactedTypes(redactedType.FullName);
                return _tests.EvaluateTemplateOnTarget(target, json);
            }

            private ExpressionEvaluationResult EvaluateTemplate(MethodScopeMembers scopeMembers, string json)
            {
                var evaluator = _tests.CreateEvaluator(
                    templates: [new DebuggerExpression(string.Empty, json, null)],
                    condition: null,
                    metric: null,
                    spanDecorations: null,
                    captureExpressions: null);
                return evaluator.Evaluate(scopeMembers);
            }

            private MethodScopeMembers CreateScopeMembersWithRedactedValue()
            {
                var scopeMembers = _tests.CreateScopeMembers();
                scopeMembers.AddMember(new ScopeMember("DumpHolderLocal", typeof(DumpNonSealedFieldsHolder), new DumpNonSealedFieldsHolder(), ScopeMemberKind.Local));
                scopeMembers.AddMember(new ScopeMember("ListLocal", typeof(List<string>), new List<string> { "a" }, ScopeMemberKind.Local));
                ConfigureRedactedTypes(typeof(RedactedRuntimeTypeValue).FullName);
                return scopeMembers;
            }
        }

        [Collection(nameof(RedactionTests))]
        public class DictionaryKeyRedactionTests : IDisposable
        {
            private const string Secret = "TOP_SECRET_VALUE";
            private const string Redacted = "{redacted}";
            private const string IsRedactedStringKey = nameof(ProbeExpressionParser<object>.IsRedactedStringKey);
            private const string IsRedactedObjectKey = nameof(ProbeExpressionParser<object>.IsRedactedObjectKey);
            private const string IsRedactedEntryKey = nameof(ProbeExpressionParser<object>.IsRedactedEntryKey);

            private readonly DebuggerExpressionLanguageTests _tests = new();

            public DictionaryKeyRedactionTests()
            {
                Redaction.Instance.ResetInstance();
            }

            private enum CredentialKind
            {
                Public,
                Password,
                Login,

                // An alias named like a keyword: the value is redacted whichever name ToString yields.
                Token = Login
            }

            private enum PlainKind
            {
                First,
                Second
            }

            [Flags]
            private enum CredentialFlags
            {
                None = 0,
                Public = 1,
                Password = 2,
                Other = 4,
                Login = 8,
                Token = Login
            }

            private enum SingleKeywordKind
            {
                Public,
                Password
            }

            public static IEnumerable<object[]> RuntimeKeyRedactedOperations()
            {
                const string value = """{ "index": [ { "ref": "SafeDictionaryLocal" }, { "ref": "KeyLocal" } ] }""";
                const string nestedValue = """{ "index": [ { "ref": "NestedDictionaryLocal" }, { "ref": "KeyLocal" } ] }""";
                yield return [$$"""{ "eq": [ {{value}}, "TOP_SECRET_VALUE" ] }"""];
                yield return [$$"""{ "eq": [ {{value}}, {{value}} ] }"""];
                yield return [$$"""{ "startsWith": [ {{value}}, "TOP" ] }"""];
                yield return [$$"""{ "gt": [ { "len": {{value}} }, 10 ] }"""];
                yield return [$$"""{ "eq": [ { "substring": [ {{value}}, 0, 3 ] }, "TOP" ] }"""];
                yield return [$$"""{ "not": { "isEmpty": {{value}} } }"""];
                yield return [$$"""{ "eq": [ { "index": [ {{nestedValue}}, 0 ] }, "TOP_SECRET_VALUE" ] }"""];
                yield return [$$"""{ "any": [ {{nestedValue}}, { "eq": [ "@it", "TOP_SECRET_VALUE" ] } ] }"""];
                yield return [$$"""{ "gt": [ { "len": { "filter": [ {{nestedValue}}, { "eq": [ "@it", "TOP_SECRET_VALUE" ] } ] } }, 0 ] }"""];
                yield return [$$"""{ "and": [ { "isDefined": {{value}} }, { "eq": [ {{value}}, "TOP_SECRET_VALUE" ] } ] }"""];
            }

            public static IEnumerable<object[]> RedactedDictionaryValueHoles()
            {
                const string entries = """{ "filter": [ { "ref": "NestedDictionaryLocal" }, { "eq": [ "@key", "__KEY__" ] } ] }""";
                yield return [$$"""{ "any": [ {{entries}}, { "eq": [ { "index": [ "@value", 0 ] }, "TOP_SECRET_VALUE" ] } ] }"""];
                yield return [$$"""{ "any": [ {{entries}}, { "startsWith": [ { "index": [ "@value", 0 ] }, "TOP" ] } ] }"""];
                yield return [$$"""{ "any": [ {{entries}}, { "any": [ "@value", { "eq": [ "@it", "TOP_SECRET_VALUE" ] } ] } ] }"""];
                yield return [$$"""{ "any": [ {{entries}}, { "any": [ "@value", { "startsWith": [ "@it", "TOP" ] } ] } ] }"""];
                yield return [$$"""{ "any": [ {{entries}}, { "not": { "all": [ "@value", { "ne": [ "@it", "TOP_SECRET_VALUE" ] } ] } } ] }"""];
                yield return [$$"""{ "gt": [ { "len": { "filter": [ {{entries}}, { "eq": [ { "index": [ "@value", 0 ] }, "TOP_SECRET_VALUE" ] } ] } }, 0 ] }"""];
                yield return [$$"""{ "gt": [ { "len": { "filter": [ {{entries}}, { "any": [ "@value", { "eq": [ "@it", "TOP_SECRET_VALUE" ] } ] } ] } }, 0 ] }"""];

                // Bool values, which a predicate can return as they are.
                const string boolEntries = """{ "filter": [ { "ref": "BoolDictionaryLocal" }, { "eq": [ "@key", "__KEY__" ] } ] }""";
                const string boolListEntries = """{ "filter": [ { "ref": "BoolListDictionaryLocal" }, { "eq": [ "@key", "__KEY__" ] } ] }""";
                yield return [$$"""{ "any": [ {{boolEntries}}, "@value" ] }"""];
                yield return [$$"""{ "any": [ {{boolEntries}}, { "eq": [ "@value", true ] } ] }"""];
                yield return [$$"""{ "any": [ {{boolListEntries}}, { "index": [ "@value", 0 ] } ] }"""];
            }

            public static IEnumerable<object[]> KeysWithoutRuntimeCheck()
            {
                yield return Keyed(1L);
                yield return Keyed((byte)5);
                yield return Keyed(2.5d);
                yield return Keyed(3.5m);
                yield return Keyed(true);
                yield return Keyed('p');
                yield return Keyed(new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"));
                yield return Keyed(new DateTime(2020, 1, 1));
                yield return Keyed(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
                yield return Keyed(TimeSpan.FromSeconds(1));
                yield return Keyed(new Version(1, 2));
                yield return Keyed<int?>(1);
                yield return Keyed(PlainKind.Second);
                yield return Keyed<PlainKind?>(PlainKind.Second);
                yield return Keyed(new OpaqueKey { Id = 1 });

                // Unsafe to ToString, so it is redacted only by its type: its ToString, which throws, isn't called.
                yield return Keyed(new ThrowsOnToStringKey());

                // No string, enum or type safe to ToString derives from it, so no value of it can be matched by name.
                yield return Keyed(new CustomKey { Id = 1 });
            }

            public static IEnumerable<object[]> EnumKeys()
            {
                yield return EnumKeyed(CredentialKind.Public, "hello");
                yield return EnumKeyed(CredentialKind.Password, Redacted);
                yield return EnumKeyed(CredentialKind.Login, Redacted);
                yield return EnumKeyed((CredentialKind)42, "undefined");
                yield return EnumKeyed((CredentialKind)(-1), "negative");
                yield return EnumKeyed<CredentialKind?>(CredentialKind.Public, "hello");
                yield return EnumKeyed<CredentialKind?>(CredentialKind.Password, Redacted);
                yield return EnumKeyed(CredentialFlags.Public, "hello");
                yield return EnumKeyed(CredentialFlags.Password, Redacted);
                yield return EnumKeyed(CredentialFlags.Login, Redacted);

                // The name of a combination ("Password, Other") is never a keyword.
                yield return EnumKeyed(CredentialFlags.Public | CredentialFlags.Other, "combination");
                yield return EnumKeyed(CredentialFlags.Password | CredentialFlags.Other, "combination");
                yield return EnumKeyed((CredentialFlags)16, "undefined");
                yield return EnumKeyed((CredentialFlags)(-1), "negative");
                yield return EnumKeyed<CredentialFlags?>(CredentialFlags.Public, "hello");
                yield return EnumKeyed<CredentialFlags?>(CredentialFlags.Password, Redacted);
            }

            public static IEnumerable<object[]> ObjectKeys()
            {
                yield return ["password", Redacted];
                yield return ["public", "hello"];
                yield return [CredentialKind.Password, Redacted];
                yield return [new StringBuilder("password"), Redacted];

                // With only the default keywords, a number is never matched by name. A key unsafe to ToString is
                // redacted only by its type.
                yield return [42, "found"];
                yield return [new ThrowsOnToStringKey(), "found"];

                // A key of a redacted runtime type isn't matched by the key check: the key's own guard redacts the lookup.
                yield return [new SecureString(), Redacted];
            }

            // Keys that the added keyword "42" matches by name, including an unnamed enum value.
            public static IEnumerable<object[]> KeysPrintingAnAddedKeyword()
            {
                yield return Keyed(42);
                yield return Keyed<object>(42);
                yield return Keyed((CredentialKind)42);
                yield return Keyed((PlainKind)42);
                yield return Keyed<IComparable<int>>(42);
            }

            // Keys named like the keyword by the invariant culture or by the current one. The last value is the key as
            // the dump prints it, in the current culture.
            public static IEnumerable<object[]> KeysNamedLikeAKeyword()
            {
                var commaDecimal = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                commaDecimal.NumberFormat.NumberDecimalSeparator = ",";
                var dayFirst = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                dayFirst.DateTimeFormat.ShortDatePattern = "dd/MM/yyyy";

                yield return [commaDecimal, "1.5", .. Keyed(1.5m), "1,5"];
                yield return [commaDecimal, "1.5", .. Keyed(1.5d), "1,5"];
                yield return [dayFirst, "31/12/2020 00:00:00", .. Keyed(new DateTime(2020, 12, 31)), "31/12/2020 00:00:00"];
            }

            public static IEnumerable<object[]> DateKeys()
            {
                yield return [.. Keyed(new DateTime(1800, 1, 1)), "01/01/1800 00:00:00"];
                yield return [.. Keyed(new DateTimeOffset(1800, 1, 1, 0, 0, 0, TimeSpan.Zero)), "01/01/1800 00:00:00 +00:00"];
            }

            public static IEnumerable<object[]> IteratedDictionaries()
            {
                yield return [new Dictionary<string, string> { { "password", Secret } }, true, IsRedactedStringKey];
                yield return [new Dictionary<string, string> { { "public", Secret } }, false, IsRedactedStringKey];
                yield return [new Hashtable { { "password", Secret } }, true, IsRedactedEntryKey];
                yield return [new Hashtable { { new SecureString(), Secret } }, true, IsRedactedEntryKey];
                yield return [new Dictionary<object, string> { { CredentialKind.Password, Secret } }, true, IsRedactedEntryKey];
                yield return [new Dictionary<object, string> { { new SecureString(), Secret } }, true, IsRedactedEntryKey];
                yield return [new Dictionary<object, string> { { 42, Secret } }, false, IsRedactedEntryKey];

                // With no redacted types configured, these key types can't hold a redacted runtime type, so they are checked
                // only by name.
                yield return [new Dictionary<StringBuilder, string> { { new StringBuilder("password"), Secret } }, true, IsRedactedObjectKey];
                yield return [new Dictionary<Enum, string> { { CredentialKind.Password, Secret } }, true, IsRedactedObjectKey];

                yield return [new Dictionary<CredentialKind, string> { { CredentialKind.Login, Secret } }, true, null];
                yield return [new Dictionary<SingleKeywordKind, string> { { SingleKeywordKind.Password, Secret } }, true, null];
                yield return [new Dictionary<SingleKeywordKind, string> { { SingleKeywordKind.Public, Secret } }, false, null];
                yield return [new Dictionary<CredentialKind, string> { { CredentialKind.Public, Secret } }, false, null];
                yield return [new Dictionary<CredentialKind?, string> { { CredentialKind.Password, Secret } }, true, null];
                yield return [new Dictionary<CredentialFlags, string> { { CredentialFlags.Password, Secret } }, true, null];
                yield return [new Dictionary<CredentialFlags, string> { { CredentialFlags.Password | CredentialFlags.Other, Secret } }, false, null];
                yield return [new Dictionary<int, string> { { 1, Secret } }, false, null];
            }

            // Unlike an index key, an iterated key has no guard of its own, so its runtime type redacts the entry's value.
            // In a predicate the entry doesn't match and isn't reported. Read outside a predicate, it is.
            public static IEnumerable<object[]> EntryReadsUnderKeyOfRedactedRuntimeType()
            {
                const string any = @"{""any"":[{""ref"":""EntryKeyDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}";
                const string filter = @"{""len"":{""filter"":[{""ref"":""EntryKeyDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}}";
                const string value = @"{""eq"":[{""getmember"":[{""index"":[{""filter"":[{""ref"":""EntryKeyDictionaryLocal""},{""isDefined"":""@it""}]},0]},""Value""]},""TOP_SECRET_VALUE""]}";
                foreach (var isHashtable in new[] { true, false })
                {
                    yield return [isHashtable, any, false, "True"];
                    yield return [isHashtable, filter, false, "1"];
                    yield return [isHashtable, value, false, "True"];
                    yield return [isHashtable, any, true, "False"];
                    yield return [isHashtable, filter, true, "0"];
                    yield return [isHashtable, value, true, Redacted];
                }
            }

            public void Dispose()
            {
                Redaction.Instance.ResetInstance();
            }

            [Theory]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]}", "password", Redacted)]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[{""ref"":""KeyLocal""},1,9]}]}", "xpasswordx", Redacted)]
            [InlineData(@"{""index"":[{""ref"":""HashtableLocal""},{""ref"":""KeyLocal""}]}", "password", Redacted)]
            [InlineData(@"{""len"":{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]}}", "password", Redacted)]
            [InlineData(@"{""index"":[{""index"":[{""ref"":""NestedDictionaryLocal""},{""ref"":""KeyLocal""}]},0]}", "password", Redacted)]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]}", "public", "hello")]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[{""ref"":""KeyLocal""},1,7]}]}", "xpublicx", "hello")]
            [InlineData(@"{""len"":{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]}}", "public", "5")]
            [InlineData(@"{""index"":[{""index"":[{""ref"":""NestedDictionaryLocal""},{""ref"":""KeyLocal""}]},0]}", "public", "hello")]
            public void ProbeExpressionEvaluator_RuntimeStringKey_RedactsSensitiveKeysThroughOneStringKeyCheck(string json, string key, string expected)
            {
                var isRedacted = expected == Redacted;
                var scopeMembers = CreateScopeMembers(key);
                var evaluator = _tests.CreateTemplateEvaluator(json, condition: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, isRedacted);
                var counter = KeyCheckCounter.Count(evaluator.CompiledTemplates[1].ParsedExpression);
                counter.CallsTo(IsRedactedStringKey).Should().Be(1);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(0);

                var capture = ProbeExpressionParser<object>.ParseExpression(json, scopeMembers);
                var (captured, captureRedacted) = EvaluateCompiledWithRedaction(capture, scopeMembers);
                captured.ToString().Should().Be(expected);
                captureRedacted.Should().Be(isRedacted);
                capture.Errors.Should().BeNullOrEmpty();
            }

            [Fact]
            public void ProbeExpressionEvaluator_UniqueRuntimeKeys_GrowTheDataKeyCacheAndNotTheIdentifierCache()
            {
                var evaluator = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]}", condition: null);
                evaluator.Evaluate(CreateScopeMembers("warm-up"));
                var keywords = Redaction.Instance.CachedKeywordsCount;
                var dataKeys = Redaction.Instance.CachedDataKeysCount;

                for (var i = 0; i < 10; i++)
                {
                    evaluator.Evaluate(CreateScopeMembers($"unique-key-{i}"));
                }

                Redaction.Instance.CachedKeywordsCount.Should().Be(keywords);
                Redaction.Instance.CachedDataKeysCount.Should().Be(dataKeys + 10);
            }

            [Theory]
            [MemberData(nameof(RuntimeKeyRedactedOperations))]
            public void ProbeExpressionParser_RuntimeKey_RedactsDerivedOperations(string json)
            {
                var compiled = ProbeExpressionParser<bool>.ParseExpression(json, CreateScopeMembers("public", publicValue: Secret));

                EvaluateCompiledWithRedaction(compiled, CreateScopeMembers("public", publicValue: Secret)).Should().Be((true, false));
                EvaluateCompiledWithRedaction(compiled, CreateScopeMembers("password", publicValue: Secret)).Should().Be((false, true));
                EvaluateCompiledWithRedaction(compiled, CreateScopeMembers("public", publicValue: Secret)).Should().Be((true, false));
                compiled.Errors.Should().BeNullOrEmpty();

                var result = _tests.CreateTemplateEvaluator(template: null, condition: json).Evaluate(CreateScopeMembers("password", publicValue: Secret));
                result.Condition.Should().BeFalse();
                result.HasConditionError.Should().BeTrue();
                AssertRedactionError(result, isReported: true);
            }

            [Theory]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},""public""]}", "hello")]
            [InlineData(@"{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""xpublicx"",1,7]}]}", "hello")]
            [InlineData(@"{""index"":[{""ref"":""CollectionLocal""},{""ref"":""IndexLocal""}]}", "1st Item")]
            [InlineData(@"{""index"":[{""ref"":""IntKeyDictionaryLocal""},{""ref"":""IndexLocal""}]}", "one")]
            public void ProbeExpressionParser_ConstantKeyListIndexAndNumericKey_AddNoKeyCheck(string json, string expected)
            {
                var scopeMembers = CreateScopeMembers("password");

                var compiled = ProbeExpressionParser<string>.ParseExpression(json, scopeMembers);

                EvaluateCompiledWithRedaction(compiled, scopeMembers).Should().Be((expected, false));
                compiled.Errors.Should().BeNullOrEmpty();
                AssertNoKeyCheck(compiled.ParsedExpression);
            }

            [Theory]
            [MemberData(nameof(KeysWithoutRuntimeCheck))]
            public void ProbeExpressionParser_KeyTypeThatCannotBeAKeyword_AddsNoKeyCheck(object dictionary, object keyHolder)
            {
                // As in production, SetConfig runs, here with no identifiers, so only the default keywords apply.
                Redaction.Instance.SetConfig([], [], []);
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "KeyedDictionaryLocal", dictionary);
                AddLocal(scopeMembers, "KeyHolderLocal", keyHolder);

                var compiled = ProbeExpressionParser<string>.ParseExpression(@"{""index"":[{""ref"":""KeyedDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", scopeMembers);

                EvaluateCompiledWithRedaction(compiled, scopeMembers).Should().Be(("found", false));
                compiled.Errors.Should().BeNullOrEmpty();
                AssertNoKeyCheck(compiled.ParsedExpression);
            }

            [Theory]
            [InlineData(@"{""index"":[{""ref"":""IntKeyDictionaryLocal""},{""len"":""a""}]}", true, Redacted)]
            [InlineData(@"{""index"":[{""ref"":""IntKeyDictionaryLocal""},{""len"":""a""}]}", false, "one")]
            [InlineData(@"{""any"":[{""ref"":""IntKeyDictionaryLocal""},{""eq"":[""@value"",""one""]}]}", true, Redacted)]
            [InlineData(@"{""any"":[{""ref"":""IntKeyDictionaryLocal""},{""eq"":[""@value"",""one""]}]}", false, "True")]

            // An entry read from a list is reported once, whichever member is read.
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""IntKeyPairListLocal""},0]},""Key""]}", true, Redacted)]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""IntKeyPairListLocal""},0]},""Key""]}", false, "1")]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""IntKeyPairListLocal""},0]},""Value""]}", true, Redacted)]
            [InlineData(@"{""getmember"":[{""index"":[{""ref"":""IntKeyPairListLocal""},0]},""Value""]}", false, "one")]
            public void ProbeExpressionEvaluator_RedactedKeyType_RedactsIndexAndIteratorValues(string json, bool isRedactedType, string expected)
            {
                if (isRedactedType)
                {
                    Redaction.Instance.SetConfig([], [], [typeof(int).FullName]);
                }

                var result = _tests.CreateTemplateEvaluator(json, condition: null).Evaluate(CreateScopeMembers());

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, isRedactedType);
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""IntKeyDictionaryLocal""},{""eq"":[""@value"",""one""]}]}", "@it.Key")]
            [InlineData(@"{""getmember"":[{""ref"":""IntKeyPairLocal""},""Value""]}", "IntKeyPairLocal.Key")]
            public void ProbeExpressionEvaluator_ValueUnderRedactedKeyType_ReportsTheEntryKey(string json, string redactedExpression)
            {
                Redaction.Instance.SetConfig([], [], [typeof(int).FullName]);

                var result = _tests.CreateTemplateEvaluator(json, condition: null).Evaluate(CreateScopeMembers());

                result.Errors.Should().ContainSingle().Which.Expression.Should().Be(redactedExpression);
            }

            // Decided at compile time, with only the default keywords: the key is compared with the members named
            // like a keyword, without a runtime call.
            [Theory]
            [MemberData(nameof(EnumKeys))]
            public void ProbeExpressionEvaluator_EnumKey_IsComparedWithSensitiveMembersWithoutRuntimeCall(object dictionary, object keyHolder, string expected)
            {
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "EnumKeyDictionaryLocal", dictionary);
                AddLocal(scopeMembers, "KeyHolderLocal", keyHolder);
                var evaluator = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""EnumKeyDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, expected == Redacted);
                var counter = KeyCheckCounter.Count(evaluator.CompiledTemplates[1].ParsedExpression);
                counter.CallsTo(IsRedactedStringKey).Should().Be(0);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(0);
            }

            [Theory]
            [MemberData(nameof(ObjectKeys))]
            public void ProbeExpressionEvaluator_ObjectKey_IsCheckedByNameAtRuntime(object key, string expected)
            {
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "ObjectKeyDictionaryLocal", new Dictionary<object, string> { { key, expected == Redacted ? Secret : expected } });
                AddLocal(scopeMembers, "KeyHolderLocal", new KeyHolder<object> { Key = key });
                var evaluator = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""ObjectKeyDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null);

                var result = evaluator.Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, expected == Redacted);
                var counter = KeyCheckCounter.Count(evaluator.CompiledTemplates[1].ParsedExpression);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(1);
                counter.CallsTo(IsRedactedStringKey).Should().Be(0);
            }

            [Theory]
            [MemberData(nameof(KeysPrintingAnAddedKeyword))]
            public void ProbeExpressionEvaluator_KeyPrintingAnAddedKeyword_RedactsIteratedAndIndexedValues(object dictionary, object keyHolder)
            {
                Redaction.Instance.SetConfig(["42"], [], []);
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "KeyedDictionaryLocal", dictionary);
                AddLocal(scopeMembers, "KeyHolderLocal", keyHolder);

                var iterated = _tests.CreateTemplateEvaluator(@"{""any"":[{""ref"":""KeyedDictionaryLocal""},{""eq"":[""@value"",""found""]}]}", condition: null).Evaluate(scopeMembers);
                var indexed = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""KeyedDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null).Evaluate(scopeMembers);

                iterated.Template.Should().Be("value=False");
                indexed.Template.Should().Be("value=" + Redacted);
                AssertRedactionError(indexed, isReported: true);
            }

            // A configured keyword adds a name check to an enum key's member compare, which still redacts an alias
            // named like a keyword (Token), and the key of an entry read from a list is still read once.
            [Fact]
            public void ProbeExpressionEvaluator_EnumKeyWithAConfiguredKeyword_KeepsTheMemberCompareAndReadsTheKeyOnce()
            {
                Redaction.Instance.SetConfig(["42"], [], []);
                CountingList<KeyValuePair<CredentialKind, string>> entries = [new(CredentialKind.Login, Secret)];
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "CountedEntriesLocal", new Collection<KeyValuePair<CredentialKind, string>>(entries));

                var result = _tests.CreateTemplateEvaluator(@"{""getmember"":[{""index"":[{""ref"":""CountedEntriesLocal""},0]},""Value""]}", condition: null).Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + Redacted);
                entries.Reads.Should().Be(1);
            }

            [Theory]
            [MemberData(nameof(DateKeys))]
            public void ProbeExpressionEvaluator_DateKeyTheCurrentCalendarCantPrint_IsMatchedByItsInvariantName(object dictionary, object keyHolder, string keyword)
            {
                Redaction.Instance.SetConfig([keyword], [], []);
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "KeyedDictionaryLocal", dictionary);
                AddLocal(scopeMembers, "KeyHolderLocal", keyHolder);
                var evaluator = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""KeyedDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null);

                var result = EvaluateInCulture(new FormatFailingCulture(typeof(DateTimeFormatInfo)), evaluator, scopeMembers);

                result.Template.Should().Be("value=" + Redacted);
            }

            [Fact]
            public void ProbeExpressionEvaluator_NumberKeyTheCurrentCultureCantFormat_ReadsNoValue()
            {
                Redaction.Instance.SetConfig(["unrelated"], [], []);
                var scopeMembers = CreateScopeMembers();
                var keyed = Keyed(1.5d);
                AddLocal(scopeMembers, "KeyedDictionaryLocal", keyed[0]);
                AddLocal(scopeMembers, "KeyHolderLocal", keyed[1]);
                var evaluator = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""KeyedDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null);

                var result = EvaluateInCulture(new FormatFailingCulture(typeof(NumberFormatInfo)), evaluator, scopeMembers);

                result.Template.Should().NotContain("found");
            }

            [Theory]
            [MemberData(nameof(KeysNamedLikeAKeyword))]
            public void ProbeExpressionEvaluator_KeyNamedLikeAKeywordInEitherCulture_IsRedactedInLookupsAndDumps(CultureInfo culture, string keyword, object dictionary, object keyHolder, string printedKey)
            {
                Redaction.Instance.SetConfig([keyword], [], []);
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "KeyedDictionaryLocal", dictionary);
                AddLocal(scopeMembers, "KeyHolderLocal", keyHolder);
                var indexed = _tests.CreateTemplateEvaluator(@"{""index"":[{""ref"":""KeyedDictionaryLocal""},{""getmember"":[{""ref"":""KeyHolderLocal""},""Key""]}]}", condition: null);
                var dumped = _tests.CreateTemplateEvaluator(@"{""ref"":""KeyedDictionaryLocal""}", condition: null);

                EvaluateInCulture(culture, indexed, scopeMembers).Template.Should().Be("value=" + Redacted);
                EvaluateInCulture(culture, dumped, scopeMembers).Template.Should().Be("value={[" + printedKey + ", " + Redacted + "]}");
            }

            // The key check doesn't change the lookup: a null key still fails it, and a missing key still reads nothing.
            [Theory]
            [InlineData("SafeDictionaryLocal", @"{""ref"":""NullKeyLocal""}", true)]
            [InlineData("KindDictionaryLocal", @"{""ref"":""NullKindLocal""}", true)]
            [InlineData("ObjectDictionaryLocal", @"{""getmember"":[{""ref"":""NullKeyHolderLocal""},""Key""]}", true)]
            [InlineData("SafeDictionaryLocal", @"{""ref"":""MissingKeyLocal""}", false)]
            [InlineData("KindDictionaryLocal", @"{""ref"":""MissingKindLocal""}", false)]
            [InlineData("ObjectDictionaryLocal", @"{""getmember"":[{""ref"":""MissingKeyHolderLocal""},""Key""]}", false)]
            public void ProbeExpressionEvaluator_NullOrMissingRuntimeKey_LooksUpAsWithoutTheKeyCheck(string dictionary, string keyJson, bool isNullKey)
            {
                var json = $$"""{"index":[{"ref":"{{dictionary}}"},{{keyJson}}]}""";

                var result = _tests.CreateTemplateEvaluator(json, condition: null).Evaluate(CreateScopeMembers());

                result.Template.Should().Be("value=");
                if (isNullKey)
                {
                    result.Errors.Should().ContainSingle().Which.Message.Should().Be(new ArgumentNullException("key").Message);
                }
                else
                {
                    result.Errors.Should().BeNullOrEmpty();
                }
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_RuntimeKeyUsedByNestedOperations_IsReadOnce(bool isSensitive)
            {
                CountingList<string> countedKeys = [isSensitive ? "password" : "public"];

                var result = _tests.CreateTemplateEvaluator(
                                         template: null,
                                         condition: @"{""gt"":[{""len"":{""index"":[{""ref"":""SafeDictionaryLocal""},{""index"":[{""ref"":""CountedKeysLocal""},0]}]}},0]}")
                                    .Evaluate(CreateScopeMembers(countedKeys: countedKeys));

                result.Condition.Should().Be(!isSensitive);
                AssertRedactionError(result, isSensitive);
                countedKeys.Reads.Should().Be(1);
            }

            [Fact]
            public void ProbeExpressionParser_KeysComputedFromPreviousLookups_GrowLinearly()
            {
                // Each key is an operation over the previous lookup, so it carries that lookup's checks into its own.
                var key = @"{""ref"":""KeyLocal""}";
                List<int> sizes = [];
                for (var level = 0; level < 6; level++)
                {
                    key = @"{""substring"":[{""index"":[{""ref"":""SafeDictionaryLocal""}," + key + @"]},0,1]}";
                    var compiled = ProbeExpressionParser<string>.ParseExpression(@"{""index"":[{""ref"":""SafeDictionaryLocal""}," + key + "]}", CreateScopeMembers());
                    compiled.Errors.Should().BeNullOrEmpty();
                    var counter = new NodeCounter();
                    counter.Visit(compiled.ParsedExpression);
                    sizes.Add(counter.Nodes);
                }

                sizes.Zip(sizes.Skip(1), (smaller, larger) => larger - smaller).Distinct().Should().ContainSingle();
            }

            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_RuntimeKeyFromOutsideThePredicateItems_IsReadOncePerEvaluation(bool isSensitive)
            {
                CountingList<string> countedKeys = [isSensitive ? "password" : "public"];
                var scopeMembers = CreateScopeMembers(countedKeys: countedKeys);
                AddLocal(
                    scopeMembers,
                    "DictionariesLocal",
                    new List<Dictionary<string, string>>
                    {
                        new() { { "password", Secret }, { "public", "a" } },
                        new() { { "password", Secret }, { "public", "b" } }
                    });

                // With a public key, all runs the predicate on every item, and only the first one reads and checks the key.
                // A sensitive one makes all stop at the first item.
                var result = _tests.CreateTemplateEvaluator(
                                         template: null,
                                         condition: @"{""all"":[{""ref"":""DictionariesLocal""},{""ne"":[{""index"":[""@it"",{""index"":[{""ref"":""CountedKeysLocal""},0]}]},""x""]}]}")
                                    .Evaluate(scopeMembers);

                result.Condition.Should().Be(!isSensitive);
                result.HasConditionError.Should().Be(isSensitive);
                AssertRedactionError(result, isSensitive);
                countedKeys.Reads.Should().Be(1);
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""MapLocal""},{""startsWith"":[""TOP_SECRET_VALUE"",{""index"":[{""ref"":""PrefixDictionaryLocal""},{""ref"":""KeyLocal""}]}]}]}", true)]
            [InlineData(@"{""any"":[{""ref"":""DictionaryListLocal""},{""eq"":[{""index"":[""@it"",{""ref"":""KeyLocal""}]},""TOP_SECRET_VALUE""]}]}", true)]
            [InlineData(@"{""any"":[{""ref"":""MapLocal""},{""startsWith"":[""nomatch_suffix"",{""index"":[{""ref"":""PrefixDictionaryLocal""},{""ref"":""PublicKeyLocal""}]}]}]}", false)]
            [InlineData(@"{""any"":[{""ref"":""DictionaryListLocal""},{""eq"":[{""index"":[""@it"",{""ref"":""PublicKeyLocal""}]},""x""]}]}", false)]
            public void ProbeExpressionEvaluator_ConditionOverItemsReadingAKeyFromOutsideThem_ReportsASensitiveKey(string json, bool isSensitive)
            {
                var result = _tests.CreateTemplateEvaluator(template: null, condition: json).Evaluate(CreateLeakScopeMembers());

                result.Condition.Should().Be(!isSensitive);
                result.HasConditionError.Should().Be(isSensitive);
                AssertRedactionError(result, isSensitive);
            }

            [Theory]
            [MemberData(nameof(RedactedDictionaryValueHoles))]
            public void ProbeExpressionParser_DictionaryIteratorValue_RedactsIndexAndNestedPredicates(string json)
            {
                var scopeMembers = CreateScopeMembers(publicValue: Secret);

                var publicCompiled = ProbeExpressionParser<bool>.ParseExpression(json.Replace("__KEY__", "public"), scopeMembers);
                var sensitiveCompiled = ProbeExpressionParser<bool>.ParseExpression(json.Replace("__KEY__", "password"), scopeMembers);

                EvaluateCompiledWithRedaction(publicCompiled, scopeMembers).Should().Be((true, false));
                EvaluateCompiledWithRedaction(sensitiveCompiled, scopeMembers).Should().Be((false, false));
                publicCompiled.Errors.Should().BeNullOrEmpty();
                sensitiveCompiled.Errors.Should().BeNullOrEmpty();
                KeyCheckCounter.Count(sensitiveCompiled.ParsedExpression).CallsTo(IsRedactedStringKey).Should().Be(1);
            }

            // Only the check of an item's own key marks the skip that the evaluator logs. A sensitive key read from outside
            // the items is reported instead, and a constant one is redacted at compile time.
            [Theory]
            [InlineData(@"{""any"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""password""]}]},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", false, true)]
            [InlineData(@"{""any"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""public""]}]},{""eq"":[""@value"",""hello""]}]}", false, false)]
            [InlineData(@"{""eq"":[{""index"":[{""ref"":""SafeDictionaryLocal""},{""ref"":""KeyLocal""}]},""TOP_SECRET_VALUE""]}", true, false)]
            [InlineData(@"{""eq"":[{""index"":[{""ref"":""SafeDictionaryLocal""},""password""]},""TOP_SECRET_VALUE""]}", false, false)]
            public void ProbeExpressionParser_OnlyASensitiveKeyOfAPredicateItem_MarksASkippedItem(string json, bool isRuntimeRedaction, bool hasSkippedItem)
            {
                var scopeMembers = CreateScopeMembers(key: "password");

                EvaluateCompiledWithBudget(ProbeExpressionParser<bool>.ParseExpression(json, scopeMembers), scopeMembers, out var budget);

                budget.TakeRuntimeRedaction().Should().Be(isRuntimeRedaction);
                budget.TakeSkippedItem().Should().Be(hasSkippedItem);
            }

            [Fact]
            public void ProbeExpressionEvaluator_ItemSkippedForItsSensitiveKey_IsLoggedWithoutTheKey()
            {
                var log = CreateSkippedItemLog();
                var evaluator = _tests.CreateTemplateEvaluator(template: null, condition: @"{""any"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", log.Object);

                var result = evaluator.Evaluate(CreateScopeMembers());

                result.Condition.Should().BeFalse();
                result.Errors.Should().BeNullOrEmpty();
                VerifySkippedItemLog(log, Times.Once());
                log.Invocations.SelectMany(invocation => invocation.Arguments)
                   .OfType<string>()
                   .Should()
                   .NotContain(argument => argument.Contains("password") || argument.Contains(Secret));
            }

            // @value is guarded by its key, checked as an index key of the declared key type, an object key also by its
            // runtime type when its declared type can hold a redacted one.
            [Theory]
            [MemberData(nameof(IteratedDictionaries))]
            public void ProbeExpressionParser_IteratorValue_IsGuardedByTheCheckOfItsDeclaredKeyType(object dictionary, bool isRedacted, string keyCheck)
            {
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "IteratedDictionaryLocal", dictionary);

                var compiled = ProbeExpressionParser<bool>.ParseExpression(@"{""any"":[{""ref"":""IteratedDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", scopeMembers);

                EvaluateCompiledWithRedaction(compiled, scopeMembers).Should().Be((!isRedacted, false));
                compiled.Errors.Should().BeNullOrEmpty();
                var counter = KeyCheckCounter.Count(compiled.ParsedExpression);
                counter.CallsTo(IsRedactedStringKey).Should().Be(keyCheck == IsRedactedStringKey ? 1 : 0);
                counter.CallsTo(IsRedactedEntryKey).Should().Be(keyCheck == IsRedactedEntryKey ? 1 : 0);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(keyCheck == IsRedactedObjectKey ? 1 : 0);
            }

            // A key type that can't be matched by name adds no name check, but an iterated key of that type can still have a
            // redacted runtime type, which redacts the entry's value.
            [Theory]
            [CombinatorialData]
            public void ProbeExpressionParser_IteratorValueUnderCustomKeyType_IsGuardedOnlyByTheKeyRuntimeType(bool isRedactedKeyType)
            {
                Redaction.Instance.SetConfig([], [], [typeof(SecretKey).FullName]);
                var scopeMembers = CreateScopeMembers();
                var key = isRedactedKeyType ? new SecretKey() : new CustomKey();
                AddLocal(scopeMembers, "CustomKeyDictionaryLocal", new Dictionary<CustomKey, string> { { key, Secret } });

                var compiled = ProbeExpressionParser<bool>.ParseExpression(@"{""any"":[{""ref"":""CustomKeyDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", scopeMembers);

                EvaluateCompiledWithRedaction(compiled, scopeMembers).Should().Be((!isRedactedKeyType, false));
                compiled.Errors.Should().BeNullOrEmpty();
                var counter = KeyCheckCounter.Count(compiled.ParsedExpression);
                counter.CallsTo(IsRedactedEntryKey).Should().Be(0);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(0);

                // The key's runtime type is checked.
                counter.HasCheckState.Should().BeTrue();
            }

            [Theory]
            [MemberData(nameof(EntryReadsUnderKeyOfRedactedRuntimeType))]
            public void ProbeExpressionEvaluator_TemplateOverEntryUnderKeyOfRedactedRuntimeType_IsSkippedOrRedacted(bool isHashtable, string json, bool isRedactedKeyType, string expected)
            {
                object key = isRedactedKeyType ? new SecureString() : "public";
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "EntryKeyDictionaryLocal", isHashtable ? new Hashtable { { key, Secret } } : (object)new Dictionary<object, string> { { key, Secret } });

                var result = _tests.CreateTemplateEvaluator(json, condition: null).Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, expected == Redacted);
            }

            // A boxed value type under an object key is checked by its runtime type. A key that is exactly an object can
            // only be redacted by its declared type, which is checked when the expression compiles.
            [Theory]
            [CombinatorialData]
            public void ProbeExpressionEvaluator_EntryUnderObjectKeyOfConfiguredType_IsRedacted(bool isPlainObjectKey, bool isKeyTypeRedacted)
            {
                var key = isPlainObjectKey ? new object() : 1;
                var scopeMembers = CreateScopeMembers();
                AddLocal(scopeMembers, "EntryKeyDictionaryLocal", new Dictionary<object, string> { { key, Secret } });
                if (isKeyTypeRedacted)
                {
                    Redaction.Instance.SetConfig([], [], [key.GetType().FullName]);
                }

                var result = _tests.CreateTemplateEvaluator(
                                       @"{""eq"":[{""getmember"":[{""index"":[{""filter"":[{""ref"":""EntryKeyDictionaryLocal""},{""isDefined"":""@it""}]},0]},""Value""]},""TOP_SECRET_VALUE""]}",
                                       condition: null)
                                   .Evaluate(scopeMembers);

                result.Template.Should().Be("value=" + (isKeyTypeRedacted ? Redacted : "True"));
                AssertRedactionError(result, isKeyTypeRedacted);
            }

            // Nothing runs on a value under a sensitive key: a regex parse error, an out-of-range bound or index, or a missing
            // key error would reveal it.
            [Theory]
            [InlineData(@"{""matches"":[""x"",{""index"":[{""ref"":""RegexDictionaryLocal""},{""ref"":""KeyLocal""}]}]}", false, true)]
            [InlineData(@"{""startsWith"":[""TOP_SECRET_VALUE"",{""index"":[{""ref"":""PrefixDictionaryLocal""},{""ref"":""KeyLocal""}]}]}", false, true)]
            [InlineData(@"{""eq"":[{""getmember"":[{""index"":[{""index"":[{""ref"":""EntryListDictionaryLocal""},{""ref"":""KeyLocal""}]},0]},""Key""]},""inner""]}", false, true)]

            // In a predicate, such an entry doesn't match and isn't reported.
            [InlineData(@"{""any"":[{""ref"":""RegexDictionaryLocal""},{""matches"":[""x"",""@value""]}]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""BoolValueDictionaryLocal""},{""and"":[{""eq"":[""@key"",""password""]},""@value""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""BoolValueDictionaryLocal""},{""or"":[{""eq"":[""@key"",""none""]},""@value""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""PrefixDictionaryLocal""},{""startsWith"":[""TOP_SECRET_VALUE"",""@value""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""OutOfRangeDictionaryLocal""},{""eq"":[{""substring"":[""0123456789"",0,""@value""]},""012""]}]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""InRangeDictionaryLocal""},{""eq"":[{""substring"":[""0123456789"",0,""@value""]},""""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""OutOfRangeDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""CollectionLocal""},""@value""]},""3rd item""]}]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""InRangeDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""CollectionLocal""},""@value""]},""hello""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""KeyDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""MapLocal""},""@value""]},""v""]}]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""KeyDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""SecretMapLocal""},""@value""]},""v""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""EntryListDictionaryLocal""},{""eq"":[{""getmember"":[{""index"":[""@value"",0]},""Key""]},""inner""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""EntryListDictionaryLocal""},{""eq"":[{""getmember"":[{""index"":[""@value"",0]},""Value""]},""TOP_SECRET_VALUE""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""EntryDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""Value""]},""TOP_SECRET_VALUE""]}]}", false, false)]

            // Values under public keys are unchanged.
            [InlineData(@"{""matches"":[""x"",{""index"":[{""ref"":""RegexDictionaryLocal""},{""ref"":""PublicKeyLocal""}]}]}", true, false)]
            [InlineData(@"{""startsWith"":[""nomatch_suffix"",{""index"":[{""ref"":""PrefixDictionaryLocal""},{""ref"":""PublicKeyLocal""}]}]}", true, false)]
            [InlineData(@"{""eq"":[{""getmember"":[{""index"":[{""index"":[{""ref"":""EntryListDictionaryLocal""},{""ref"":""PublicKeyLocal""}]},0]},""Key""]},""other""]}", true, false)]
            [InlineData(@"{""any"":[{""ref"":""PublicEntryDictionaryLocal""},{""eq"":[{""getmember"":[""@value"",""Value""]},""TOP_SECRET_VALUE""]}]}", true, false)]
            public void ProbeExpressionEvaluator_ConditionOverValueThatAnErrorWouldReveal_RunsNothingOnItWhenRedacted(string json, bool expected, bool isReported)
            {
                var result = _tests.CreateTemplateEvaluator(template: null, condition: json).Evaluate(CreateLeakScopeMembers());

                result.Condition.Should().Be(expected);
                result.HasConditionError.Should().Be(isReported);
                AssertRedactionError(result, isReported);
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", "False")]
            [InlineData(@"{""getmember"":[{""index"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""password""]}]},0]},""Value""]}", Redacted)]
            [InlineData(@"{""any"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""public""]}]},{""eq"":[""@value"",""hello""]}]}", "True")]
            public void ProbeExpressionEvaluator_TemplateOverSensitiveKeyValue_ReportsOnlyOutsidePredicates(string json, string expected)
            {
                var result = _tests.CreateTemplateEvaluator(json, condition: null).Evaluate(CreateScopeMembers());

                result.Template.Should().Be("value=" + expected);
                AssertRedactionError(result, expected == Redacted);
            }

            [Theory]
            [InlineData(@"{""any"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@value"",""TOP_SECRET_VALUE""]}]}", false, false)]
            [InlineData(@"{""eq"":[{""getmember"":[{""index"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""password""]}]},0]},""Value""]},""TOP_SECRET_VALUE""]}", false, true)]
            [InlineData(@"{""any"":[{""filter"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[""@key"",""public""]}]},{""eq"":[""@value"",""hello""]}]}", true, false)]

            // Index keys read from the item.
            [InlineData(@"{""any"":[{""ref"":""KeysLocal""},{""eq"":[{""index"":[{""ref"":""SafeDictionaryLocal""},""@it""]},""TOP_SECRET_VALUE""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""SafeDictionaryLocal""},{""eq"":[{""index"":[{""ref"":""OtherDictionaryLocal""},""@key""]},""TOP_SECRET_VALUE""]}]}", false, false)]
            [InlineData(@"{""any"":[{""ref"":""WrappedKeysLocal""},{""eq"":[{""index"":[{""ref"":""SafeDictionaryLocal""},{""substring"":[""@it"",1,9]}]},""TOP_SECRET_VALUE""]}]}", false, false)]

            // not doesn't turn the redacted default into a match.
            [InlineData(@"{""not"":{""eq"":[{""index"":[{""ref"":""SafeDictionaryLocal""},{""index"":[{""ref"":""KeysLocal""},1]}]},""x""]}}", false, true)]
            [InlineData(@"{""all"":[{""ref"":""SafeDictionaryLocal""},{""not"":{""eq"":[""@value"",""x""]}}]}", false, false)]
            public void ProbeExpressionEvaluator_ConditionOverSensitiveKeyValue_ReportsOnlyOutsidePredicates(string json, bool expected, bool isReported)
            {
                var result = _tests.CreateTemplateEvaluator(template: null, condition: json).Evaluate(CreateScopeMembers());

                result.Condition.Should().Be(expected);
                result.HasConditionError.Should().Be(isReported);
                AssertRedactionError(result, isReported);
            }

            [Fact]
            public void ProbeExpressionEvaluator_CaptureFilterWithRuntimeKey_KeepsPredicateAConstantDelegate()
            {
                var scopeMembers = CreateScopeMembers();
                AddLocal(
                    scopeMembers,
                    "NestedMapLocal",
                    new Dictionary<string, Dictionary<string, string>>
                    {
                        { "a", new Dictionary<string, string> { { "a", "x" } } },
                        { "password", new Dictionary<string, string> { { "password", "x" } } },
                        { "b", new Dictionary<string, string> { { "b", "y" } } }
                    });
                var compiled = ProbeExpressionParser<object>.ParseCaptureExpression(
                    @"{""filter"":[{""ref"":""NestedMapLocal""},{""eq"":[{""index"":[""@value"",""@key""]},""x""]}]}",
                    scopeMembers,
                    new CaptureLimitInfo(MaxReferenceDepth: 5, MaxCollectionSize: 10, MaxLength: 255, MaxFieldCount: 20));

                var (filtered, isRedacted) = EvaluateCompiledWithRedaction(compiled, scopeMembers);

                // The entry under the sensitive key is dropped without a report.
                ((IBoundedCaptureCollectionResult)filtered).Count.Should().Be(1);
                isRedacted.Should().BeFalse();
                compiled.Errors.Should().BeNullOrEmpty();
                AssertCaptureFilterPredicateIsConstant(compiled.ParsedExpression);
            }

            // The key is read through a member of its type: a local compiles with its value's runtime type, which drops Nullable.
            private static object[] Keyed<TKey>(TKey key)
            {
                return [new Dictionary<TKey, string> { { key, "found" } }, new KeyHolder<TKey> { Key = key }];
            }

            private static object[] EnumKeyed<TKey>(TKey key, string expected)
            {
                return [new Dictionary<TKey, string> { { key, expected == Redacted ? Secret : expected } }, new KeyHolder<TKey> { Key = key }, expected];
            }

            private static void AddLocal(MethodScopeMembers scopeMembers, string name, object value, Type type = null)
            {
                scopeMembers.AddMember(new ScopeMember(name, type ?? value.GetType(), value, ScopeMemberKind.Local));
            }

            private static ExpressionEvaluationResult EvaluateInCulture(CultureInfo culture, ProbeExpressionEvaluator evaluator, MethodScopeMembers scopeMembers)
            {
                var original = CultureInfo.CurrentCulture;
                CultureInfo.CurrentCulture = culture;
                try
                {
                    return evaluator.Evaluate(scopeMembers);
                }
                finally
                {
                    CultureInfo.CurrentCulture = original;
                }
            }

            // Constant keys, list indexes and, with only the default keywords, keys that can't be a keyword add no
            // runtime key check.
            private static void AssertNoKeyCheck(Expression expression)
            {
                var counter = KeyCheckCounter.Count(expression);
                counter.CallsTo(IsRedactedStringKey).Should().Be(0);
                counter.CallsTo(IsRedactedObjectKey).Should().Be(0);
                counter.HasCheckState.Should().BeFalse();
            }

            private MethodScopeMembers CreateScopeMembers(string key = "public", string publicValue = "hello", IList<string> countedKeys = null)
            {
                var scopeMembers = _tests.CreateScopeMembers();
                AddLocal(scopeMembers, "SafeDictionaryLocal", new Dictionary<string, string> { { "password", Secret }, { "public", publicValue } });
                AddLocal(scopeMembers, "OtherDictionaryLocal", new Dictionary<string, string> { { "password", Secret }, { "public", "other" } });
                AddLocal(scopeMembers, "HashtableLocal", new Hashtable { { "password", Secret }, { "public", publicValue } });
                AddLocal(scopeMembers, "NestedDictionaryLocal", new Dictionary<string, List<string>> { { "password", [Secret] }, { "public", [publicValue] } });
                AddLocal(scopeMembers, "IntKeyDictionaryLocal", new Dictionary<int, string> { { 1, "one" } });
                AddLocal(scopeMembers, "IntKeyPairListLocal", new List<KeyValuePair<int, string>> { new(1, "one") });
                AddLocal(scopeMembers, "IntKeyPairLocal", new KeyValuePair<int, string>(1, "one"));
                AddLocal(scopeMembers, "KindDictionaryLocal", new Dictionary<CredentialKind, string> { { CredentialKind.Password, Secret } });
                AddLocal(scopeMembers, "ObjectDictionaryLocal", new Dictionary<object, string> { { "password", Secret } });
                AddLocal(scopeMembers, "BoolDictionaryLocal", new Dictionary<string, bool> { { "password", true }, { "public", true } });
                AddLocal(scopeMembers, "BoolListDictionaryLocal", new Dictionary<string, List<bool>> { { "password", [true] }, { "public", [true] } });
                AddLocal(scopeMembers, "KeysLocal", new List<string> { "public", "password" });
                AddLocal(scopeMembers, "WrappedKeysLocal", new List<string> { "xpasswordx" });
                AddLocal(scopeMembers, "CountedKeysLocal", new Collection<string>(countedKeys ?? [key]));
                AddLocal(scopeMembers, "KeyLocal", key);
                AddLocal(scopeMembers, "IndexLocal", 1);
                AddLocal(scopeMembers, "NullKeyLocal", null, typeof(string));
                AddLocal(scopeMembers, "NullKindLocal", null, typeof(CredentialKind?));
                AddLocal(scopeMembers, "NullKeyHolderLocal", new KeyHolder<object>());
                AddLocal(scopeMembers, "MissingKeyLocal", "missing");
                AddLocal(scopeMembers, "MissingKindLocal", CredentialKind.Public);
                AddLocal(scopeMembers, "MissingKeyHolderLocal", new KeyHolder<object> { Key = "missing" });
                return scopeMembers;
            }

            private MethodScopeMembers CreateLeakScopeMembers()
            {
                var scopeMembers = _tests.CreateScopeMembers();
                AddLocal(scopeMembers, "RegexDictionaryLocal", new Dictionary<string, string> { { "password", "TOP_SECRET_(VALUE" }, { "public", "x" } });
                AddLocal(scopeMembers, "BoolValueDictionaryLocal", new Dictionary<string, bool> { { "password", true }, { "public", false } });
                AddLocal(scopeMembers, "PrefixDictionaryLocal", new Dictionary<string, string> { { "password", "TOP_SECRET" }, { "public", "nomatch" } });
                AddLocal(scopeMembers, "OutOfRangeDictionaryLocal", new Dictionary<string, int> { { "password", 100 }, { "public", 3 } });
                AddLocal(scopeMembers, "InRangeDictionaryLocal", new Dictionary<string, int> { { "password", 0 }, { "public", 1 } });
                AddLocal(scopeMembers, "KeyDictionaryLocal", new Dictionary<string, string> { { "password", Secret }, { "public", "k" } });
                AddLocal(scopeMembers, "MapLocal", new Dictionary<string, string> { { "k", "v" } });
                AddLocal(scopeMembers, "SecretMapLocal", new Dictionary<string, string> { { Secret, "v" }, { "k", "w" } });
                AddLocal(
                    scopeMembers,
                    "EntryListDictionaryLocal",
                    new Dictionary<string, List<KeyValuePair<string, string>>>
                    {
                        { "password", [new KeyValuePair<string, string>("inner", Secret)] },
                        { "public", [new KeyValuePair<string, string>("other", "x")] }
                    });
                AddLocal(scopeMembers, "EntryDictionaryLocal", new Dictionary<string, KeyValuePair<string, string>> { { "public", new KeyValuePair<string, string>("password", Secret) } });
                AddLocal(scopeMembers, "PublicEntryDictionaryLocal", new Dictionary<string, KeyValuePair<string, string>> { { "public", new KeyValuePair<string, string>("inner", Secret) } });
                AddLocal(scopeMembers, "DictionaryListLocal", new List<Dictionary<string, string>> { new() { { "password", Secret }, { "public", "x" } } });
                AddLocal(scopeMembers, "KeyLocal", "password");
                AddLocal(scopeMembers, "PublicKeyLocal", "public");
                return scopeMembers;
            }

            private struct OpaqueKey
            {
                public int Id;
            }

            private class KeyHolder<TKey>
            {
                public TKey Key { get; set; }
            }

            // A culture that can't format one kind of value, as UmAlQura can't print a date before 1900. Built rather
            // than taken from ar-SA, which prints like the invariant culture in globalization-invariant mode.
            private sealed class FormatFailingCulture : CultureInfo
            {
                private readonly Type _failingFormat;

                public FormatFailingCulture(Type failingFormat)
                    : base(string.Empty)
                {
                    _failingFormat = failingFormat;
                }

                public override object GetFormat(Type formatType)
                {
                    return formatType == _failingFormat ? throw new ArgumentOutOfRangeException(nameof(formatType)) : base.GetFormat(formatType);
                }
            }

            private class CustomKey
            {
                public int Id { get; set; }
            }

            private class SecretKey : CustomKey
            {
            }

            // Counts the distinct call sites of the runtime key checks, and finds whether a block declares a check state.
            private sealed class KeyCheckCounter : ExpressionVisitor
            {
                private readonly HashSet<MethodCallExpression> _calls = [];

                internal bool HasCheckState { get; private set; }

                internal static KeyCheckCounter Count(Expression expression)
                {
                    var counter = new KeyCheckCounter();
                    counter.Visit(expression);
                    return counter;
                }

                internal int CallsTo(string methodName) => _calls.Count(call => call.Method.Name == methodName);

                protected override Expression VisitMethodCall(MethodCallExpression node)
                {
                    if (node.Method.DeclaringType is { IsGenericType: true } declaringType &&
                        declaringType.GetGenericTypeDefinition() == typeof(ProbeExpressionParser<>))
                    {
                        _calls.Add(node);
                    }

                    return base.VisitMethodCall(node);
                }

                protected override Expression VisitBlock(BlockExpression node)
                {
                    HasCheckState |= node.Variables.Any(variable => variable.Name == ProbeExpressionParserHelper.RedactionCheckStateVariableName);
                    return base.VisitBlock(node);
                }
            }
        }

        internal class GenericReferenceTypeTarget<T>
            where T : class
        {
            public IEnumerable<T> Collection { get; set; }
        }

        internal sealed class CountingEnumerable<T> : IEnumerable<T>
        {
            private readonly List<T> _items;

            internal CountingEnumerable(IEnumerable<T> items)
            {
                _items = new List<T>(items);
            }

            internal int VisitedItems { get; private set; }

            public IEnumerator<T> GetEnumerator()
            {
                foreach (var item in _items)
                {
                    VisitedItems++;
                    yield return item;
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        internal sealed class CountingList<T> : IList<T>
        {
            private readonly List<T> _items = [];

            public int Count => _items.Count;

            public bool IsReadOnly => false;

            internal int Reads { get; private set; }

            public T this[int index]
            {
                get
                {
                    Reads++;
                    return _items[index];
                }

                set => _items[index] = value;
            }

            public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public void Add(T item) => _items.Add(item);

            public void Clear() => _items.Clear();

            public bool Contains(T item) => _items.Contains(item);

            public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);

            public int IndexOf(T item) => _items.IndexOf(item);

            public void Insert(int index, T item) => _items.Insert(index, item);

            public bool Remove(T item) => _items.Remove(item);

            public void RemoveAt(int index) => _items.RemoveAt(index);
        }

        internal class StaticExpressionWithoutCctor
        {
            public static string StaticProperty => "safe-property";
        }

        internal class StaticExpressionWithCctor
        {
            public const string ConstantField = "constant-value";

            public const StaticExpressionEnum EnumConstantField = StaticExpressionEnum.One;

            static StaticExpressionWithCctor()
            {
                _staticExpressionInitializedCount++;
            }

            public static string StaticProperty { get; } = "unsafe-property";
        }

        internal class GenericValueTypeTarget<T>
            where T : struct
        {
        }

        internal class RecursiveGenericConstraintTarget<T>
            where T : IComparable<T>
        {
        }

        internal class SameParameterNameOverloads
        {
            public static string Match<T>(String value, T genericValue)
            {
                return "custom";
            }

            public static string Match<T>(string value, T genericValue)
            {
                return "system";
            }
        }

        internal sealed class String
        {
        }

        private static class CompilerGeneratedFieldTargets
        {
            internal static IEnumerator<string> StartedIteratorWithHoistedPassword()
            {
                var enumerator = IteratorWithHoistedPassword().GetEnumerator();
                enumerator.MoveNext();
                return enumerator;
            }

            // Not enumerated yet, so only <>3__password holds the argument.
            internal static IEnumerable<string> IteratorWithPasswordParameter(string password)
            {
                yield return password;
            }

            private static IEnumerable<string> IteratorWithHoistedPassword()
            {
                var password = "TOP_SECRET_VALUE";
                yield return "first";
                yield return password;
            }
        }

        private sealed class CallFinder(string methodName) : ExpressionVisitor
        {
            internal MethodCallExpression Found { get; private set; }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.Name == methodName)
                {
                    Found ??= node;
                }

                return base.VisitMethodCall(node);
            }
        }

        private sealed class NodeCounter : ExpressionVisitor
        {
            internal int Nodes { get; private set; }

            internal HashSet<string> Names { get; } = [];

            public override Expression Visit(Expression node)
            {
                if (node is not null)
                {
                    Nodes++;
                    if (node is ParameterExpression { Name: { } name })
                    {
                        Names.Add(name);
                    }
                }

                return base.Visit(node);
            }
        }

        private class BudgetExpressionRenderingVisitor : System.Linq.Expressions.ExpressionVisitor
        {
            private static readonly System.Linq.Expressions.Expression EmptyBudgetCheck = System.Linq.Expressions.Expression.Empty();

            private readonly Dictionary<System.Linq.Expressions.ParameterExpression, System.Linq.Expressions.ParameterExpression> _renamedVariables = new();
            private readonly Dictionary<string, int> _variableNameCounts = new(StringComparer.Ordinal);
            private readonly HashSet<System.Linq.Expressions.ParameterExpression> _encounteredVariables = [];

            internal static System.Linq.Expressions.Expression Strip(System.Linq.Expressions.Expression expression)
            {
                return new BudgetExpressionRenderingVisitor().Visit(expression);
            }

            internal static bool TryFlattenAssignedBlock(
                System.Linq.Expressions.Expression expression,
                out IReadOnlyList<System.Linq.Expressions.ParameterExpression> variables,
                out IEnumerable<System.Linq.Expressions.Expression> expressions,
                out System.Linq.Expressions.Expression assignment)
            {
                if (expression is System.Linq.Expressions.BinaryExpression { NodeType: System.Linq.Expressions.ExpressionType.Assign } assign &&
                    assign.Right is System.Linq.Expressions.UnaryExpression { NodeType: System.Linq.Expressions.ExpressionType.Convert, Operand: System.Linq.Expressions.BlockExpression block } conversion)
                {
                    variables = block.Variables;
                    expressions = block.Expressions.Take(block.Expressions.Count - 1);
                    assignment = assign.Update(assign.Left, assign.Conversion, conversion.Update(block.Expressions[block.Expressions.Count - 1]));
                    return true;
                }

                variables = [];
                expressions = [];
                assignment = null;
                return false;
            }

            protected override System.Linq.Expressions.Expression VisitLambda<T>(System.Linq.Expressions.Expression<T> node)
            {
                var parameters = node.Parameters.Where(parameter => !parameter.IsByRef && parameter.Type != typeof(EvaluationBudget));
                return System.Linq.Expressions.Expression.Lambda(Visit(node.Body), parameters);
            }

            protected override System.Linq.Expressions.Expression VisitBlock(System.Linq.Expressions.BlockExpression node)
            {
                var variables = new List<System.Linq.Expressions.ParameterExpression>(node.Variables.Count);
                for (var i = 0; i < node.Variables.Count; i++)
                {
                    var variable = node.Variables[i];
                    variables.Add(RenameIfDuplicate(variable));
                }

                try
                {
                    var expressions = new List<System.Linq.Expressions.Expression>(node.Expressions.Count);
                    foreach (var nodeExpression in node.Expressions)
                    {
                        var expression = Visit(nodeExpression);
                        if (ReferenceEquals(expression, EmptyBudgetCheck))
                        {
                            continue;
                        }

                        if (TryFlattenAssignedBlock(expression, out var nestedVariables, out var nestedExpressions, out var assignment))
                        {
                            variables.AddRange(nestedVariables);
                            expressions.AddRange(nestedExpressions);
                            expressions.Add(assignment);
                        }
                        else
                        {
                            expressions.Add(expression);
                        }
                    }

                    if (expressions.Count == 0)
                    {
                        return EmptyBudgetCheck;
                    }

                    return variables.Count == 0 && expressions.Count == 1
                               ? expressions[0]
                               : System.Linq.Expressions.Expression.Block(variables, expressions);
                }
                finally
                {
                    foreach (var variable in node.Variables)
                    {
                        _renamedVariables.Remove(variable);
                    }
                }
            }

            protected override System.Linq.Expressions.Expression VisitMethodCall(System.Linq.Expressions.MethodCallExpression node)
            {
                if (node.Method.DeclaringType == typeof(EvaluationBudget) &&
                    node.Method.Name is nameof(EvaluationBudget.ThrowIfExceeded) or nameof(EvaluationBudget.ThrowIfExceededImmediately))
                {
                    return EmptyBudgetCheck;
                }

                return base.VisitMethodCall(node);
            }

            protected override System.Linq.Expressions.Expression VisitParameter(System.Linq.Expressions.ParameterExpression node)
            {
                return _renamedVariables.TryGetValue(node, out var replacement) ? replacement : node;
            }

            private System.Linq.Expressions.ParameterExpression RenameIfDuplicate(System.Linq.Expressions.ParameterExpression variable)
            {
                if (!_encounteredVariables.Add(variable))
                {
                    return _renamedVariables.TryGetValue(variable, out var existingReplacement) ? existingReplacement : variable;
                }

                var name = variable.Name;
                var nameKey = name ?? "<unnamed:" + variable.Type.AssemblyQualifiedName + ">";

                if (!_variableNameCounts.TryGetValue(nameKey, out var count))
                {
                    _variableNameCounts[nameKey] = 1;
                    return variable;
                }

                var renamedVariable = System.Linq.Expressions.Expression.Variable(variable.Type, name is null ? "iterator" + (++count) : name + (++count));
                _variableNameCounts[nameKey] = count;
                _renamedVariables[variable] = renamedVariable;
                return renamedVariable;
            }
        }

        private class HashtableHolder
        {
            private readonly Hashtable dictionary = new()
            {
                { "hello", null },
            };
        }

        private class DumpRedactionObjectHolder
        {
            private readonly string _password;

            private readonly string publicData;

            public DumpRedactionObjectHolder(string password, string apiKey, string publicData)
            {
                _password = password;
                ApiKey = apiKey;
                this.publicData = publicData;
            }

            private string ApiKey { get; }
        }

        private class DumpRedactionCollectionFieldHolder
        {
#pragma warning disable SA1306
            private readonly Hashtable Authorization;
#pragma warning restore SA1306

            public DumpRedactionCollectionFieldHolder(string authorizationSecret, string authorizationPublicValue)
            {
                Authorization = new Hashtable
                {
                    { "public", authorizationPublicValue },
                    { "header", authorizationSecret },
                };
            }
        }

        private class DumpRedactionDictionaryHolder
        {
            private readonly Hashtable headers;

            public DumpRedactionDictionaryHolder(string authorizationSecret, string publicValue)
            {
                headers = new Hashtable
                {
                    { "Authorization", authorizationSecret },
                    { "public", publicValue },
                };
            }
        }

        private class AllowedToStringTypesHolder
        {
            private readonly Uri _uri;

            private readonly StackTrace _stackTrace;

            public AllowedToStringTypesHolder(Uri uri, StackTrace stackTrace)
            {
                _uri = uri;
                _stackTrace = stackTrace;
            }
        }

        private sealed class CountingToStringUri : Uri
        {
            private int _toStringCalls;

            public CountingToStringUri(string uriString)
                : base(uriString)
            {
            }

            public int ToStringCalls => _toStringCalls;

            public override string ToString()
            {
                _toStringCalls++;
                return "subclass ToString";
            }
        }

        private sealed class CountingToStringStackTrace : StackTrace
        {
            private int _toStringCalls;

            public CountingToStringStackTrace()
                : base(false)
            {
            }

            public int ToStringCalls => _toStringCalls;

            public override string ToString()
            {
                _toStringCalls++;
                return "subclass ToString";
            }
        }

        // Each field's declared type allows enumeration through getmember, but its runtime type is a customer
        // subclass whose enumerator throws.
        private sealed class CustomerRuntimeTypesHolder
        {
            private readonly List<string> _items = new ThrowingEnumerationList { CustomerDumpMarker };

            private readonly IList<string> _itemsInterface = new ThrowingEnumerationList { CustomerDumpMarker };

            private readonly IReadOnlyList<string> _readOnlyItems = new ThrowingEnumerationList { CustomerDumpMarker };

            private readonly Dictionary<string, string> _headers = new ThrowingEnumerationDictionary { { "public", CustomerDumpMarker } };
        }

        private sealed class DumpNonSealedFieldsHolder
        {
            private readonly object value = new RedactedRuntimeTypeValue("TOP_SECRET_VALUE");

            private readonly IList<string> items = new List<string> { "TOP_SECRET_VALUE" };

            private readonly object other = new VisibleRuntimeTypeValue("visible");

            private readonly Exception error = new InvalidOperationException("TOP_SECRET_VALUE");
        }

        private sealed class DumpNullNonSealedFieldsHolder
        {
            private readonly object value;

            private readonly IList<string> items;

            private readonly Exception error;

            public DumpNullNonSealedFieldsHolder(object value, IList<string> items, Exception error)
            {
                this.value = value;
                this.items = items;
                this.error = error;
            }
        }

        private sealed class DumpExceptionFieldsHolder
        {
            private readonly Exception coreLib = new InvalidOperationException("operation failed");

            private readonly Exception customer = new ThrowingMessageException("customer message");

            private readonly Exception customerWithoutMessage = new CustomerException();

            private readonly Exception outsideCoreLib = new XmlException("bad xml");
        }

        private sealed class ThrowingMessageException : InvalidOperationException
        {
            public ThrowingMessageException(string message)
                : base(message)
            {
            }

            public override string Message => throw new InvalidOperationException("Customer Message should not be called.");

            public override string StackTrace => throw new InvalidOperationException("Customer StackTrace should not be called.");
        }

        private sealed class CustomerException : Exception
        {
        }

        private sealed class SingleExceptionFieldHolder
        {
            private readonly Exception error;

            public SingleExceptionFieldHolder(Exception error)
            {
                this.error = error;
            }
        }

        private sealed class RedactedRuntimeTypeValue
        {
            private readonly string _data;

            public RedactedRuntimeTypeValue(string data)
            {
                _data = data;
            }
        }

        private sealed class VisibleRuntimeTypeValue
        {
            private readonly string _data;

            public VisibleRuntimeTypeValue(string data)
            {
                _data = data;
            }
        }

        private sealed class DumpCollectionFieldsHolder
        {
            private readonly List<string> _list;

            private readonly Dictionary<string, string> _map;

            private readonly List<string> _missing;

            public DumpCollectionFieldsHolder(List<string> list, Dictionary<string, string> map, List<string> missing)
            {
                _list = list;
                _map = map;
                _missing = missing;
            }
        }

        private sealed class DumpCollectionInterfaceFieldsHolder
        {
            private readonly string[] _array = ["a", "b", "c", "d"];

            private readonly IReadOnlyList<string> _readOnlyList = new List<string> { "x", "y" };

            private readonly IDictionary<string, string> _genericDictionary = new Dictionary<string, string> { ["k"] = "v" };
        }

        private sealed class CollectionFieldsHolder
        {
            private readonly IList<string> items = new List<string> { "a", "b" };

            private readonly Collection<string> collection = new() { "a", "b" };
        }

        private sealed class ThrowingEnumerationList : List<string>, IEnumerable<string>
        {
            public int CustomerField { get; } = 1;

            IEnumerator<string> IEnumerable<string>.GetEnumerator() => throw new InvalidOperationException("Customer enumerator should not be called.");

            IEnumerator IEnumerable.GetEnumerator() => throw new InvalidOperationException("Customer enumerator should not be called.");
        }

        private sealed class ThrowingEnumerationDictionary : Dictionary<string, string>, IDictionary, IEnumerable<KeyValuePair<string, string>>
        {
            public int CustomerField { get; } = 1;

            IDictionaryEnumerator IDictionary.GetEnumerator() => throw new InvalidOperationException("Customer enumerator should not be called.");

            IEnumerator<KeyValuePair<string, string>> IEnumerable<KeyValuePair<string, string>>.GetEnumerator() => throw new InvalidOperationException("Customer enumerator should not be called.");

            IEnumerator IEnumerable.GetEnumerator() => throw new InvalidOperationException("Customer enumerator should not be called.");
        }

        private sealed class DumpDictionaryEntryFieldsHolder
        {
            private readonly KeyValuePair<string, string> entry = new("password", "TOP_SECRET_VALUE");

            private readonly KeyValuePair<string, string>? nullableEntry = new KeyValuePair<string, string>("password", "TOP_SECRET_VALUE");

            private readonly DictionaryEntry dictionaryEntry = new("password", "TOP_SECRET_VALUE");

            private readonly object boxedEntry = new KeyValuePair<string, string>("password", "TOP_SECRET_VALUE");

            private readonly object boxedDictionaryEntry = new DictionaryEntry("password", "TOP_SECRET_VALUE");

            private readonly object boxedPublicEntry = new KeyValuePair<string, string>("public", "hello");

            private readonly ValueType valueTypeEntry = new KeyValuePair<string, string>("password", "TOP_SECRET_VALUE");
        }

        private sealed class ThrowingEqualityOperator
        {
            private readonly int _value = 1;

            public static bool operator ==(ThrowingEqualityOperator left, object right) => throw new InvalidOperationException("Customer equality operator should not be called.");

            public static bool operator !=(ThrowingEqualityOperator left, object right) => throw new InvalidOperationException("Customer equality operator should not be called.");

            public override bool Equals(object obj) => ReferenceEquals(this, obj);

            public override int GetHashCode() => _value;
        }

        private sealed class DumpGenericIDictionaryFieldHolder
        {
            private readonly IDictionary<string, string> headers;

            public DumpGenericIDictionaryFieldHolder(IDictionary<string, string> headers)
            {
                this.headers = headers;
            }
        }

#if !NETFRAMEWORK
        private sealed class LogStateCapturingLogger : ILogger
        {
            private object _state;

            public static object CaptureState()
            {
                var logger = new LogStateCapturingLogger();
                logger.LogInformation("Signing in with {password}", "TOP_SECRET_VALUE");
                return logger._state;
            }

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) => _state = state;
        }
#endif

        private sealed class DumpFieldHolder<TField>
        {
            private readonly TField headers;

            public DumpFieldHolder(TField headers)
            {
                this.headers = headers;
            }
        }

        private sealed class DumpGenericIReadOnlyDictionaryFieldHolder
        {
            private readonly IReadOnlyDictionary<string, string> headers;

            public DumpGenericIReadOnlyDictionaryFieldHolder(IReadOnlyDictionary<string, string> headers)
            {
                this.headers = headers;
            }
        }

        private sealed class DumpIListFieldHolder
        {
            private readonly IList items;

            public DumpIListFieldHolder(IList items)
            {
                this.items = items;
            }
        }

        private sealed class DumpIDictionaryFieldHolder
        {
            private readonly IDictionary headers;

            public DumpIDictionaryFieldHolder(IDictionary headers)
            {
                this.headers = headers;
            }
        }

        private sealed class EnumeratorTrackingDictionary : IDictionary
        {
            // No fields hold the entries, so a field dump can't reach them. Only the enumerator returns them.
            public int GetEnumeratorCallCount { get; private set; }

            public int Count => 0;

            public bool IsFixedSize => false;

            public bool IsReadOnly => false;

            public bool IsSynchronized => false;

            public object SyncRoot => this;

            public ICollection Keys => Array.Empty<object>();

            public ICollection Values => Array.Empty<object>();

            public object this[object key]
            {
                get => null;
                set { }
            }

            public void Add(object key, object value)
            {
            }

            public void Clear()
            {
            }

            public bool Contains(object key) => false;

            public void CopyTo(Array array, int index)
            {
            }

            public void Remove(object key)
            {
            }

            public IDictionaryEnumerator GetEnumerator()
            {
                GetEnumeratorCallCount++;
                return new Hashtable { { "password", "TOP_SECRET_VALUE" }, { "public", "hello" } }.GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        // Re-implements the enumeration interfaces so wrappers such as ReadOnlyDictionary reach this
        // type's enumerators. DeclaredOnly field dumps don't see the entries stored in the base Dictionary.
        private sealed class EnumeratorTrackingGenericDictionary : Dictionary<string, string>, IDictionary, IEnumerable<KeyValuePair<string, string>>
        {
            public int GetEnumeratorCallCount { get; private set; }

            IDictionaryEnumerator IDictionary.GetEnumerator()
            {
                GetEnumeratorCallCount++;
                var entries = new Hashtable();
                foreach (var entry in this)
                {
                    entries.Add(entry.Key, entry.Value);
                }

                return entries.GetEnumerator();
            }

            IEnumerator<KeyValuePair<string, string>> IEnumerable<KeyValuePair<string, string>>.GetEnumerator()
            {
                GetEnumeratorCallCount++;
                return GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                GetEnumeratorCallCount++;
                return GetEnumerator();
            }
        }

        private sealed class ThrowingGetTypeAssembly : Assembly
        {
            private readonly string _fullName;

            public ThrowingGetTypeAssembly(string name)
            {
                _fullName = $"{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
            }

            public override string FullName => _fullName;

            public override Type GetType(string name, bool throwOnError, bool ignoreCase)
            {
                throw new TypeLoadException("Test assembly cannot inspect types.");
            }
        }

        private sealed class ThrowsOnToStringKey
        {
            public override string ToString()
            {
                throw new InvalidOperationException("Dictionary key ToString should not be called.");
            }
        }

        private sealed class ThrowsOnEqualsValue
        {
            public override bool Equals(object obj)
            {
                throw new InvalidOperationException("Dictionary value Equals should not be called.");
            }

            public override int GetHashCode()
            {
                return 0;
            }
        }

        private class SensitiveValueHolder
        {
            public string Data { get; set; }
        }

        private class AutoPropertyTarget
        {
            public string Value { get; set; }
        }

        private class SensitiveAutoPropertyHolder
        {
            public string Password { get; set; }

            public string ApiKey { get; set; }

            public string Data { get; set; }
        }

        private class PrimaryConstructorHolder(string password)
        {
            public string Read() => password;
        }

        private class BaseAutoPropertyTarget
        {
            public string BaseValue { get; set; }
        }

        private class DerivedAutoPropertyTarget : BaseAutoPropertyTarget
        {
        }

        private class SideEffectingPropertyTarget
        {
            private static int _getterCalls;

            public static int GetterCalls => _getterCalls;

            public string UnsafeValue
            {
                get
                {
                    _getterCalls++;
                    return "unsafe";
                }
            }

            public static void Reset()
            {
                _getterCalls = 0;
            }
        }

        private class SideEffectingValueHolder
        {
            private static int _getterCalls;

            public SideEffectingValueHolder(string data)
            {
                Data = data;
            }

            public static int GetterCalls => _getterCalls;

            public string Data { get; }

            public string UnsafeData
            {
                get
                {
                    _getterCalls++;
                    return Data;
                }
            }

            public static void Reset()
            {
                _getterCalls = 0;
            }
        }
    }
}
