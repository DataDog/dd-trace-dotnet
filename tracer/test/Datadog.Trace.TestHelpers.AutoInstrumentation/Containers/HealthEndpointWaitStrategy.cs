// <copyright file="HealthEndpointWaitStrategy.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Net.Http;
using System.Threading.Tasks;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

/// <summary>
/// Waits until GET /health on the given container port succeeds. Unlike the built-in
/// HttpWaitStrategy, this treats a request timeout as "not ready" instead of failing the wait.
/// </summary>
internal sealed class HealthEndpointWaitStrategy : IWaitUntil
{
    private readonly int _port;

    public HealthEndpointWaitStrategy(int port)
    {
        _port = port;
    }

    public async Task<bool> UntilAsync(IContainer container)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        var healthEndpoint = new UriBuilder(
            Uri.UriSchemeHttp,
            container.Hostname,
            container.GetMappedPublicPort(_port),
            "/health").Uri;

        try
        {
            using var response = await client.GetAsync(healthEndpoint).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException)
        {
            // The emulators accept connections before the health endpoint is ready to respond.
            return false;
        }
    }
}
