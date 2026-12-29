// <copyright file="GcCollectionCountTracker.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NETFRAMEWORK

#nullable enable

using System;
using Datadog.Trace.Vendors.StatsdClient;

namespace Datadog.Trace.RuntimeMetrics
{
    /// <summary>
    /// Reports the number of collections per GC generation since the previous report.
    /// The baseline is captured on creation, so the first report includes all
    /// collections since then.
    /// </summary>
    internal sealed class GcCollectionCountTracker
    {
        private int _previousGen0Count = GC.CollectionCount(0);
        private int _previousGen1Count = GC.CollectionCount(1);
        private int _previousGen2Count = GC.CollectionCount(2);

        public void Report(IDogStatsd statsd)
        {
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);

            statsd.Increment(MetricsNames.Gen0CollectionsCount, gen0 - _previousGen0Count);
            statsd.Increment(MetricsNames.Gen1CollectionsCount, gen1 - _previousGen1Count);
            statsd.Increment(MetricsNames.Gen2CollectionsCount, gen2 - _previousGen2Count);

            _previousGen0Count = gen0;
            _previousGen1Count = gen1;
            _previousGen2Count = gen2;
        }
    }
}

#endif
