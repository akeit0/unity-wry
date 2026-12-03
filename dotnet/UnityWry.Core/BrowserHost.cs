using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace UnityWry
{
    internal static class BrowserHost
    {
        internal static void LogWarning(string message) => Trace.TraceWarning(message);
        internal static void LogException(Exception error) => Trace.TraceError(error.ToString());

        internal static WebResourceRequest ParseResourceRequest(string json)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (WebResourceRequest)new DataContractJsonSerializer(typeof(WebResourceRequest)).ReadObject(input)!;
        }
    }
}
