// <copyright file="AgentlessEndpoint.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Datadog.Trace.Processors;
using Datadog.Trace.Util;

namespace Datadog.Trace.FeatureFlags.Agentless;

/// <summary>
/// The agentless endpoint, derived from the Datadog site or a custom base URL. A class rather
/// than a struct so that "no endpoint" is <c>null</c> instead of a default instance whose
/// non-nullable <see cref="Uri"/> is null; it is built once per process, so the allocation is free.
/// </summary>
internal sealed class AgentlessEndpoint
{
    /// <summary>
    /// Canonical rules-based server path, appended to the managed CDN host and to custom base
    /// URLs that only supply an origin.
    /// </summary>
    internal const string DefaultPath = "/api/v2/feature-flagging/config/rules-based/server";

    /// <summary>
    /// The prefix prepended to the site to form the managed CDN host.
    /// </summary>
    internal const string ManagedHostPrefix = "ufc-server.ff-cdn.";

    /// <summary>
    /// The query parameter carrying the environment to request configuration for. Added to the
    /// managed endpoint only.
    /// </summary>
    internal const string EnvParameterName = "dd_env";

    /// <summary>
    /// The longest request URL sent with a flag selection. Fastly answers longer URLs with 414 URI Too
    /// Long (https://docs.fastly.com/products/network-services-resource-limits).
    /// </summary>
    internal const int MaxRequestUrlBytes = 8192;

    /// <summary>
    /// The query parameter selecting UFCs that can contain dependent flag conditions.
    /// </summary>
    internal const string DependentFlagsParameterName = "cap_dependent-flags-variant-key";

    /// <summary>
    /// The complete dependent-flags capability query parameter.
    /// </summary>
    internal const string DependentFlagsParameter = DependentFlagsParameterName + "=v1";

    private AgentlessEndpoint(Uri uri, bool isManaged)
    {
        Uri = uri;
        IsManaged = isManaged;
    }

    /// <summary>
    /// Gets the endpoint URI, without the environment. Use <see cref="BuildRequestUri(string?, FlagSelection, out bool)"/> to get the
    /// URI to request.
    /// </summary>
    public Uri Uri { get; }

    /// <summary>
    /// Gets a value indicating whether this is the endpoint derived from the site. The API key is
    /// only sent there: a custom endpoint reports its own authentication failure rather than
    /// having the credential leaked to it.
    /// </summary>
    public bool IsManaged { get; }

    /// <summary>
    /// Builds the endpoint. Without a custom <paramref name="baseUrl"/> the managed Datadog CDN
    /// endpoint is derived from the (lowercased) site, so staging and government sites resolve
    /// with no allowlist, and is the only endpoint <c>dd_env</c> is added to. A custom base URL that
    /// is an origin receives the canonical path; one that carries a path is used verbatim.
    /// <para>
    /// The environment is not part of the endpoint: it can be changed in code while the application
    /// runs, so it is applied per request by <see cref="BuildRequestUri(string?, FlagSelection, out bool)"/> instead.
    /// </para>
    /// </summary>
    /// <param name="site">The Datadog site, for example <c>datadoghq.com</c>.</param>
    /// <param name="baseUrl">The configured endpoint override, or <c>null</c>.</param>
    /// <param name="endpoint">The resulting endpoint, or <c>null</c> when none could be built.</param>
    /// <param name="error">Why the configured base URL was rejected. Never contains the URL, which may carry credentials.</param>
    /// <returns><c>true</c> when an endpoint could be built.</returns>
    public static bool TryCreate(string? site, string? baseUrl, [NotNullWhen(true)] out AgentlessEndpoint? endpoint, out string? error)
    {
        endpoint = null;
        error = null;

        var configured = baseUrl?.Trim();
        if (StringUtil.IsNullOrEmpty(configured))
        {
            if (!TryNormalizeSite(site, out var normalizedSite, out error))
            {
                return false;
            }

            var managedHost = ManagedHostPrefix + normalizedSite;

            if (!Uri.TryCreate($"https://{managedHost}{DefaultPath}", UriKind.Absolute, out var managedUri))
            {
                error = "The configured Datadog site is not valid";
                return false;
            }

            endpoint = new AgentlessEndpoint(managedUri, isManaged: true);
            return true;
        }

        // Uri parsing rejects whitespace inside a host, but accepts it in a path or query, so a
        // URL carrying it there is malformed and has to be caught explicitly.
        foreach (var character in configured)
        {
            if (char.IsWhiteSpace(character))
            {
                error = "The configured Feature Flags agentless URL is not a valid URL";
                return false;
            }
        }

        if (!Uri.TryCreate(configured, UriKind.Absolute, out var custom) || StringUtil.IsNullOrEmpty(custom.Host))
        {
            error = "The configured Feature Flags agentless URL is not a valid absolute URL";
            return false;
        }

        // http is accepted for a custom endpoint only: pointing at one is an operator decision.
        if (custom.Scheme != Uri.UriSchemeHttps && custom.Scheme != Uri.UriSchemeHttp)
        {
            error = "The configured Feature Flags agentless URL must use HTTP or HTTPS";
            return false;
        }

        if (custom.AbsolutePath is "" or "/")
        {
            custom = new UriBuilder(custom) { Path = DefaultPath }.Uri;
        }

        endpoint = new AgentlessEndpoint(custom, isManaged: false);
        return true;
    }

