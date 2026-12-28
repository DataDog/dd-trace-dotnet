// <copyright file="DisableActivityHandler.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Sampling;
using Datadog.Trace.SourceGenerators;

namespace Datadog.Trace.Activity.Handlers
{
    internal sealed class DisableActivityHandler : IActivityHandler
    {
        private readonly string[]? _disabledActivitySources;

        private DisabledSources? _disabledSources;

        /// <summary>
        /// Initializes a new instance of the <see cref="DisableActivityHandler"/> class, which reads the disabled
        /// sources from the tracer's settings on first use.
        /// </summary>
        public DisableActivityHandler()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DisableActivityHandler"/> class.
        /// </summary>
        /// <param name="disabledActivitySources">The ActivitySource names (or globs) to disable.</param>
        [TestingOnly]
        internal DisableActivityHandler(string[] disabledActivitySources)
        {
            _disabledActivitySources = disabledActivitySources;
        }

        // Disabled sources don't get an ActivityListener at all
        public bool SampleActivities => false;

        public bool HandlesActivityStopped => false;

        public void ActivityStarted<T>(string sourceName, T activity)
            where T : IActivity5
        {
            // do nothing; this should not be called
        }

        public void LegacyActivityStarted<T>(string sourceName, T activity)
            where T : IActivity
        {
            // do nothing; this should not be called
        }

        public void ActivityStopped<T>(string sourceName, T activity, in ActivityStatus status)
            where T : IActivity5
        {
            // do nothing; this should not be called
        }

        public void LegacyActivityStopped<T>(string sourceName, T activity)
            where T : IActivity
        {
            // do nothing; this should not be called
        }

        /// <summary>
        /// Determines whether <see cref="DisableActivityHandler"/> will "listen" to <paramref name="sourceName"/>.
        /// <para>
        /// Note that "listen" in this case means that the created ActivityListener will not subscribe to the ActivitySource.
        /// </para>
        /// </summary>
        /// <returns><see langword="true"/> when the Tracer will disable the ActivitySource; otherwise <see langword="false"/></returns>
        public bool ShouldListenTo(string sourceName, string? version)
        {
            var disabledSources = _disabledSources ?? InitializeDisabledSources();
            if (disabledSources.DisableAll)
            {
                return true; // "*" was specified as a pattern, short circuit to disable all
            }

            foreach (var regex in disabledSources.Globs)
            {
                if (regex.IsMatch(sourceName))
                {
                    return true; // disable ActivitySource of "sourceName" from being listened to by the tracer
                }
            }

            // no sources were specified to be disabled, or this sourceName didn't match any of them
            return false; // sourceName will _not_ be disabled
        }

        private DisabledSources InitializeDisabledSources()
        {
            // Concurrent callers may both parse the setting, but they produce the same result, and only one is published
            var parsed = DisabledSources.Parse(_disabledActivitySources ?? Tracer.Instance.Settings.DisabledActivitySources);
            return Interlocked.CompareExchange(ref _disabledSources, parsed, null) ?? parsed;
        }

        private sealed class DisabledSources
        {
            private DisabledSources(bool disableAll, Regex[] globs)
            {
                DisableAll = disableAll;
                Globs = globs;
            }

            public bool DisableAll { get; }

            public Regex[] Globs { get; }

            public static DisabledSources Parse(string[]? toDisable)
            {
                if (toDisable is null || toDisable.Length == 0)
                {
                    return new(disableAll: false, []);
                }

                var globs = new List<Regex>(toDisable.Length);
                foreach (var disabledSourceNameGlob in toDisable)
                {
                    // HACK: using RegexBuilder here even though it isn't _really_ for this
                    var globRegex = RegexBuilder.Build(disabledSourceNameGlob, SamplingRulesFormat.Glob, RegexBuilder.DefaultTimeout);
                    // handle special case where a "*" pattern will be null
                    if (globRegex is null)
                    {
                        return new(disableAll: true, []);
                    }

                    globs.Add(globRegex);
                }

                return new(disableAll: false, globs.ToArray());
            }
        }
    }
}
