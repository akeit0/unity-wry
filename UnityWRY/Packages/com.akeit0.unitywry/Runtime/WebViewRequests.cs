#nullable enable
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityWry
{
    // Each owner controls when its outstanding browser operations are canceled.
    internal sealed class WebViewRequests
    {
        private ulong _nextRequestId;
        private readonly ConcurrentDictionary<ulong, TaskCompletionSource<string>> _requests = new ConcurrentDictionary<ulong, TaskCompletionSource<string>>();

        internal void Cancel()
        {
            foreach (var pending in _requests.Values) pending.TrySetCanceled();
        }

        [Serializable]
        private sealed class Result
        {
            public string? value = null;
            public string? error = null;
        }

        internal async Task<string> RunAsync(Func<ulong, bool> submit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ulong id = ++_nextRequestId;
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _requests[id] = result;
            try
            {
                using var registration = token.Register(() => result.TrySetCanceled(token));
                if (!result.Task.IsCompleted && !submit(id))
                    throw new InvalidOperationException("The browser rejected the request.");
                return await result.Task.ConfigureAwait(false);
            }
            finally { _requests.TryRemove(id, out _); }
        }

        internal void Complete(string payload)
        {
            int split = payload.IndexOf('\n');
            if (split < 1 || !ulong.TryParse(payload.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                || !_requests.TryGetValue(id, out var pending)) return;
            try
            {
                var result = JsonUtility.FromJson<Result>(payload.Substring(split + 1));
                if (result?.value != null) pending.TrySetResult(result.value);
                else pending.TrySetException(new InvalidOperationException(result?.error ?? "Browser request failed."));
            }
            catch (ArgumentException error) { pending.TrySetException(new InvalidOperationException("Invalid browser result.", error)); }
        }
    }
}
