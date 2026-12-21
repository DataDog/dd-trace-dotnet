// <copyright file="AzureFunctionsMessagingTriggerTests.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

// Unlike the other Azure Functions tests (which only run in the Windows-only
// integration_tests_azure_functions stage), these run on Linux in the DockerTest group 2 job,
// because they need the Service Bus/Event Hubs/Azurite emulators from docker-compose. That job
// passes an explicit --filter, which bypasses the default (Category!=AzureFunctions) exclusion,
// so the framework upper bound has to be expressed here instead. Keep it in sync with the
// TargetFrameworks of Samples.AzureFunctions.V4Isolated.Messaging: Azure Functions doesn't
// support .NET 11 yet, so the sample isn't built for it, and there's nothing for `func` to start.
#if NET6_0_OR_GREATER && !NET11_0_OR_GREATER

using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;
using Datadog.Trace.ClrProfiler.IntegrationTests.Azure;
using Datadog.Trace.Configuration;
using Datadog.Trace.TestHelpers;
using FluentAssertions;
using VerifyTests;
using VerifyXunit;
using Xunit;
using Xunit.Abstractions;

namespace Datadog.Trace.ClrProfiler.IntegrationTests;

[UsesVerify]
[Collection(AzureMessagingEmulatorTestsCollection.Name)]
[Trait("Category", "EndToEnd")]
[Trait("Category", "AzureFunctions")]
[Trait("RequiresDockerDependency", "true")]
[Trait("DockerGroup", "2")]
[Trait("Area", "AzureFunctions")]
[Trait("Category", "ArmUnsupported")]
public class AzureFunctionsMessagingTriggerTests : AzureFunctionsTests
{
    private const string ServiceBusQueueName = "samples-azureservicebus-queue";
    private const string EventHubName = "samples-eventhubs-hub";
    private const string EventHubConsumerGroup = "cg1";
    private const string TestIdEnvironmentVariable = "DD_AZURE_FUNCTIONS_MESSAGING_TEST_ID";
    private const string TestModeEnvironmentVariable = "DD_AZURE_FUNCTIONS_MESSAGING_TEST_MODE";
    private const string EventGridFunctionsTopicEndpointEnvironmentVariable = "EVENTGRID_AZURE_FUNCTIONS_TOPIC_ENDPOINT";
    private const string LocalServiceBusConnectionString = "Endpoint=sb://localhost:5672;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    private const string LocalEventHubsConnectionString = "Endpoint=sb://localhost:5673;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    private const string AzuriteAccountKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    public AzureFunctionsMessagingTriggerTests(ITestOutputHelper output)
        : base("AzureFunctions.V4Isolated.Messaging", output)
    {
        SetEnvironmentVariable("FUNCTIONS_WORKER_RUNTIME", "dotnet-isolated");
        SetEnvironmentVariable("FUNCTIONS_EXTENSION_VERSION", "~4");
        SetEnvironmentVariable("WEBSITE_SITE_NAME", nameof(AzureFunctionsMessagingTriggerTests));
        SetEnvironmentVariable("ASB_CONNECTION_STRING", GetServiceBusConnectionString());
        SetEnvironmentVariable("EVENTHUBS_CONNECTION_STRING", GetEventHubsConnectionString());
        SetEnvironmentVariable("EVENTGRID_TOPIC_ENDPOINT", GetEventGridTopicEndpoint());
        SetEnvironmentVariable("EVENTGRID_TOPIC_KEY", "test-key");
        SetEnvironmentVariable("AzureWebJobsStorage", GetAzuriteConnectionString());
        // Without the linked producer's decision, the local sampler would drop the receive trace under these rules.
        var receiveSamplingRules =
            """
            [
                {"name":"azure_servicebus.receive","sample_rate":0},
                {"name":"azure_eventhubs.receive","sample_rate":0},
                {"name":"azure_eventgrid.receive","sample_rate":0}
            ]
            """;
        SetEnvironmentVariable(ConfigurationKeys.CustomSamplingRules, receiveSamplingRules);
        // Exclude the Event Grid emulator endpoint from HTTP client tracing to avoid an extra http.request span.
        SetEnvironmentVariable(
            "DD_TRACE_HTTP_CLIENT_EXCLUDED_URL_SUBSTRINGS",
            ImmutableAzureAppServiceSettings.DefaultHttpClientExclusions + ", devstoreaccount1/azure-webjobs-hosts, samples-azure-functions-eventgrid-topic/api/events");
    }

    private static int ExpectedFuncKillExitCode
        => EnvironmentTools.IsWindows() ? -1 : 137;

