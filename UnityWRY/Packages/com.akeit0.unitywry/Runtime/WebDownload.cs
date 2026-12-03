#nullable enable
using System;
using UnityEngine;

namespace UnityWry
{
    public enum WebDownloadState { Blocked, Started, Succeeded, Failed }

    [Serializable]
    public sealed class WebDownload
    {
        // Created by the event parser.
        internal WebDownload() { }

        [SerializeField] private string url = string.Empty;
        [SerializeField] private WebDownloadState state = WebDownloadState.Blocked;
        [SerializeField] private string? suggestedFileName = null;
        [SerializeField] private string? filePath = null;

        public string Url => url;
        public WebDownloadState State => state;
        public string? SuggestedFileName => suggestedFileName;
        /// <summary>Destination on Started. Also available on completion when supplied by the engine.</summary>
        public string? FilePath => filePath;
    }
}
