using System;
using UnityEngine;

namespace UnityWry
{
    internal static class BrowserHost
    {
        internal static void LogWarning(string message) => Debug.LogWarning(message);
        internal static void LogException(Exception error) => Debug.LogException(error);
        internal static WebResourceRequest ParseResourceRequest(string json) => JsonUtility.FromJson<WebResourceRequest>(json);
    }
}
