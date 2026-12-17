// <copyright file="TestingAndPrivateOnlyAttribute.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Diagnostics;

namespace SupportedVersions;

// Nuke's Docker build context contains only the build project, so it cannot link the tracer's attribute source.
[Conditional("DEBUG")]
[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestingAndPrivateOnlyAttribute : Attribute
{
}
