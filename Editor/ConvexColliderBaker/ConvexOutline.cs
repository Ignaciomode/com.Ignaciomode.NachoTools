using System.Collections.Generic;
using UnityEngine;

namespace NachoTools.EditorTools
{
    /// <summary>2D convex-outline helpers used by <see cref="ConvexColliderBaker"/> (and by presets post-processing its outlines).</summary>
    public static class ConvexOutline
    {
        /// <summary>Andrew's monotone chain: the convex hull, counter-clockwise (x right, y up).</summary>
        public static List<Vector2> ConvexHull(List<Vector2> points)
        {
            var sorted = new List<Vector2>(points);
            sorted.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
            if (sorted.Count < 3) return sorted;
            var hull = new List<Vector2>();
            for (int pass = 0; pass < 2; pass++)
            {
                int start = hull.Count;
                for (int i = 0; i < sorted.Count; i++)
                {
                    Vector2 p = pass == 0 ? sorted[i] : sorted[sorted.Count - 1 - i];
                    while (hull.Count >= start + 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0f) hull.RemoveAt(hull.Count - 1);
                    hull.Add(p);
                }
                hull.RemoveAt(hull.Count - 1);
            }
            return hull;
        }

        public static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

        /// <summary>Drops vertices closer than <paramref name="tolerance"/> to the line through their neighbours, the flattest first.</summary>
        public static List<Vector2> Simplify(List<Vector2> polygon, float tolerance)
        {
            var list = new List<Vector2>(polygon);
            while (list.Count > 3)
            {
                int best = -1;
                float bestDistance = tolerance;
                for (int i = 0; i < list.Count; i++)
                {
                    Vector2 a = list[(i + list.Count - 1) % list.Count], p = list[i], b = list[(i + 1) % list.Count];
                    Vector2 ab = b - a;
                    float length = ab.magnitude;
                    float d = length > 1e-5f ? Mathf.Abs(Cross(a, b, p)) / length : Vector2.Distance(a, p);
                    if (d < bestDistance) { bestDistance = d; best = i; }
                }
                if (best < 0) break;
                list.RemoveAt(best);
            }
            return list;
        }
    }
}
