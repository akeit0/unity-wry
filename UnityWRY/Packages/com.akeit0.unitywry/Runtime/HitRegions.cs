#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityWry
{
    /// <summary>Validation and tests for hit regions: normalized rectangles, top-left origin, where the page
    /// receives the pointer.</summary>
    internal static class HitRegions
    {
        /// <summary>Copies and validates regions. Null stays null, which makes the whole view interactive.</summary>
        public static Rect[]? Copy(IReadOnlyList<Rect>? regions)
        {
            if (regions == null) return null;
            var copy = new Rect[regions.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                Rect r = regions[i];
                if (!float.IsFinite(r.x) || !float.IsFinite(r.y) || !float.IsFinite(r.width) ||
                    !float.IsFinite(r.height) || r.width < 0 || r.height < 0)
                    throw new ArgumentException("Hit regions need finite values and nonnegative sizes.", nameof(regions));
                copy[i] = r;
            }
            return copy;
        }

        public static float[] ToQuads(Rect[] regions)
        {
            var quads = new float[regions.Length * 4];
            for (int i = 0; i < regions.Length; i++)
            {
                quads[i * 4] = regions[i].x;
                quads[i * 4 + 1] = regions[i].y;
                quads[i * 4 + 2] = regions[i].width;
                quads[i * 4 + 3] = regions[i].height;
            }
            return quads;
        }

        /// <summary>Whether the page receives the pointer at a normalized point. Edges at the maximum are exclusive.</summary>
        public static bool PageReceives(Rect[]? regions, Vector2 point)
        {
            if (regions == null) return true;
            foreach (Rect r in regions)
                if (r.Contains(point)) return true;
            return false;
        }
    }
}
