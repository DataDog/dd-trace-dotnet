// <copyright file="RecycledHttpContext.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable
#if NETCOREAPP
using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Moq;

namespace Datadog.Trace.Security.Unit.Tests.Utils;

public enum RouteDataFailure
{
    /// <summary>DefaultHttpContext.ThrowContextDisposed</summary>
    ContextDisposed,

    /// <summary>FeatureReferences.ThrowContextDisposed</summary>
    FeatureLookupDisposed,

    /// <summary>FeatureReferences.UpdateCached / DefaultHttpRequest.get_RouteValues</summary>
    FeatureLookupUninitialized,
}

/// <summary>
/// An HttpContext that ASP.NET Core has disposed or recycled, as seen when reading its route data.
/// </summary>
internal static class RecycledHttpContext
{
    public static HttpContext Create(RouteDataFailure failure)
    {
        // only the route data fails, as when the context is recycled between two reads of the same RunWaf
        var context = new Mock<HttpContext>();
        var response = new Mock<HttpResponse>();
        response.Setup(r => r.StatusCode).Returns(200);
        context.Setup(c => c.Response).Returns(response.Object);
        context.Setup(c => c.Items).Returns(new Dictionary<object, object>());

        if (failure == RouteDataFailure.ContextDisposed)
        {
            context.Setup(c => c.Features).Throws(new ObjectDisposedException(nameof(HttpContext)));
            return context.Object;
        }

        Exception exception = failure == RouteDataFailure.FeatureLookupDisposed ? new ObjectDisposedException(nameof(IFeatureCollection)) : new NullReferenceException();
        var features = new Mock<IFeatureCollection>();
        features.Setup(f => f[typeof(IRoutingFeature)]).Throws(exception);
        // GetRouteData uses the indexer in Routing.Abstractions 2.x and Get<T> in the 3.0+ shared framework
        features.Setup(f => f.Get<IRoutingFeature>()).Throws(exception);
        context.Setup(c => c.Features).Returns(features.Object);
        return context.Object;
    }
}
#endif
