#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Amazon.EventBridgeV2;
using Amazon.EventBridgeV2.Model;

namespace Samples.AWS.EventBridgeV2
{
    static class SyncHelpers
    {
        private const string EventBusName = "dd-trace-dotnet-sample-sync";
        private const string EventDetail = "{\"foo\":\"bar\"}";

        public static void StartEventBridgeV2Tasks(AmazonEventBridgeV2Client client)
        {
            Console.WriteLine("Beginning Sync methods");
            using (var scope = SampleHelpers.CreateScope("sync-methods"))
            {
                var eventBusArn = client.CreateEventBus(new CreateEventBusRequest { Name = EventBusName }).EventBusArn;

                for (var i = 0; i < 30; i++)
                {
                    if (client.DescribeEventBus(new DescribeEventBusRequest { EventBusArn = eventBusArn }).State == BusState.ACTIVE)
                    {
                        break;
                    }

                    Thread.Sleep(1000);
                }

                client.PutEvents(new PutEventsRequest
                {
                    EventBusArn = eventBusArn,
                    Entries = new List<PutEventsRequestEntry>
                    {
                        new PutEventsRequestEntry { Source = "my.app", DetailType = "appEvent", Detail = EventDetail },
                    },
                });

                client.PutRawEvents(new PutRawEventsRequest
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
                });

                client.ListEventBuses(new ListEventBusesRequest());
                client.DeleteEventBus(new DeleteEventBusRequest { EventBusArn = eventBusArn });
            }
        }
    }
}
#endif