    [SkippableFact]
    public async Task ServiceBusTrigger_SubmitsTrace()
    {
        Skip.If(EnvironmentHelper.IsAlpine(), "Azure Functions Core Tools are not installed in the Alpine integration test image.");

        var testId = CreateTestId();
        SetEnvironmentVariable(TestModeEnvironmentVariable, "ServiceBus");
        SetEnvironmentVariable(TestIdEnvironmentVariable, testId);
        SetEnvironmentVariable("AzureFunctionsWebHost__hostid", CreateHostId(testId));
        SetEnvironmentVariable("AzureWebJobs.ServiceBusTrigger.Disabled", "false");
        SetEnvironmentVariable("AzureWebJobs.EventHubTrigger.Disabled", "true");
        SetEnvironmentVariable("AzureWebJobs.EventGridTrigger.Disabled", "true");

        await using (var client = new ServiceBusClient(GetServiceBusConnectionString()))
        await using (var receiver = client.CreateReceiver(ServiceBusQueueName))
        {
            await PurgeQueue(receiver);
        }

        using var agent = EnvironmentHelper.GetMockAgent(useTelemetry: true);
        using (await RunAzureFunctionAndWaitForExit(
                   agent,
                   seedAsync: () => SeedViaHttpAsync("seed/servicebus"),
                   expectedExitCode: ExpectedFuncKillExitCode,
                   workerSpanPredicate: s => s.Name == "azure_functions.invoke" && s.Resource == "ServiceBus ServiceBusTrigger"))
        {
            // Wait for at least 7 spans (1 health-check ping + 6 meaningful).
            var allSpans = await agent.WaitForSpansAsync(7, timeoutInMilliseconds: 30000, returnAllOperations: true);
            var filteredSpans = allSpans.Where(s => s.Resource != "GET /admin/host/ping").ToImmutableList();
            var manualSpan = filteredSpans.FirstOrDefault(s => s.Name == "Manual inside ServiceBusTrigger");
            var sendSpan = filteredSpans.FirstOrDefault(s => s.Name == "azure_servicebus.send");
            var spans = filteredSpans
                        .Where(s => s.TraceId == manualSpan?.TraceId || s.TraceId == sendSpan?.TraceId)
                        .ToImmutableList();
            var settings = GetMessagingTriggerSettings();
            await VerifyHelper.VerifySpans(spans, settings)
                              .UseFileName($"{nameof(AzureFunctionsMessagingTriggerTests)}.{nameof(ServiceBusTrigger_SubmitsTrace)}")
                              .DisableRequireUniquePrefix();
        }
    }

