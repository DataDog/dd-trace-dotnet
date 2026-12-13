// <copyright file="ReferenceWorkload.TestAccess.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Samples.Computer01
{
    // Inspect actual owners without adding a second root in the sample process.
    internal sealed partial class ReferenceWorkload
    {
        internal List<WeakReference> WorkerArguments { get; } = [];

        internal static Session GetSlot(int index) => (Session)StaticSlot(index).GetValue(null);

        internal static long? GetManagedLimit(IReadOnlyDictionary<string, object> settings) => ManagedLimitBytes(settings);

        internal object GetHandleTarget(int index) => _handles[index].Target;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal WeakReference DetachPages()
        {
            var reference = new WeakReference((byte[][])Root);
            Root = null;
            return reference;
        }

        partial void ObserveWorker(object target)
        {
            lock (WorkerArguments)
            {
                WorkerArguments.Add(new WeakReference(target));
            }
        }
    }
}
