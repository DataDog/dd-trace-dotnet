// <copyright file="ExceptionSnapshotSerializerFieldsAndPropsSelector.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace Datadog.Trace.Debugger.Snapshots
{
    internal sealed class ExceptionSnapshotSerializerFieldsAndPropsSelector : SnapshotSerializerFieldsAndPropsSelector
    {
        private static readonly MemberInfo[] Members = GetProperties(
            nameof(Exception.StackTrace),
            nameof(Exception.Message),
            nameof(Exception.InnerException),
            nameof(Exception.HResult),
            nameof(Exception.HelpLink),
            nameof(Exception.Source));

        // Message, StackTrace, Source and HelpLink are virtual. When their getters could run customer code, the message
        // is read from its field and the other three are left out.
        private static readonly MemberInfo[] NonVirtualMembers = Redaction.ExceptionMessageField is { } messageField
            ? [.. GetProperties(nameof(Exception.InnerException), nameof(Exception.HResult)), messageField]
            : GetProperties(nameof(Exception.InnerException), nameof(Exception.HResult));

        internal override bool IsApplicable(Type type)
        {
            return typeof(Exception).IsAssignableFrom(type);
        }

        internal override IEnumerable<MemberInfo> GetFieldsAndProps(
            Type type,
            object source,
            CancellationTokenSource cts)
        {
            var members = source is Exception exception && Redaction.CanCallExceptionMembers(exception) ? Members : NonVirtualMembers;

            // Remove the fields declared on System.Exception - they are not interesting.
            var fields = base.GetFieldsAndProps(type, source, cts)
                             .Where(b => b.DeclaringType != typeof(Exception));

            return members.Concat(fields);
        }

        private static MemberInfo[] GetProperties(params string[] names)
        {
            return typeof(Exception).GetProperties().Where(p => names.Contains(p.Name)).ToArray<MemberInfo>();
        }
    }
}