    [SkippableFact]
    public async Task EventHubTrigger_SubmitsTrace()
    {
        Skip.If(EnvironmentHelper.IsAlpine(), "Azure Functions Core Tools are not installed in the Alpine integration test image.");

        var testId = CreateTestId();
        SetEnvironmentVariable(TestModeEnvironmentVariable, "EventHub");
        SetEnvironmentVariable(TestIdEnvironmentVariable, testId);
        SetEnvironmentVariable("AzureFunctionsWebHost__hostid", CreateHostId(testId));
        SetEnvironmentVariable("AzureWebJobs.ServiceBusTrigger.Disabled", "true");
        SetEnvironmentVariable("AzureWebJobs.EventHubTrigger.Disabled", "false");
        SetEnvironmentVariable("AzureWebJobs.EventGridTrigger.Disabled", "true");

        // Seed happens inside the running app (HTTP trigger), so the event is always enqueued
        // after the app starts. Start reading from now to avoid stale events from prior runs.
        var seedTime = DateTimeOffset.UtcNow;
        SetEnvironmentVariable("AzureFunctionsJobHost__extensions__eventHubs__initialOffsetOptions__type", "fromEnqueuedTime");
        SetEnvironmentVariable("AzureFunctionsJobHost__extensions__eventHubs__initialOffsetOptions__enqueuedTimeUtc", seedTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

        await ResetEventHubCheckpointStore();

        using var agent = EnvironmentHelper.GetMockAgent(useTelemetry: true);
        using (await RunAzureFunctionAndWaitForExit(
                   agent,
                   seedAsync: () => SeedViaHttpAsync("seed/eventhub"),
                   expectedExitCode: ExpectedFuncKillExitCode,
                   workerSpanPredicate: s => s.Name == "azure_functions.invoke" && s.Resource == "EventHub EventHubTrigger"))
        {
            // Wait for at least 7 spans (1 health-check ping + 6 meaningful).
            var allSpans = await agent.WaitForSpansAsync(7, timeoutInMilliseconds: 30000, returnAllOperations: true);
            // Keep only the two relevant traces: the seeder trace and the trigger trace.
            // The trigger trace is identified by the manual span, which is only created for
            // the expected test event.
            var filteredSpans = allSpans.Where(s => s.Resource != "GET /admin/host/ping").ToImmutableList();
            var manualSpan = filteredSpans.FirstOrDefault(s => s.Name == "Manual inside EventHubTrigger");
            var sendSpan = filteredSpans.FirstOrDefault(s => s.Name == "azure_eventhubs.send");
            var spans = filteredSpans
                        .Where(s => s.TraceId == manualSpan?.TraceId || s.TraceId == sendSpan?.TraceId)
                        .ToImmutableList();
            var settings = GetMessagingTriggerSettings();
            await VerifyHelper.VerifySpans(spans, settings)
                              .UseFileName($"{nameof(AzureFunctionsMessagingTriggerTests)}.{nameof(EventHubTrigger_SubmitsTrace)}")
                              .DisableRequireUniquePrefix();
        }
    }

    [SkippableTheory]
    [InlineData("EventGrid", "seed/eventgrid", "EventGridTrigger_SubmitsTrace")]
    [InlineData("EventGridOutputBinding", "output/eventgrid", "EventGridOutputBinding_SubmitsTrace")]
    public async Task EventGrid_SubmitsTrace(string mode, string route, string snapshotName)
    {
        Skip.If(EnvironmentHelper.IsAlpine(), "Azure Functions Core Tools are not installed in the Alpine integration test image.");

        var testId = CreateTestId();
        SetEnvironmentVariable(TestModeEnvironmentVariable, mode);
        SetEnvironmentVariable(TestIdEnvironmentVariable, testId);
        SetEnvironmentVariable("AzureFunctionsWebHost__hostid", CreateHostId(testId));
        SetEnvironmentVariable("AzureWebJobs.ServiceBusTrigger.Disabled", "true");
        SetEnvironmentVariable("AzureWebJobs.EventHubTrigger.Disabled", "true");
        SetEnvironmentVariable("AzureWebJobs.EventGridTrigger.Disabled", "false");

        using var agent = EnvironmentHelper.GetMockAgent(useTelemetry: true);
        using (await RunAzureFunctionAndWaitForExit(
                   agent,
                   seedAsync: () => SeedViaHttpAsync(route),
                   expectedExitCode: ExpectedFuncKillExitCode,
                   workerSpanPredicate: s => s.Name == "azure_functions.invoke" && s.Resource == "EventGrid EventGridTrigger"))
        {
            // Wait for the producer trace and the trace created when the emulator delivers the event.
            var allSpans = await agent.WaitForSpansAsync(7, timeoutInMilliseconds: 30000, returnAllOperations: true);
            // Keep only those two traces. Matching on the per-run test id (the CloudEvent id, surfaced as
            // messaging.message_id) ignores events the emulator redelivers to the fixed 7071 webhook.
            var filteredSpans = allSpans.Where(s => s.Resource != "GET /admin/host/ping").ToImmutableList();
            var receiveSpan = filteredSpans.FirstOrDefault(s => s.Name == "azure_eventgrid.receive" && s.GetTag("messaging.message_id") == testId);
            receiveSpan.Should().NotBeNull();
            var producerLink = receiveSpan.SpanLinks.Should().ContainSingle().Subject;
            // Multiple publishes can share the test id, and their spans can arrive out of order.
            // Select the producer linked by this delivery instead of independently taking the first send.
            var sendSpan = filteredSpans.Should().ContainSingle(
                s => s.Name == "azure_eventgrid.send"
                  && s.GetTag("messaging.message_id") == testId
                  && s.TraceId == producerLink.TraceIdLow
                  && s.SpanId == producerLink.SpanId).Subject;
            var spans = filteredSpans
                       .Where(s => s.TraceId == sendSpan.TraceId || s.TraceId == receiveSpan.TraceId)
                       .ToImmutableList();
            var settings = GetMessagingTriggerSettings();
            await VerifyHelper.VerifySpans(spans, settings)
                              .UseFileName($"{nameof(AzureFunctionsMessagingTriggerTests)}.{snapshotName}")
                              .DisableRequireUniquePrefix();
        }
    }

    private static VerifySettings GetMessagingTriggerSettings()
    {
        var settings = VerifyHelper.GetSpanVerifierSettings();
        settings.AddSimpleScrubber("aas.environment.runtime: .NET Core", "aas.environment.runtime: .NET");
        // Normalize emulator hostnames so snapshots are consistent across local and CI (Docker) environments
        settings.AddSimpleScrubber("network.destination.name: azure-eventhubs-emulator", "network.destination.name: localhost");
        settings.AddSimpleScrubber("network.destination.name: azureservicebus-emulator", "network.destination.name: localhost");
        settings.AddSimpleScrubber("network.destination.name: azure-eventgrid-emulator", "network.destination.name: localhost");
        settings.AddSimpleScrubber("server.address: azure-eventhubs-emulator", "server.address: localhost");
        settings.AddSimpleScrubber("server.address: azureservicebus-emulator", "server.address: localhost");
        settings.AddSimpleScrubber("server.address: azure-eventgrid-emulator", "server.address: localhost");
        // SpanLinks contain raw 128-bit trace IDs and trace state that change between runs
        settings.AddRegexScrubber(new Regex(@"TraceIdLow: \d+"), "TraceIdLow: 0");
        settings.AddRegexScrubber(new Regex(@"TraceIdHigh: \d+"), "TraceIdHigh: 0");
        settings.AddRegexScrubber(new Regex(@"TraceFlags: \d+"), "TraceFlags: 0");
        settings.AddRegexScrubber(new Regex(@"TraceState: [^\r\n]+"), "TraceState: scrubbed");
        return settings;
    }

    private static async Task SeedViaHttpAsync(string route)
    {
        // Only retry 404s while function routes are being registered. A timed-out or failed request
        // may already have published the event, so retrying it can create duplicate producers.
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var url = $"http://localhost:7071/api/{route}";
        try
        {
            while (true)
            {
                using var response = await http.PostAsync(url, content: null, cancellationToken: timeout.Token);
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                    return;
                }

                await Task.Delay(500, timeout.Token);
            }
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Function host did not complete route '{route}' within the timeout.", ex);
        }
    }

