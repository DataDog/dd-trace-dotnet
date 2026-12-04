// <copyright file="ServerConfiguration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Vendors.Newtonsoft.Json;
using Datadog.Trace.Vendors.Newtonsoft.Json.Linq;

namespace Datadog.Trace.FeatureFlags.Rcm.Model;

internal sealed class ServerConfiguration
{
    private OptionalField<JToken> _evaluatorParams;

    [JsonConverter(typeof(StrictBooleanTrueJsonConverter))]
    public bool ObserveFullEvaluationData { get; set; }

    public string? CreatedAt { get; set; }

    public string? Format { get; set; }

    public Environment? Environment { get; set; }

    public JToken? EvaluatorParams
    {
        get => _evaluatorParams.Value;
        set => _evaluatorParams = new OptionalField<JToken>(value);
    }

    [TestingAndPrivateOnly]
    internal OptionalField<JToken> EvaluatorParamsField => _evaluatorParams;

    internal bool TryGetEvaluatorParams(out JToken? evaluatorParams)
    {
        evaluatorParams = _evaluatorParams.Value;
        return _evaluatorParams.IsPresent;
    }

    [JsonConverter(typeof(FlagCollectionJsonConverter))]
    public FlagCollection? Flags { get; set; }

    public bool ShouldSerializeEvaluatorParams() => _evaluatorParams.IsPresent;
}
