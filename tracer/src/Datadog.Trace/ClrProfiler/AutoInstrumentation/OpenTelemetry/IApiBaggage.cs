// <copyright file="IApiBaggage.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// OpenTelemetry.Baggage public contract interface for duck-typing.
    /// Verified against OpenTelemetry.Api 1.0.0 through 1.22.0-rc.1.
    /// https://github.com/open-telemetry/opentelemetry-dotnet/blob/db429bf642c1a2c2f71b49f88d63e0a661018298/src/OpenTelemetry.Api/Baggage.cs#L16
    /// </summary>
    internal interface IApiBaggage
    {
        IReadOnlyDictionary<string, string?> GetBaggage();
    }

    /// <summary>
    /// OpenTelemetry.Baggage isolated safe flow switch for duck-typing. This field was added by
    /// open-telemetry/opentelemetry-dotnet#8042 and first shipped in OpenTelemetry.Api 1.22.0-rc.1;
    /// its absence is how we detect an earlier, legacy-shared-flow-only version.
    /// </summary>
    internal interface IBaggageSafeFlowSwitch
    {
        [DuckField(Name = "UseSafeFlow")]
        bool UseSafeFlow { get; }
    }

    /// <summary>
    /// OpenTelemetry.Baggage legacy-only interface for duck-typing (OpenTelemetry.Api before 1.22.0-rc.1,
    /// or 1.22.0-rc.1 and later with the OpenTelemetry.Baggage.AllowUnsafeLegacyFlow AppContext switch enabled).
    /// https://github.com/open-telemetry/opentelemetry-dotnet/blob/db429bf642c1a2c2f71b49f88d63e0a661018298/src/OpenTelemetry.Api/Baggage.cs#L16
    /// </summary>
    internal interface ILegacyApiBaggage : IApiBaggage
    {
        [DuckField(Name = "baggage")]
        Dictionary<string, string>? Baggage { get; }

        IApiBaggage Create(Dictionary<string, string?>? baggageItems);

        IBaggageHolder EnsureBaggageHolder();
    }

    /// <summary>
    /// Baggage holder interface for duck-typing (legacy shared flow only).
    /// https://github.com/open-telemetry/opentelemetry-dotnet/blob/db429bf642c1a2c2f71b49f88d63e0a661018298/src/OpenTelemetry.Api/Baggage.cs#L371
    /// </summary>
    internal interface IBaggageHolder
    {
        [DuckField(Name = "Baggage")]
        IApiBaggage Baggage { get; set; }
    }
}
