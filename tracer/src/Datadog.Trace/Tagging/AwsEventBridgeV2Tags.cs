// <copyright file="AwsEventBridgeV2Tags.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Tagging
{
    internal sealed partial class AwsEventBridgeV2Tags : AwsSdkTags
    {
        public AwsEventBridgeV2Tags()
        {
            SpanKind = SpanKinds.Client;
        }

        [Tag(Trace.Tags.AwsEventBusName)]
        public string? EventBusName { get; set; }

        [Tag(Trace.Tags.AwsEventBusArn)]
        public string? EventBusArn { get; set; }

        [Tag(Trace.Tags.AwsPartition)]
        public string? Partition => GetPartition(Region);

        [Tag(Trace.Tags.SpanKind)]
        public override string SpanKind { get; }

        internal static string? GetPartition(string? region)
        {
            if (region is null || region.Length == 0)
            {
                return null;
            }

            if (region.StartsWith("cn-", StringComparison.Ordinal))
            {
                return "aws-cn";
            }

            if (region.StartsWith("us-gov-", StringComparison.Ordinal))
            {
                return "aws-us-gov";
            }

            return "aws";
        }
    }
}
