// <copyright file="TraceAttribute.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System;

namespace Datadog.Trace.Annotations
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal sealed class TraceAttribute : Attribute
    {
        public string OperationName { get; set; }

        public string ResourceName { get; set; }
    }
}
