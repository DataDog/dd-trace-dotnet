// <copyright file="MockDataStreamsPayloadExtensions.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Datadog.Trace.TestHelpers.DataStreamsMonitoring;

public static class MockDataStreamsPayloadExtensions
{
    public static IList<MockDataStreamsStatsPoint> PayloadsToPoints(this IImmutableList<MockDataStreamsPayload> payloads)
    {
        var points = new List<MockDataStreamsStatsPoint>();
        foreach (var payload in payloads)
        {
            foreach (var bucket in payload.Stats)
            {
                if (bucket.Stats != null)
                {
                    points.AddRange(bucket.Stats);
                }
            }
        }

        return points
               .OrderBy(s => GetRootHashName(s, points))
               .ThenBy(s => GetHashDepth(s, points))
               .ThenBy(s => s.Hash)
               .ThenBy(s => s.TimestampType)
               .ToList();

        static ulong GetRootHashName(MockDataStreamsStatsPoint point, IReadOnlyCollection<MockDataStreamsStatsPoint> allPoints)
        {
            while (point.ParentHash != 0)
            {
                var parent = allPoints.FirstOrDefault(x => x.Hash == point.ParentHash);
                if (parent is null)
                {
                    // no span with the given Parent Id, so treat this one as the root instead
                    break;
                }

                point = parent;
            }

            return point.Hash;
        }

        static int GetHashDepth(MockDataStreamsStatsPoint point, IReadOnlyCollection<MockDataStreamsStatsPoint> allPoints)
        {
            var depth = 0;
            while (point.ParentHash != 0)
            {
                var parent = allPoints.FirstOrDefault(x => x.Hash == point.ParentHash);
                if (parent is null)
                {
                    // no span with the given Parent Id, so treat this one as the root instead
                    break;
                }

                point = parent;
                depth++;
            }

            return depth;
        }
    }
}
