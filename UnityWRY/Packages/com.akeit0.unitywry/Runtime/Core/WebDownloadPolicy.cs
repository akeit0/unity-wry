#nullable enable
using System;
using System.IO;

namespace UnityWry
{
    public sealed class WebDownloadPolicy
    {
        internal string DirectoryPath { get; }
        private WebDownloadPolicy(string directory) => DirectoryPath = directory;

        /// <summary>Report each download and cancel it before writing a file.</summary>
        public static WebDownloadPolicy Block { get; } = new WebDownloadPolicy(string.Empty);

        /// <summary>Save each download under a unique name in an existing absolute directory.</summary>
        public static WebDownloadPolicy SaveToDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
                throw new ArgumentException("Expected an absolute download directory.", nameof(directory));
            return new WebDownloadPolicy(Path.GetFullPath(directory));
        }
    }
}
