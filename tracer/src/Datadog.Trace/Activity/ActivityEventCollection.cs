// <copyright file="ActivityEventCollection.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity
{
    /// <summary>
    /// Provides a live, zero-copy <see cref="IReadOnlyCollection{T}"/> view over an underlying
    /// <see cref="IActivity5.Events"/> sequence without duplicating event storage.
    /// </summary>
    internal sealed class ActivityEventCollection : IReadOnlyCollection<SpanEvent>
    {
        private readonly ActivityBackingStore _backingStore;

        internal ActivityEventCollection(ActivityBackingStore backingStore)
        {
            _backingStore = backingStore;
        }

        public int Count
        {
            get
            {
                var activity = _backingStore.TryGetActivity();
                if (activity is null)
                {
                    return 0;
                }

                var events = activity.Events;
                if (!ActivityBackedFactory.HasEvents(events))
                {
                    return 0;
                }

                if (events is ICollection collection)
                {
                    return collection.Count;
                }

                var enumerator = events.GetEnumerator();
                try
                {
                    var count = 0;
                    while (enumerator.MoveNext())
                    {
                        count++;
                    }

                    return count;
                }
                finally
                {
                    (enumerator as IDisposable)?.Dispose();
                }
            }
        }

        public IEnumerator<SpanEvent> GetEnumerator()
        {
            var activity = _backingStore.TryGetActivity();
            if (activity is null)
            {
                yield break;
            }

            var events = activity.Events;
            if (!ActivityBackedFactory.HasEvents(events))
            {
                yield break;
            }

            foreach (var item in events)
            {
                if (item is null || !item.TryDuckCast<ActivityEvent>(out var activityEvent))
                {
                    continue;
                }

                List<KeyValuePair<string, object>>? attributes = null;
                if (activityEvent.Tags is not null)
                {
                    foreach (var tag in activityEvent.Tags)
                    {
                        if (tag.Key is not null && tag.Value is not null)
                        {
                            (attributes ??= []).Add(new KeyValuePair<string, object>(tag.Key, tag.Value));
                        }
                    }
                }

                yield return new SpanEvent(activityEvent.Name, activityEvent.Timestamp, attributes);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
