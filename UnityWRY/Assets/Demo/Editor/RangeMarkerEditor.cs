using System;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using UnityWry.Editor;

namespace UnityWryDemo.Editor
{
    [CustomEditor(typeof(RangeMarker))]
    public sealed class RangeMarkerEditor : UnityEditor.Editor
    {
        private WryPreviewElement _page;

        private void OnDisable() => _page?.Close();

        [Serializable]
        private struct MarkerState
        {
            public float radius, minRadius, maxRadius;
            public string tint;
        }

        public override VisualElement CreateInspectorGUI()
        {
            _page?.Close();
            var page = _page = new WryPreviewElement(keepAliveWhenDetached: true);
            page.style.height = 154;
            var radius = serializedObject.FindProperty("radius");
            var tint = serializedObject.FindProperty("tint");
            var root = new VisualElement();
            root.Add(new PropertyField(radius));
            root.Add(new PropertyField(tint));
            var htmlControls = new Toggle("HTML controls");
            root.Add(htmlControls);
            htmlControls.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue)
                {
                    page.Source = "Assets/Demo/Editor/RangeMarker.html";
                    root.Add(page);
                }
                else
                {
                    page.Close();
                    page.RemoveFromHierarchy();
                }
            });

            void SendState()
            {
                serializedObject.UpdateIfRequiredOrScript();
                page.Messages.Send("marker", new MarkerState
                {
                    radius = radius.floatValue,
                    minRadius = RangeMarker.MinRadius,
                    maxRadius = RangeMarker.MaxRadius,
                    tint = "#" + ColorUtility.ToHtmlStringRGB(tint.colorValue)
                });
            }

            page.Messages.Subscribe("ready", SendState);
            page.Messages.Subscribe<float>("radius", value =>
            {
                if (target == null || !float.IsFinite(value)) return;
                serializedObject.Update();
                radius.floatValue = Mathf.Clamp(value, RangeMarker.MinRadius, RangeMarker.MaxRadius);
                Commit();
            });
            page.Messages.Subscribe<string>("tint", hex =>
            {
                if (target == null || !ColorUtility.TryParseHtmlString(hex, out var color)) return;
                serializedObject.Update();
                tint.colorValue = color;
                Commit();
            });

            void Commit()
            {
                // Browser gestures arrive between Unity GUI events, so start their Undo groups here.
                Undo.IncrementCurrentGroup();
                serializedObject.ApplyModifiedProperties();
            }

            // Reflect edits from Undo, Redo, and other Inspectors back into the HTML controls.
            page.TrackSerializedObjectValue(serializedObject, _ => SendState());
            return root;
        }
    }
}
