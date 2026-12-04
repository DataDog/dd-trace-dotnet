// <copyright file="Status.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;

namespace Datadog.Trace.OpenTelemetry.Traces;

/// <summary>
/// Span execution status.
/// Maps 1:1 with <c>OpenTelemetry.Trace.Status</c>.
/// </summary>
internal readonly struct Status : IEquatable<Status>
{
    /// <summary>
    /// The operation has been validated by an Application developer or Operator to have completed successfully.
    /// </summary>
    public static readonly Status Ok = new(StatusCode.Ok);

    /// <summary>
    /// The default status.
    /// </summary>
    public static readonly Status Unset = new(StatusCode.Unset);

    /// <summary>
    /// The operation contains an error.
    /// </summary>
    public static readonly Status Error = new(StatusCode.Error);

    internal Status(StatusCode statusCode, string? description = null)
    {
        StatusCode = statusCode;
        Description = statusCode == StatusCode.Error ? description : null;
    }

    /// <summary>
    /// Gets the canonical code from this status.
    /// </summary>
    public StatusCode StatusCode { get; }

    /// <summary>
    /// Gets the status description.
    /// </summary>
    public string? Description { get; }

    /// <summary>
    /// Compare two <see cref="Status"/> for equality.
    /// </summary>
    /// <param name="status1">First Status to compare.</param>
    /// <param name="status2">Second Status to compare.</param>
    /// <returns><c>true</c> if the two <see cref="Status"/> values are equal; otherwise, <c>false</c>.</returns>
    public static bool operator ==(Status status1, Status status2) => status1.Equals(status2);

    /// <summary>
    /// Compare two <see cref="Status"/> for not equality.
    /// </summary>
    /// <param name="status1">First Status to compare.</param>
    /// <param name="status2">Second Status to compare.</param>
    /// <returns><c>true</c> if the two <see cref="Status"/> values are not equal; otherwise, <c>false</c>.</returns>
    public static bool operator !=(Status status1, Status status2) => !status1.Equals(status2);

    /// <summary>
    /// Returns a new instance of a status with the description populated.
    /// </summary>
    /// <remarks>
    /// Note: Description is only valid for <see cref="StatusCode.Error"/>; for other status codes
    /// the current status is returned unchanged.
    /// </remarks>
    /// <param name="description">Description of the status.</param>
    /// <returns>New instance of the status class with the populated description.</returns>
    public Status WithDescription(string? description)
    {
        if (StatusCode != StatusCode.Error || Description == description)
        {
            return this;
        }

        return new Status(StatusCode, description);
    }

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is Status other && Equals(other);

    /// <inheritdoc/>
    public bool Equals(Status other) =>
        StatusCode == other.StatusCode &&
        Description == other.Description;

    /// <inheritdoc/>
    public override int GetHashCode()
    {
#if NETCOREAPP3_1_OR_GREATER
        return HashCode.Combine(StatusCode, Description);
#else
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + StatusCode.GetHashCode();
            if (Description is not null)
            {
                hash = (hash * 31) + Description.GetHashCode();
            }

            return hash;
        }
#endif
    }

    /// <inheritdoc/>
    public override string ToString() => $"Status{{StatusCode={StatusCode}, Description={Description}}}";
}
