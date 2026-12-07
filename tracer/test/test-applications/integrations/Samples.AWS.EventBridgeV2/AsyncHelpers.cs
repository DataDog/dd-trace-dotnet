using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Amazon.EventBridgeV2;
using Amazon.EventBridgeV2.Model;

namespace Samples.AWS.EventBridgeV2
{
    static class AsyncHelpers
    {
        private const string EventBusName = "dd-trace-dotnet-sample-async";
        private const string EventDetail = "{\"foo\":\"bar\"}";

        public static async Task StartEventBridgeV2Tasks(AmazonEventBridgeV2Client client)
        {
            Console.WriteLine("Beginning Async methods");
            using (var scope = SampleHelpers.CreateScope("async-methods"))
            {
                var eventBusArn = await CreateEventBusAsync(client);
                await WaitUntilActiveAsync(client, eventBusArn);
                await PutEventsAsync(client, eventBusArn);
                await PutRawEventsAsync(client, eventBusArn);
                await ListEventBusesAsync(client);
                await DeleteEventBusAsync(client, eventBusArn);
            }
        }

        private static async Task<string> CreateEventBusAsync(AmazonEventBridgeV2Client client)
        {
            var response = await client.CreateEventBusAsync(new CreateEventBusRequest { Name = EventBusName });
            Console.WriteLine($"CreateEventBusAsync HTTP status code: {response.HttpStatusCode}");
            return response.EventBusArn;
        }

        private static async Task WaitUntilActiveAsync(AmazonEventBridgeV2Client client, string eventBusArn)
        {
            for (var i = 0; i < 30; i++)
            {
                var response = await client.DescribeEventBusAsync(new DescribeEventBusRequest { EventBusArn = eventBusArn });
                if (response.State == BusState.ACTIVE)
                {
                    return;
                }

                await Task.Delay(1000);
            }
        }

        private static async Task PutEventsAsync(AmazonEventBridgeV2Client client, string eventBusArn)
        {
            var request = new PutEventsRequest
            {
                EventBusArn = eventBusArn,
                Entries = new List<PutEventsRequestEntry>
                {
                    new PutEventsRequestEntry { Source = "my.app", DetailType = "appEvent", Detail = EventDetail },
                },
            };

            var response = await client.PutEventsAsync(request);
            Console.WriteLine($"PutEventsAsync HTTP status code: {response.HttpStatusCode}");
        }

        private static async Task PutRawEventsAsync(AmazonEventBridgeV2Client client, string eventBusArn)
        {
            var request = new PutRawEventsRequest
            {
                EventBusArn = eventBusArn,
                Entries = new List<PutRawEventsRequestEntry>
                {
                    new PutRawEventsRequestEntry
                    {
                        Data = new MemoryStream(Encoding.UTF8.GetBytes(EventDetail)),
                        SystemMetadata = new PutRawEventsSystemMetadata { ContentType = "application/json" },
                    },
                },
            };

            var response = await client.PutRawEventsAsync(request);
            Console.WriteLine($"PutRawEventsAsync HTTP status code: {response.HttpStatusCode}");
        }

        private static async Task ListEventBusesAsync(AmazonEventBridgeV2Client client)
        {
            var response = await client.ListEventBusesAsync(new ListEventBusesRequest());
            Console.WriteLine($"ListEventBusesAsync HTTP status code: {response.HttpStatusCode}");
        }

        private static async Task DeleteEventBusAsync(AmazonEventBridgeV2Client client, string eventBusArn)
        {
            var response = await client.DeleteEventBusAsync(new DeleteEventBusRequest { EventBusArn = eventBusArn });
            Console.WriteLine($"DeleteEventBusAsync HTTP status code: {response.HttpStatusCode}");
        }
    }
}
