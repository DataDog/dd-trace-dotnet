using System;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Samples.AzureServiceBus;

namespace Samples.DataStreams.AzureServiceBusPull
{
    public static class Program
    {
        private static readonly string ConnectionString = Environment.GetEnvironmentVariable("ASB_CONNECTION_STRING");
        private static readonly bool IsEmulator = ConnectionString?.IndexOf("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase) >= 0;
        private static readonly ServiceBusClient Client = new(ConnectionString);
        private static readonly ServiceBusAdministrationClient AdminClient = new(ConnectionString);

        private static readonly string OrdersQueueName = "dsm-pull-orders";
        private static readonly string NotifyQueueName = "dsm-pull-notify";

        public static async Task Main(string[] args)
        {
            var serviceName = Environment.GetEnvironmentVariable("DD_SERVICE") ?? "Samples.AzureServiceBusPull";
            var serviceVersion = Environment.GetEnvironmentVariable("DD_VERSION") ?? "1.0.0";
            AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

            using var tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(
                    ResourceBuilder.CreateDefault()
                        .AddService(serviceName: serviceName, serviceVersion: serviceVersion))
                .AddSource(serviceName)
                .AddAzureServiceBusIfEnvironmentVariablePresent()
                .AddOtlpExporterIfEnvironmentVariablePresent()
                .AddConsoleExporter()
                .Build();

            try
            {
                await InitializeServiceBusAsync();

                // This should create a single Azure Service Bus pipeline whose consumer pulls with
                // ServiceBusReceiver.ReceiveMessagesAsync and produces from inside the same handler:
                //    (direction:out, topic:dsm-pull-orders)
                //      -> (direction:in, topic:dsm-pull-orders)
                //        -> (direction:out, topic:dsm-pull-notify)
                //          -> (direction:in, topic:dsm-pull-notify)
                //
                // In total there is 1 Send operation, 1 pull Receive operation,
                // 1 forwarding Send operation and 1 Processor Consume operation.

                await using var ordersSender = Client.CreateSender(OrdersQueueName);
                await ordersSender.SendMessageAsync(CreateMessage("message"));

                await using var notifySender = Client.CreateSender(NotifyQueueName);
                var receiver = Client.CreateReceiver(OrdersQueueName);
                var receivedMessages = await receiver.ReceiveMessagesAsync(1, TimeSpan.FromSeconds(10));
                foreach (var receivedMessage in receivedMessages)
                {
                    await notifySender.SendMessageAsync(CreateMessage($"Forwarded from {OrdersQueueName}"));
                    await receiver.CompleteMessageAsync(receivedMessage);
                }

                await CreateQueueProcessor(NotifyQueueName);
            }
            finally
            {
                // Dispose everything
                await DisposeServiceBusAsync();
            }
        }

        private static async Task InitializeServiceBusAsync()
        {
            // The Service Bus emulator does not implement the administration plane; when running
            // against it the queues come from the emulator's configuration file instead.
            if (IsEmulator)
            {
                return;
            }

            await AdminClient.CreateQueueAsync(OrdersQueueName);
            await AdminClient.CreateQueueAsync(NotifyQueueName);
        }

        private static async Task CreateQueueProcessor(string queueName)
        {
            var processor = Client.CreateProcessor(queueName);
            var processorTcs = new TaskCompletionSource<bool>();

            processor.ProcessMessageAsync += HandleMessage(queueName, processorTcs);
            processor.ProcessErrorAsync += ProcessError(queueName);
            await processor.StartProcessingAsync();

            // To ensure stable ordering, we'll await one message from the newly established subscriber before starting the next
            await processorTcs.Task;
            await processor.StopProcessingAsync();
            await processor.DisposeAsync();
        }

        private static Func<ProcessMessageEventArgs, Task> HandleMessage(string displayName, TaskCompletionSource<bool> processOneTcs)
            => async (args) =>
            {
                string body = args.Message.Body.ToString();
                Console.WriteLine($"[{displayName}] Received: {body}");

                // complete the message. message is deleted from the queue.
                await args.CompleteMessageAsync(args.Message);

                // We only wait for one receive span, so immediately set the Result of the processing TaskCompletionSource
                processOneTcs.SetResult(true);
            };

        private static Func<ProcessErrorEventArgs, Task> ProcessError(string displayName)
            => (args) =>
            {
                Console.WriteLine($"[{displayName}] {args.Exception}");
                return Task.CompletedTask;
            };

        private static ServiceBusMessage CreateMessage(string body) => new ServiceBusMessage(body)
        {
            ContentType = "text/plain",
            ReplyTo = "replyto",
            Subject = "subject",
        };

        private static async Task DisposeServiceBusAsync()
        {
            if (!IsEmulator)
            {
                // Delete so each test is self-contained
                await AdminClient.DeleteQueueAsync(OrdersQueueName);
                await AdminClient.DeleteQueueAsync(NotifyQueueName);
            }

            await Client.DisposeAsync();
        }
    }
}
