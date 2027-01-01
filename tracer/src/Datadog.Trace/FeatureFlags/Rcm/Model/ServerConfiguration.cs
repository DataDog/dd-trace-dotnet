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
    private JToken? _evaluatorParams;

    [JsonConverter(typeof(StrictBooleanTrueJsonConverter))]
    public bool ObserveFullEvaluationData { get; set; }

    public string? CreatedAt { get; set; }

    public string? Format { get; set; }

    public Environment? Environment { get; set; }

    public JToken? EvaluatorParams
    {
        get => _evaluatorParams;
        set
        {
            _evaluatorParams = value;
            EvaluatorParamsSpecified = true;
        }
    }

    [JsonIgnore]
    [TestingAndPrivateOnly]
    public bool EvaluatorParamsSpecified { get; private set; }

    [JsonConverter(typeof(FlagCollectionJsonConverter))]
    public FlagCollection? Flags { get; set; }

    internal bool TryGetEvaluatorParams(out JToken? evaluatorParams)
    {
        evaluatorParams = EvaluatorParams;
        return EvaluatorParamsSpecified;
    }
}
