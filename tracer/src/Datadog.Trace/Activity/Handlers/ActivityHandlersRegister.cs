// <copyright file="ActivityHandlersRegister.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

namespace Datadog.Trace.Activity.Handlers
{
    internal static class ActivityHandlersRegister
    {
        // Activity handlers in order, the first handler where ShouldListenTo returns true will always handle that source.
        internal static readonly IActivityHandler[] Handlers = CreateHandlers(new DisableActivityHandler());

        /// <summary>
        /// Creates the activity handlers, in order. Tests use this to supply their own disabled sources.
        /// </summary>
        internal static IActivityHandler[] CreateHandlers(DisableActivityHandler disableHandler)
            =>
            [
                // Disable Activity Handler does not listen to the activity source at all.
                disableHandler,

                // Ignore Activity Handlers catch existing integrations that also emit activities. The sampled sources
                // still ask for their activities to be created; the unsampled sources don't.
                new IgnoreActivityHandler(IgnoreActivityHandler.SampledSourceNames, sampleActivities: true),
                new IgnoreActivityHandler(IgnoreActivityHandler.UnsampledSourceNames, sampleActivities: false),

                // Azure Service Bus handlers
                new AzureServiceBusActivityHandler(),

                // Quartz handlers
                new QuartzActivityHandler(),

                // Activities created without an ActivitySource, which are handled by operation name
                new NoSourceActivityHandler(),

                // The default handler catches an activity and creates a datadog span from it.
                new DefaultActivityHandler(),
            ];

        /// <summary>
        /// Gets the handler for <paramref name="sourceName"/>: the first handler in <see cref="Handlers"/> that
        /// listens to it, or <see langword="null"/> if the source is disabled.
        /// </summary>
        internal static IActivityHandler? GetHandler(string sourceName, string? version)
            => GetHandler(Handlers, sourceName, version);

        internal static IActivityHandler? GetHandler(IActivityHandler[] handlers, string sourceName, string? version)
        {
            foreach (var handler in handlers)
            {
                if (handler.ShouldListenTo(sourceName, version))
                {
                    return handler is DisableActivityHandler ? null : handler;
                }
            }

            // Unreachable, as the default handler listens to everything
            return null;
        }
    }
}
