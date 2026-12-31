// <copyright file="SpanTagsAnalyzerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;
using TargetAnalyzer = Datadog.Trace.Tools.Analyzers.SpanTagsAnalyzer.SpanTagsAnalyzer;
using Verifier = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerVerifier<
    Datadog.Trace.Tools.Analyzers.SpanTagsAnalyzer.SpanTagsAnalyzer,
    Microsoft.CodeAnalysis.Testing.DefaultVerifier>;

namespace Datadog.Trace.Tools.Analyzers.Tests.SpanTagsAnalyzer;

public class SpanTagsAnalyzerTests
{
    private const string Stubs = """
        #nullable enable
        namespace Datadog.Trace
        {
            internal static class Tags
            {
                public const string ErrorMsg = "error.msg";
                public const string HttpRoute = "http.route";
            }

            internal partial class Span
            {
                internal Tagging.ITags Tags { get; } = new Tagging.TagsList();
            }
        }

        namespace Datadog.Trace.Tagging
        {
            internal interface IItemProcessor<T>
            {
            }

            internal interface ITags
            {
                string? GetTag(string key);

                void SetTag(string key, string? value);

                void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
                    where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>;
            }

            internal class TagsList : ITags
            {
                public virtual string? GetTag(string key) => null;

                public virtual void SetTag(string key, string? value)
                {
                }

                public virtual void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
                    where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
                {
                }
            }

            internal class DerivedTags : TagsList
            {
                public override void SetTag(string key, string? value)
                {
                    base.SetTag(key, value);
                }

                public override void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
                {
                    base.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
                }
            }

            internal struct DummyProcessor : IItemProcessor<string>, IItemProcessor<int>
            {
            }
        }
        """;

    [Fact]
    public async Task DirectEnumerateTags_OutsideSpan_ReportsDD0016()
    {
        var source = Stubs + """

            namespace Consumer
            {
                using Datadog.Trace;
                using Datadog.Trace.Tagging;

                internal class Caller
                {
                    public void Run(Span span, TagsList tagsList, DerivedTags derivedTags)
                    {
                        var processor = new DummyProcessor();
                        {|#0:span.Tags.EnumerateTags(ref processor, false)|};
                        {|#1:tagsList.EnumerateTags(ref processor, false)|};
                        {|#2:derivedTags.EnumerateTags(ref processor, true)|};
                    }
                }
            }
            """;

        var expected0 = new DiagnosticResult(TargetAnalyzer.DirectEnumerateTagsDiagnosticId, DiagnosticSeverity.Error).WithLocation(0);
        var expected1 = new DiagnosticResult(TargetAnalyzer.DirectEnumerateTagsDiagnosticId, DiagnosticSeverity.Error).WithLocation(1);
        var expected2 = new DiagnosticResult(TargetAnalyzer.DirectEnumerateTagsDiagnosticId, DiagnosticSeverity.Error).WithLocation(2);

        await Verifier.VerifyAnalyzerAsync(source, expected0, expected1, expected2);
    }

