// <copyright file="ResourceAttributeProcessorHelper.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    internal static class ResourceAttributeProcessorHelper
    {
        /// <summary>
        /// Called from the <c>OnStart</c> override of the processor emitted by <see cref="TracerProviderBuilderIntegration"/>.
        /// </summary>
        /// <param name="processor">The emitted processor instance</param>
        /// <param name="cache">A field on the emitted processor, which caches the tags for the provider's Resource</param>
        /// <param name="activity">The Activity being started</param>
        public static void OnStart<TActivity>(object processor, ref ResourceTags? cache, TActivity activity)
            where TActivity : IActivity5
        {
            // Look up the span first, so Activities we aren't tracking return before any other work
            var key = ActivityKey.From(activity);
            if (!key.IsValid() || !ActivityHandlerCommon.ActivityMappingById.TryGetValue(key, out var activityMapping))
            {
                return;
            }

            // Racing threads would create equivalent instances, so there's no need to synchronize
            (cache ??= ResourceTags.Create(processor)).ApplyTo(activityMapping.Scope.Span);
        }
    }
}
