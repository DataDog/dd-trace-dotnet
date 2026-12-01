// <copyright file="IActivity5.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System.Collections;
using System.Collections.Generic;
using Datadog.Trace.DuckTyping;

namespace Datadog.Trace.Activity.DuckTypes
{
    internal interface IActivity5 : IActivity
    {
        string DisplayName { get; set; }

        bool IsAllDataRequested { get; set; }

        ActivityKind Kind { get; set; }

        IEnumerable<KeyValuePair<string, object?>> TagObjects { get; }

        ActivitySource Source { get; }

        IEnumerable Events { get; }

        /// <summary>
        /// Gets the list of all <see cref="IActivityLink" /> objects attached to this Activity object.
        /// If there is no any <see cref="IActivityLink" /> object attached to the Activity object, Links will return empty list.
        /// </summary>
        IEnumerable Links { get; }

        /// <summary>
        /// Gets or sets the private dictionary backing <see cref="GetCustomProperty"/> and <see cref="SetCustomProperty"/>.
        /// We install a <see cref="Handlers.ActivityScopeHolder"/> here to store the Activity's scope.
        /// </summary>
        [DuckField(Name = "_customProperties", FallbackToBaseTypes = true)]
        object? CustomProperties { get; set; }

        object AddTag(string key, object value);

        object? GetCustomProperty(string propertyName);

        void SetCustomProperty(string propertyName, object? propertyValue);
    }
}
