#nullable enable
using System;
using UnityEngine;

namespace UnityWry
{
    // The typed browser events shared by WebView, WebViewSession, and WryPreviewElement.
    // A WebView passes its instance to each session it opens, so subscriptions survive reopening.
    internal sealed class WebViewEvents
    {
        internal Action<string>? LoadStarted;
        internal Action<string>? LoadFinished;
        internal Action<WebLoadError>? LoadFailed;
        internal Action<string>? TitleChanged;
        internal Action<string>? UrlChanged;
        internal Action? HistoryChanged;
        internal Action<string>? NewWindowRequested;
        internal Action<string>? NavigationBlocked;
        internal Action<WebPermissionRequest>? PermissionRequested;
        internal Action<WebDownload>? DownloadChanged;
        internal Action<string>? HostFailed;
        internal Action<WebProcessFailure>? ProcessFailed;

        /// <summary>Raises the typed event for a browser event the document has already applied.</summary>
        internal void Raise(WebViewEventKind kind, string payload, WebViewDocument document)
        {
            switch (kind)
            {
                case WebViewEventKind.LoadStarted: LoadStarted?.Invoke(payload); break;
                case WebViewEventKind.LoadFinished: LoadFinished?.Invoke(payload); break;
                case WebViewEventKind.LoadFailed:
                    if (document.LastLoadError is { } error) LoadFailed?.Invoke(error);
                    break;
                case WebViewEventKind.TitleChanged: TitleChanged?.Invoke(payload); break;
                case WebViewEventKind.UrlChanged: UrlChanged?.Invoke(payload); break;
                case WebViewEventKind.HistoryChanged: HistoryChanged?.Invoke(); break;
                case WebViewEventKind.NewWindowRequested: NewWindowRequested?.Invoke(payload); break;
                case WebViewEventKind.NavigationBlocked: NavigationBlocked?.Invoke(payload); break;
                case WebViewEventKind.PermissionRequested:
                    PermissionRequested?.Invoke(JsonUtility.FromJson<WebPermissionRequest>(payload));
                    break;
                case WebViewEventKind.ProcessFailed:
                    if (WebProcessFailures.Parse(payload) is { } failure) ProcessFailed?.Invoke(failure);
                    break;
                case WebViewEventKind.DownloadChanged:
                    DownloadChanged?.Invoke(JsonUtility.FromJson<WebDownload>(payload));
                    break;
            }
        }
    }
}
