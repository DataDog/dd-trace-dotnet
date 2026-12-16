// <copyright file="AspNetCoreNormalizedRoute.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if !NETFRAMEWORK
#nullable enable

using System.Collections;
using System.Collections.Generic;
using Datadog.Trace.DiagnosticListeners;
using Datadog.Trace.DuckTyping;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;

namespace Datadog.Trace.AppSec.ApiSec;

/// <summary>
/// Builds the API Security normalized route of an ASP.NET Core request from the structure of the matched route.
/// </summary>
internal static class AspNetCoreNormalizedRoute
{
    /// <summary>
    /// Gets the normalized route of an endpoint routing route.
    /// </summary>
    /// <param name="routePatternObject">The Microsoft.AspNetCore.Routing.Patterns.RoutePattern of the endpoint</param>
    /// <param name="routeValues">The route values matched for the request</param>
    /// <param name="pathBase">The request PathBase</param>
    /// <param name="requestPath">The request Path, relative to <paramref name="pathBase"/></param>
    /// <returns>The normalized route, or null when the route has no text</returns>
    public static string? FromRoutePattern(object routePatternObject, RouteValueDictionary routeValues, string? pathBase, string? requestPath)
    {
        var routePattern = routePatternObject.DuckCast<RoutePatternStruct>();
        if (routePattern.RawText is null)
        {
            return null;
        }

        var builder = NormalizedRouteBuilder.Create(pathBase, requestPath);
        foreach (var pathSegment in routePattern.PathSegments)
        {
            builder.StartSegment();
            foreach (var part in pathSegment.DuckCast<AspNetCoreDiagnosticObserver.RoutePatternPathSegmentStruct>().Parts)
            {
                if (part.TryDuckCast(out AspNetCoreDiagnosticObserver.RoutePatternContentPartStruct contentPart))
                {
                    if (contentPart.IsSeparator)
                    {
                        builder.AddSeparator(contentPart.Content);
                    }
                    else
                    {
                        builder.AddStaticText(contentPart.Content);
                    }
                }
                else if (part.TryDuckCast(out AspNetCoreDiagnosticObserver.RoutePatternParameterPartStruct parameter))
                {
                    var name = parameter.Name;
                    routeValues.TryGetValue(name, out var value);
                    builder.AddParameter(
                        name,
                        value,
                        parameter.IsOptional,
                        parameter.IsCatchAll,
                        hasDefault: routePattern.Defaults?.ContainsKey(name) == true);
                }
            }

            builder.EndSegment();
        }

        return builder.Complete(routePattern.RawText);
    }

    /// <summary>
    /// Gets the normalized route of an MVC route without endpoint routing.
    /// </summary>
    /// <param name="routeTemplate">The attribute or conventional route template</param>
    /// <param name="routeValues">The route values matched for the request</param>
    /// <param name="routeDefaults">The defaults of a conventional route, declared outside the template</param>
    /// <param name="pathBase">The request PathBase</param>
    /// <param name="requestPath">The request Path, relative to <paramref name="pathBase"/></param>
    /// <returns>The normalized route, or null when the route has no text</returns>
    public static string? FromRouteTemplate(RouteTemplate routeTemplate, RouteValueDictionary routeValues, RouteValueDictionary? routeDefaults, string? pathBase, string? requestPath)
    {
        if (routeTemplate.TemplateText is null)
        {
            return null;
        }

        var builder = NormalizedRouteBuilder.Create(pathBase, requestPath);
        foreach (var segment in routeTemplate.Segments)
        {
            builder.StartSegment();
            foreach (var part in segment.Parts)
            {
                if (!part.IsParameter)
                {
                    if (part.IsOptionalSeperator)
                    {
                        builder.AddSeparator(part.Text);
                    }
                    else
                    {
                        builder.AddStaticText(part.Text);
                    }
                }
                else
                {
                    var name = part.Name;
                    routeValues.TryGetValue(name, out var value);
                    builder.AddParameter(
                        name,
                        value,
                        part.IsOptional,
                        part.IsCatchAll,
                        hasDefault: part.DefaultValue is not null || routeDefaults?.ContainsKey(name) == true);
                }
            }

            builder.EndSegment();
        }

        return builder.Complete(routeTemplate.TemplateText);
    }

    /// <summary>
    /// RoutePattern for duck typing, with the defaults that only the normalized route needs
    /// </summary>
    [DuckCopy]
    internal struct RoutePatternStruct
    {
        public IEnumerable PathSegments;

        public string? RawText;

        /// <summary>
        /// Gets the RoutePattern.Defaults, including the inline defaults of the parameters
        /// </summary>
        public IReadOnlyDictionary<string, object?>? Defaults;
    }
}
#endif
