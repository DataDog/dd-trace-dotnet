// <copyright file="FailedAllocations.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;

namespace Samples.Computer01
{
    // Run it with a GC heap hard limit smaller than the buffer (for example DOTNET_GCHeapHardLimit=0x4000000):
    // each allocation fails with an OutOfMemoryException that is caught.
    // The buffer is much bigger than the allocation sampling distance, so each failed allocation is sampled.
    public class FailedAllocations : ScenarioBase
    {
        private const int BufferSize = 256 * 1024 * 1024;

        public override void OnProcess()
        {
            try
            {
                var buffer = new byte[BufferSize];
                GC.KeepAlive(buffer);
            }
            catch (OutOfMemoryException)
            {
                // expected: the buffer is bigger than the GC heap hard limit
                // then a real allocation (64 KB, often sampled): its samples show that the allocation failed here.
                // Not a byte[], so that it cannot be taken for the failed allocation.
                GC.KeepAlive(new int[16 * 1024]);
            }
        }
    }
}
