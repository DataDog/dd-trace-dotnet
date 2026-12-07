// <copyright file="GetRcmResponse.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using Datadog.Trace.RemoteConfigurationManagement.Json;
using Datadog.Trace.RemoteConfigurationManagement.Protocol.Tuf;
using Datadog.Trace.Vendors.Newtonsoft.Json;

namespace Datadog.Trace.RemoteConfigurationManagement.Protocol
{
    internal sealed class GetRcmResponse
    {
        private string? _encodedTargets;

        [JsonProperty("roots")]
        public List<string>? Roots { get; set; }

        [JsonIgnore]
        public TufRoot? Targets { get; set; }

        [JsonProperty("client_configs")]
        public List<string>? ClientConfigs { get; set; }

        [JsonProperty("target_files")]
        public List<RcmFile>? TargetFiles { get; set; }

        [JsonProperty("targets")]
        private object? EncodedTargets
        {
            get => Targets is { } targets ? TufRootBase64.Encode(targets) : null;
            set => _encodedTargets = value as string;
        }

        public void DecodeTargets()
        {
            // The Agent can put client_configs after targets in the response.
            if (_encodedTargets is { } encodedTargets)
            {
                Targets = TufRootBase64.Decode(encodedTargets, ClientConfigs);
                _encodedTargets = null;
            }
        }
    }
}
