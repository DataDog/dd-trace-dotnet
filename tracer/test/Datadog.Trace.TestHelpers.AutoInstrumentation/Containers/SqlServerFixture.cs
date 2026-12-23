// <copyright file="SqlServerFixture.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Testcontainers.MsSql;

namespace Datadog.Trace.TestHelpers.AutoInstrumentation.Containers;

public class SqlServerFixture : ContainerFixture
{
    private const int SqlServerPort = 1433;
    private const string Password = "Strong!Passw0rd";
    private const string SqlServerImage = "mcr.microsoft.com/mssql/server:latest@sha256:2cd0aec4a3bfc3cf9205bed3f7922f4c6208f7c767dc62edcee308d0fd7d56d0";
    private const string AzureSqlEdgeImage = "mcr.microsoft.com/azure-sql-edge:latest@sha256:902628a8be89e35dfb7895ca31d602974c7bafde4d583a0d0873844feb1c42cf";

    private string? _connectionString;

    public string? HostAndPort { get; private set; }

    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        if (_connectionString is not null)
        {
            yield return new("SQLSERVER_CONNECTION_STRING", _connectionString);
        }
    }

    protected override async Task InitializeResources(Action<string, object> registerResource)
    {
        var connectionString = Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(connectionString))
        {
            _connectionString = connectionString;
            HostAndPort = GetHost(connectionString);
            return;
        }

        // Windows provides LocalDB.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        IContainer container;
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            // mssql/server has no native arm64 image. Azure SQL Edge does not include the sqlcmd binary
            // used by MsSqlBuilder's readiness check, so wait for a log message instead. "Ready for client
            // connections" is logged while msdb and model are still upgrading, and logins fail with error 18456
            // until "Recovery is complete". Explicitly bound the wait because Testcontainers defaults to one hour.
            container = new ContainerBuilder(AzureSqlEdgeImage)
                       .WithLogger(Logger)
                       .WithPortBinding(SqlServerPort, true)
                       .WithEnvironment("ACCEPT_EULA", "Y")
                       .WithEnvironment("MSSQL_SA_PASSWORD", Password)
                       .WithWaitStrategy(
                            Wait.ForUnixContainer()
                                .UntilMessageIsLogged(
                                     "Recovery is complete",
                                     strategy => strategy.WithTimeout(TimeSpan.FromMinutes(2))))
                       .Build();
        }
        else
        {
            container = new MsSqlBuilder(SqlServerImage)
                       .WithLogger(Logger)
                       .WithPassword(Password)
                       .Build();
        }

        registerResource("container", container);
        await StartContainerAsync(container).ConfigureAwait(false);

        HostAndPort = $"{container.Hostname},{container.GetMappedPublicPort(SqlServerPort)}";
        _connectionString = $"Server={HostAndPort};User=sa;Password={Password};TrustServerCertificate=True";
    }

    private static string? GetHost(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (var name in new[] { "Server", "Data Source", "DataSource", "Network Address", "NetworkAddress", "Address", "Addr", "Host", "Hostname", "Host Name" })
        {
            if (builder.TryGetValue(name, out var value) && value is string host)
            {
                return host;
            }
        }

        return null;
    }
}