    private static async Task PurgeQueue(ServiceBusReceiver receiver)
    {
        while (true)
        {
            var messages = await receiver.ReceiveMessagesAsync(maxMessages: 25, maxWaitTime: TimeSpan.FromSeconds(1));
            if (messages.Count == 0)
            {
                return;
            }

            foreach (var message in messages)
            {
                await receiver.CompleteMessageAsync(message);
            }
        }
    }

    private static async Task ResetEventHubCheckpointStore()
    {
        var container = new BlobContainerClient(GetAzuriteConnectionString(), "azure-webjobs-eventhub");
        await container.CreateIfNotExistsAsync();

        var prefix = $"{GetEventHubsCheckpointNamespace()}/{EventHubName}/{EventHubConsumerGroup}/";
        await foreach (var blob in container.GetBlobsAsync(prefix: prefix))
        {
            await container.DeleteBlobIfExistsAsync(blob.Name);
        }
    }

    private static string GetServiceBusConnectionString()
        => Environment.GetEnvironmentVariable("ASB_CONNECTION_STRING") ?? LocalServiceBusConnectionString;

    private static string GetEventHubsConnectionString()
        => Environment.GetEnvironmentVariable("EVENTHUBS_CONNECTION_STRING") ?? LocalEventHubsConnectionString;

    private static string GetEventGridTopicEndpoint()
        => Environment.GetEnvironmentVariable(EventGridFunctionsTopicEndpointEnvironmentVariable)
        ?? "http://localhost:6500/samples-azure-functions-eventgrid-topic/api/events";

    private static string GetAzuriteConnectionString()
    {
        var host = UseDockerHostnames() ? "azurite" : "127.0.0.1";
        return $"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey={AzuriteAccountKey};BlobEndpoint=http://{host}:10000/devstoreaccount1;QueueEndpoint=http://{host}:10001/devstoreaccount1;TableEndpoint=http://{host}:10002/devstoreaccount1;";
    }

    private static bool UseDockerHostnames()
        => (Environment.GetEnvironmentVariable("ASB_CONNECTION_STRING")?.Contains("azureservicebus-emulator", StringComparison.OrdinalIgnoreCase) ?? false)
        || (Environment.GetEnvironmentVariable("EVENTHUBS_CONNECTION_STRING")?.Contains("azure-eventhubs-emulator", StringComparison.OrdinalIgnoreCase) ?? false);

    private static string GetEventHubsCheckpointNamespace()
        => EventHubsConnectionStringProperties.Parse(GetEventHubsConnectionString()).Endpoint.Host;

    private static string CreateTestId()
        => Guid.NewGuid().ToString("N");

    private static string CreateHostId(string testId)
        => "afmsg" + testId.Substring(0, 27);
}

#endif
