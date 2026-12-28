// <copyright file="SocketHandlerRequestFactory.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#if NET5_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.Net.Http;

namespace Datadog.Trace.Agent.Transports
{
    internal sealed class SocketHandlerRequestFactory : HttpClientRequestFactory
    {
        private readonly IStreamFactory _streamFactory;

        public SocketHandlerRequestFactory(IStreamFactory streamFactory, KeyValuePair<string, string>[] defaultHeaders, Uri baseEndpoint, TimeSpan? timeout = null, bool allowAutoRedirect = true)
            : base(
                // HttpClient requires a "valid" host header, and will only accept http:// or https:// schemes
                // The host part of the endpoint is irrelevant, as we're using the UDS socket/named pipe
                // See also HttpStreamRequestFactory
                baseEndpoint: baseEndpoint,
                defaultHeaders: defaultHeaders,
                timeout: timeout,
                handler: new SocketsHttpHandler
                {
                    AllowAutoRedirect = allowAutoRedirect,
                    // Connections always use the stream factory and should ignore proxy settings, so that a proxy
                    // doesn't change the HTTP message (e.g. requests using the absolute URI form, or HTTP/2
                    // requests sending a CONNECT request)
                    UseProxy = false,
                    ConnectCallback = async (_, token) => await streamFactory.GetBidirectionalStreamAsync(token).ConfigureAwait(false)
                })
        {
            _streamFactory = streamFactory;
        }

        public override string Info(Uri endpoint)
        {
            return $"{base.Info(endpoint)} to {_streamFactory.Info()}";
        }
    }
}
#endif
