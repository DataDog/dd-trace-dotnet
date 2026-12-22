// <copyright file="HttpTransportTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Web;
using FluentAssertions;
#if NETCOREAPP
using Datadog.Trace.Security.Unit.Tests.Utils;
using Microsoft.AspNetCore.Http;
#endif
using Moq;
using Xunit;
using static Datadog.Trace.AppSec.Coordinator.SecurityCoordinator;

namespace Datadog.Trace.Security.Unit.Tests;

public class HttpTransportTests
{
    [Fact]
    public void Given_http_transport()
    {
        // Arrange
        var httpContext = CreateContext();
        var transport = new HttpTransport(httpContext);
        transport.IsBlocked.Should().BeFalse();
        transport.MarkBlocked();
        transport.IsBlocked.Should().BeTrue();
    }

#if NETCOREAPP
    [Fact]
    public void GivenAContextWhoseResponseIsDisposed_WhenTheStatusCodeIsRead_ThenItIsUnknown()
    {
        var context = new Mock<HttpContext>();
        context.Setup(c => c.Response.StatusCode).Throws(new ObjectDisposedException(nameof(HttpContext)));
        var transport = new HttpTransport(context.Object);

        // null, not 0: a status of 0 would stop ApiSecurity from falling back to the span's status
        transport.StatusCode.Should().BeNull();
        transport.IsHttpContextDisposed.Should().BeTrue();
    }

    [Fact]
    public void GivenAContextWhoseRequestIsDisposed_WhenTheRequestHeadersAreRead_ThenThereAreNone()
    {
        var context = new Mock<HttpContext>();
        context.Setup(c => c.Request.Headers).Throws(new ObjectDisposedException(nameof(HttpContext)));
        var transport = new HttpTransport(context.Object);

        transport.GetRequestHeaders().Should().BeNull();
        transport.IsHttpContextDisposed.Should().BeTrue();
    }

    [Fact]
    public void GivenAContextFoundDisposed_WhenOtherMembersAreRead_ThenTheContextIsNotTouchedAgain()
    {
        var context = new Mock<HttpContext>();
        context.Setup(c => c.Items).Throws(new NullReferenceException());
        var transport = new HttpTransport(context.Object);
        transport.IsBlocked.Should().BeFalse();

        transport.StatusCode.Should().BeNull();
        transport.RouteData.Should().BeNull();
        transport.GetRequestHeaders().Should().BeNull();

        context.VerifyGet(c => c.Response, Times.Never());
        context.VerifyGet(c => c.Request, Times.Never());
        context.VerifyGet(c => c.Features, Times.Never());
    }

    [Theory]
    [InlineData(RouteDataFailure.ContextDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupDisposed)]
    [InlineData(RouteDataFailure.FeatureLookupUninitialized)]
    public void GivenARecycledContext_WhenTheRouteDataIsRead_ThenNoExceptionEscapes(RouteDataFailure failure)
    {
        var transport = new HttpTransport(RecycledHttpContext.Create(failure));

        var read = () => transport.RouteData;

        read.Should().NotThrow().Which.Should().BeNull();
    }
#endif

    private HttpContext CreateContext()
    {
#if NETCOREAPP
        var contextMock = new Mock<HttpContext>();
        contextMock.SetupGet(c => c.Items).Returns(new Dictionary<object, object>());
        return contextMock.Object;
#else
        var request = new HttpRequest("file", "http://localhost/benchmarks", "data=param");
        var response = new HttpResponse(new StringWriter());
        var context = new HttpContext(request, response);
        return context;
#endif
    }
}