    [Fact]
    public async Task EnumerateTags_InsideSpanOrIntraHierarchyITags_NoDiagnostic()
    {
        var source = Stubs + """

            namespace Datadog.Trace
            {
                using Datadog.Trace.Tagging;

                internal partial class Span
                {
                    internal void EnumerateTags<TProcessor>(ref TProcessor processor)
                        where TProcessor : struct, IItemProcessor<string>, IItemProcessor<int>
                    {
                        Tags.EnumerateTags(ref processor, false);
                    }
                }
            }

            namespace Datadog.Trace.Tagging
            {
                internal class CustomTags : TagsList
                {
                    public override void EnumerateTags<TProcessor>(ref TProcessor processor, bool openTelemetrySemanticsEnabled)
                    {
                        base.EnumerateTags(ref processor, openTelemetrySemanticsEnabled);
                    }

                    public void EnumerateSelf()
                    {
                        var processor = new DummyProcessor();
                        this.EnumerateTags(ref processor, false);
                    }
                }
            }
            """;

        await Verifier.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task EnumerateTags_OnOtherInstanceInsideITagsImplementation_ReportsDD0016()
    {
        var source = Stubs + """

            namespace Datadog.Trace.Tagging
            {
                internal class CustomTags : TagsList
                {
                    public void EnumerateOther(ITags other)
                    {
                        var processor = new DummyProcessor();
                        {|#0:other.EnumerateTags(ref processor, false)|};
                    }
                }
            }
            """;

        var expected = new DiagnosticResult(TargetAnalyzer.DirectEnumerateTagsDiagnosticId, DiagnosticSeverity.Error).WithLocation(0);

        await Verifier.VerifyAnalyzerAsync(source, expected);
    }

    [Fact]
    public async Task DirectErrorMsgAccess_OutsideSpan_ReportsDD0017()
    {
        var source = Stubs + """

            namespace Consumer
            {
                using Datadog.Trace;
                using Datadog.Trace.Tagging;

                internal class Caller
                {
                    public void Run(Span span, TagsList tagsList, DerivedTags derivedTags)
                    {
                        _ = {|#0:span.Tags.GetTag(Tags.ErrorMsg)|};
                        _ = {|#1:span.Tags.GetTag("error.msg")|};
                        {|#2:span.Tags.SetTag(Tags.ErrorMsg, "boom")|};
                        {|#3:tagsList.SetTag("error.msg", null)|};
                        {|#4:derivedTags.SetTag(value: "boom", key: Tags.ErrorMsg)|};
                    }
                }
            }
            """;

        var expected0 = new DiagnosticResult(TargetAnalyzer.DirectErrorMsgTagAccessDiagnosticId, DiagnosticSeverity.Error).WithLocation(0).WithArguments("GetTag");
        var expected1 = new DiagnosticResult(TargetAnalyzer.DirectErrorMsgTagAccessDiagnosticId, DiagnosticSeverity.Error).WithLocation(1).WithArguments("GetTag");
        var expected2 = new DiagnosticResult(TargetAnalyzer.DirectErrorMsgTagAccessDiagnosticId, DiagnosticSeverity.Error).WithLocation(2).WithArguments("SetTag");
        var expected3 = new DiagnosticResult(TargetAnalyzer.DirectErrorMsgTagAccessDiagnosticId, DiagnosticSeverity.Error).WithLocation(3).WithArguments("SetTag");
        var expected4 = new DiagnosticResult(TargetAnalyzer.DirectErrorMsgTagAccessDiagnosticId, DiagnosticSeverity.Error).WithLocation(4).WithArguments("SetTag");

        await Verifier.VerifyAnalyzerAsync(source, expected0, expected1, expected2, expected3, expected4);
    }

    [Fact]
    public async Task ErrorMsgAccess_InsideSpanOrOtherKeys_NoDiagnostic()
    {
        var source = Stubs + """

            namespace Datadog.Trace
            {
                internal partial class Span
                {
                    internal string? ReadErrorMsg() => Tags.GetTag(Trace.Tags.ErrorMsg);

                    internal void WriteErrorMsg(string? value) => Tags.SetTag("error.msg", value);
                }
            }

            namespace Consumer
            {
                using Datadog.Trace;
                using Datadog.Trace.Tagging;

                internal class Caller
                {
                    public void Run(Span span, TagsList tagsList, string dynamicKey)
                    {
                        _ = span.Tags.GetTag(Tags.HttpRoute);
                        _ = tagsList.GetTag("other.tag");
                        _ = span.Tags.GetTag(dynamicKey);
                        span.Tags.SetTag(Tags.HttpRoute, "/api");
                        tagsList.SetTag("other.tag", "value");
                        span.Tags.SetTag(dynamicKey, "value");
                    }
                }
            }
            """;

        await Verifier.VerifyAnalyzerAsync(source);
    }
}