    /// <summary>
    /// Validates and normalizes a Datadog site before it is appended to a managed hostname.
    /// Configuration and event delivery use this same method so credentials cannot be routed by
    /// two subtly different parsers.
    /// </summary>
    internal static bool TryNormalizeSite(string? site, out string normalizedSite, out string? error)
    {
        normalizedSite = string.Empty;
        error = null;

        var trimmedSite = site?.Trim();
        if (StringUtil.IsNullOrEmpty(trimmedSite))
        {
            error = "No Datadog site is configured";
            return false;
        }

        // The complete managed host must remain below the DNS limit once either the configuration
        // or event-intake prefix is applied.
        if (trimmedSite.Length > 230)
        {
            error = "The configured Datadog site is not valid";
            return false;
        }

        // Accept only DNS label characters before concatenating the site into a managed host.
        // Uri parsing alone accepts delimiters such as '@' that can redirect the API key to a
        // different host, as well as '/', '?', '#', and ':' that change the URL's meaning.
        var labelLength = 0;
        var previousWasHyphen = false;
        foreach (var character in trimmedSite)
        {
            if (character == '.')
            {
                if (labelLength == 0 || previousWasHyphen)
                {
                    error = "The configured Datadog site is not valid";
                    return false;
                }

                labelLength = 0;
                previousWasHyphen = false;
                continue;
            }

            if (character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                labelLength++;
                previousWasHyphen = false;
            }
            else if (character == '-' && labelLength > 0)
            {
                labelLength++;
                previousWasHyphen = true;
            }
            else
            {
                error = "The configured Datadog site is not valid";
                return false;
            }

            if (labelLength > 63)
            {
                error = "The configured Datadog site is not valid";
                return false;
            }
        }

        if (labelLength == 0 || previousWasHyphen)
        {
            error = "The configured Datadog site is not valid";
            return false;
        }

        normalizedSite = StringUtil.ToLowerInvariant(trimmedSite);
        return true;
    }

    /// <summary>
    /// Returns the environment that <see cref="BuildRequestUri(string?)"/> sends as <c>dd_env</c>, or
    /// <c>null</c> when none is sent: a configured base URL never carries one, and a value that
    /// normalizes to nothing is treated as no environment at all.
    /// </summary>
    /// <param name="env">The current environment, or <c>null</c> when none is configured.</param>
    /// <returns>The normalized environment, or <c>null</c>.</returns>
    public string? RequestEnvironment(string? env)
    {
        if (!IsManaged)
        {
            return null;
        }

        // Normalized the same way the tracer normalizes it before tagging spans, so that flag
        // targeting and span tags agree on what the environment is. It also bounds the value at 200
        // characters, which keeps a misconfigured environment from producing an unusable URL.
        var normalized = TraceUtil.NormalizeTag(env);
        return StringUtil.IsNullOrEmpty(normalized) ? null : normalized;
    }

    /// <summary>
    /// Returns the URI to request configuration for <paramref name="env"/>. The environment is
    /// added as a query parameter rather than baked into the endpoint, because it can change while
    /// the application runs.
    /// <para>
    /// A configured base URL retains its existing query parameters, which may hold credentials,
    /// routing, or a scope of its own. Only the managed endpoint carries <c>dd_env</c>, which
    /// matches the other tracers.
    /// </para>
    /// </summary>
    /// <param name="env">The current environment, or <c>null</c> when none is configured.</param>
    /// <returns>The URI to request.</returns>
    public Uri BuildRequestUri(string? env)
        => BuildRequestUri(env, FeatureFlagsEvaluator.GetCapabilities());

    internal Uri BuildRequestUri(string? env, IReadOnlyCollection<string> evaluatorCapabilities)
    {
        var normalized = RequestEnvironment(env);
        var supportsDependentFlags = FeatureFlagCapabilities.SupportsDependentFlags(evaluatorCapabilities);
        if (!supportsDependentFlags && normalized is null)
        {
            return Uri;
        }

        var query = supportsDependentFlags
                        ? AddOrReplaceDependentFlagsParameter(Uri.Query)
                        : Uri.Query.Length > 0
                            ? Uri.Query.Substring(1)
                            : string.Empty;

        if (normalized is not null)
        {
            if (query.Length > 0)
            {
                query += "&";
            }

            query += EnvParameterName + "=" + Uri.EscapeDataString(normalized);
        }

        // AddOrReplaceDependentFlagsParameter removes only the query delimiter. Any leading '?'
        // that remains is query data and must be preserved on every supported runtime.
        return new Uri(Uri.GetLeftPart(UriPartial.Path) + "?" + query + Uri.Fragment);
    }

