#nullable enable
using System;
using UnityEngine;

namespace UnityWry
{
    /// <summary>The kinds requested by the browser and the decision supplied by the view's rules.</summary>
    [Serializable]
    public sealed class WebPermissionRequest
    {
        // Created by the event parser.
        internal WebPermissionRequest() { }

        [SerializeField] private WebPermissionKind kind = WebPermissionKind.None;
        [SerializeField] private WebPermissionDecision decision = WebPermissionDecision.BrowserDefault;
        public WebPermissionKind Kind => kind;
        public WebPermissionDecision Decision => decision;
    }
}
