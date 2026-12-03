#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityWry
{
    // A disabled component or an inactive GameObject does not receive Update.
    internal sealed class WebViewMaintenance : MonoBehaviour
    {
        private static WebViewMaintenance? _instance;
        private readonly Dictionary<WebView, WebViewSession> _views = new Dictionary<WebView, WebViewSession>();
        private readonly List<KeyValuePair<WebView, WebViewSession>> _snapshot =
            new List<KeyValuePair<WebView, WebViewSession>>();

        internal static void Track(WebView view, WebViewSession session)
        {
            if (!Application.isPlaying) return;
            if (_instance == null)
            {
                var owner = new GameObject("UnityWRY Maintenance") { hideFlags = HideFlags.HideInHierarchy };
                DontDestroyOnLoad(owner);
                _instance = owner.AddComponent<WebViewMaintenance>();
            }
            _instance._views[view] = session;
            _instance.enabled = true;
        }

        internal static void Untrack(WebView view)
        {
            if (_instance == null) return;
            _instance._views.Remove(view);
            if (_instance._views.Count == 0) _instance.enabled = false;
        }

        private void Update()
        {
            // A page event can enable, close, or destroy any tracked view.
            _snapshot.AddRange(_views);
            foreach (var entry in _snapshot)
            {
                var view = entry.Key;
                var session = entry.Value;
                try
                {
                    if (view != null) view.PollWhileDisabled(session);
                    else
                    {
                        // The dictionary key still exists after Unity destroys its object.
                        Untrack(entry.Key);
                        session.Dispose();
                    }
                }
                catch (Exception error) { Debug.LogException(error, view); }
            }
            _snapshot.Clear();
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            foreach (var session in _views.Values) session.Dispose();
            _views.Clear();
        }
    }
}