    /// <summary>
    /// Returns the URI to request configuration for <paramref name="env"/> and the flag selection,
    /// whose parameters follow the existing query, a configured base URL's included. When they would
    /// make the URL longer than <see cref="MaxRequestUrlBytes"/>, the URI is returned without them.
    /// </summary>
    /// <param name="env">The current environment, or <c>null</c> when none is configured.</param>
    /// <param name="selection">The claimed flag selection.</param>
    /// <param name="selectionOmitted">Whether the selection was left out because the URL would be too long with it.</param>
    /// <returns>The URI to request.</returns>
    public Uri BuildRequestUri(string? env, FlagSelection selection, out bool selectionOmitted)
        => BuildRequestUri(env, selection, FeatureFlagsEvaluator.GetCapabilities(), out selectionOmitted);

    internal Uri BuildRequestUri(string? env, FlagSelection selection, IReadOnlyCollection<string> evaluatorCapabilities, out bool selectionOmitted)
    {
        selectionOmitted = false;
        var uri = BuildRequestUri(env, evaluatorCapabilities);
        if (!selection.HasValues)
        {
            return uri;
        }

        // The whole URL string after percent-encoding is measured, as the browser SDK does
        // (https://github.com/DataDog/openfeature-js-client/blob/main/packages/browser/src/transport/flagSelection.ts).
        var withSelection = AppendQuery(uri, selection.ToQuery());
        if (Encoding.UTF8.GetByteCount(withSelection.AbsoluteUri) > MaxRequestUrlBytes)
        {
            selectionOmitted = true;
            return uri;
        }

        return withSelection;
    }

    private static Uri AppendQuery(Uri uri, string parameters)
    {
        // Built as a string rather than with UriBuilder, whose Query setter adds a "?" on .NET Framework
        // but not on .NET Core when the value already starts with one, so a query whose data starts
        // with "?" would lose it. A URL ending in a bare "?" reports a query of "?".
        var separator = uri.Query.Length switch
        {
            0 => "?",
            1 => string.Empty,
            _ => "&",
        };

        return new Uri(uri.GetLeftPart(UriPartial.Query) + separator + parameters + uri.Fragment);
    }

    private static string AddOrReplaceDependentFlagsParameter(string query)
    {
        var queryStart = query.Length > 0 && query[0] == '?' ? 1 : 0;
        if (queryStart == query.Length)
        {
            return DependentFlagsParameter;
        }

        var result = new StringBuilder(query.Length - queryStart + DependentFlagsParameter.Length + 1);
        var segmentStart = queryStart;
        var replaced = false;
        var hasRetainedSegment = false;
        while (segmentStart <= query.Length)
        {
            var segmentEnd = query.IndexOf('&', segmentStart);
            if (segmentEnd < 0)
            {
                segmentEnd = query.Length;
            }

            var equals = query.IndexOf('=', segmentStart, segmentEnd - segmentStart);
            var nameEnd = equals < 0 ? segmentEnd : equals;
            var isDependentFlagsParameter = IsDependentFlagsParameter(query, segmentStart, nameEnd - segmentStart);
            if (!isDependentFlagsParameter || !replaced)
            {
                if (hasRetainedSegment)
                {
                    result.Append('&');
                }

                if (isDependentFlagsParameter)
                {
                    result.Append(DependentFlagsParameter);
                    replaced = true;
                }
                else
                {
                    result.Append(query, segmentStart, segmentEnd - segmentStart);
                }

                hasRetainedSegment = true;
            }

            if (segmentEnd == query.Length)
            {
                break;
            }

            segmentStart = segmentEnd + 1;
        }

        if (!replaced)
        {
            if (query[query.Length - 1] != '&')
            {
                result.Append('&');
            }

            result.Append(DependentFlagsParameter);
        }

        return result.ToString();
    }

    private static bool IsDependentFlagsParameter(string query, int nameStart, int nameLength)
    {
        if (nameLength == DependentFlagsParameterName.Length
         && string.CompareOrdinal(query, nameStart, DependentFlagsParameterName, 0, nameLength) == 0)
        {
            return true;
        }

        if (query.IndexOf('%', nameStart, nameLength) < 0)
        {
            return false;
        }

        try
        {
            return string.Equals(
                Uri.UnescapeDataString(query.Substring(nameStart, nameLength)),
                DependentFlagsParameterName,
                StringComparison.Ordinal);
        }
        catch (UriFormatException)
        {
            // Preserve malformed custom query segments instead of rejecting the configured URL.
            return false;
        }
    }
}
