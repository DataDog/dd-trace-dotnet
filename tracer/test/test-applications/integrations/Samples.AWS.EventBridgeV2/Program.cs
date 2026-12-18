using System;
using System.Threading.Tasks;
using Amazon.EventBridgeV2;
using Amazon.Runtime;

namespace Samples.AWS.EventBridgeV2
{
    public class Program
    {
        private static async Task Main(string[] args)
        {
            var client = GetAmazonEventBridgeV2Client();
#if NETFRAMEWORK
            SyncHelpers.StartEventBridgeV2Tasks(client);
#endif
            await AsyncHelpers.StartEventBridgeV2Tasks(client);
        }

        private static AmazonEventBridgeV2Client GetAmazonEventBridgeV2Client()
        {
            if (Environment.GetEnvironmentVariable("AWS_ACCESSKEY") is string accessKey &&
                Environment.GetEnvironmentVariable("AWS_SECRETKEY") is string secretKey &&
                Environment.GetEnvironmentVariable("AWS_REGION") is string region)
            {
                var awsCredentials = new BasicAWSCredentials(accessKey, secretKey);
                return new AmazonEventBridgeV2Client(awsCredentials, Amazon.RegionEndpoint.GetBySystemName(region));
            }

            var credentials = new BasicAWSCredentials("x", "x");
            var config = new AmazonEventBridgeV2Config
            {
                ServiceURL = "http://" + (Environment.GetEnvironmentVariable("AWS_SDK_HOST") ?? "localhost:4566"),
                AuthenticationRegion = "us-east-1",
            };
            return new AmazonEventBridgeV2Client(credentials, config);
        }
    }
}
