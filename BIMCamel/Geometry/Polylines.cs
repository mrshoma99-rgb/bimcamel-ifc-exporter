using System;
using System.Collections.Generic;

namespace BIMCamel.Geometry
{
    /// <summary>
    /// Turns loose line segments into as few polylines as the drawing allows.
    ///
    /// Navisworks hands a polyline over as one segment per edge, so a gridline drawn
    /// as one 200 m line with 20 vertices arrives as 19 segments. Writing each segment as its own
    /// two-point IfcPolyline repeats every inner vertex; chaining them back up halves the points
    /// and the entities. A dashed line stays dashed: only segments that actually touch are joined
    /// (in whatever order they arrive), and inner vertices that lie on the straight line between their neighbours are dropped.
    /// No Navisworks types here, so it is testable on its own.
    /// </summary>
    public static class Polylines
    {
        /// <summary>
        /// <paramref name="segments"/> are flat (x0,y0,z0,x1,y1,z1) sextuples. Each result is a
        /// flat (x,y,z,…) polyline of at least two points. Segments shorter than
        /// <paramref name="tol"/> are dropped; endpoints closer than it are treated as joined.
        /// </summary>
        public static List<double[]> Build(IReadOnlyList<double> segments, double tol)
        {
            var result = new List<double[]>();
            if (segments == null || segments.Count < 6) return result;
            if (!(tol > 0)) tol = 1e-9;
            double tol2 = tol * tol;

            // Keep the usable segments: finite, and longer than the tolerance.
            var seg = new List<int>(segments.Count / 6);
            for (int i = 0; i + 5 < segments.Count; i += 6)
            {
                if (!Finite(segments[i], segments[i + 1], segments[i + 2]) || !Finite(segments[i + 3], segments[i + 4], segments[i + 5])) continue;
                if (D2(segments[i], segments[i + 1], segments[i + 2], segments[i + 3], segments[i + 4], segments[i + 5]) < tol2) continue;
                seg.Add(i);
            }
            if (seg.Count == 0) return result;

            // Endpoints snapped to a tol grid, so segments that touch find each other in any
            // order. Navisworks does not promise to hand a polyline's edges over in sequence.
            var ends = new Dictionary<(long, long, long), List<int>>();   // key -> end ids (2*s + 0|1)
            for (int s = 0; s < seg.Count; s++)
                for (int e = 0; e < 2; e++)
                {
                    var k = Key(segments, seg[s] + e * 3, tol);
                    if (!ends.TryGetValue(k, out var l)) { l = new List<int>(2); ends[k] = l; }
                    l.Add(2 * s + e);
                }

            var used = new bool[seg.Count];
            var chain = new List<int>();   // offsets into segments of the chain's points, in order
            for (int s0 = 0; s0 < seg.Count; s0++)
            {
                if (used[s0]) continue;
                used[s0] = true;
                chain.Clear();
                chain.Add(seg[s0]); chain.Add(seg[s0] + 3);
                Extend(segments, seg, ends, used, chain, tol);
                chain.Reverse();
                Extend(segments, seg, ends, used, chain, tol);
                var pts = new List<double>(chain.Count * 3);
                foreach (int o in chain) { pts.Add(segments[o]); pts.Add(segments[o + 1]); pts.Add(segments[o + 2]); }
                result.Add(Simplify(pts, tol));
            }
            return result;
        }

        /// <summary>Appends unused segments that touch the chain's last point, until none does.</summary>
        private static void Extend(IReadOnlyList<double> p, List<int> seg, Dictionary<(long, long, long), List<int>> ends,
                                   bool[] used, List<int> chain, double tol)
        {
            while (true)
            {
                int last = chain[chain.Count - 1];
                if (!ends.TryGetValue(Key(p, last, tol), out var cands)) return;
                int next = -1;
                foreach (int end in cands)
                {
                    int s = end >> 1;
                    if (used[s]) continue;
                    used[s] = true;
                    next = seg[s] + (1 - (end & 1)) * 3;   // the segment's other end
                    break;
                }
                if (next < 0) return;
                chain.Add(next);
            }
        }

        private static (long, long, long) Key(IReadOnlyList<double> p, int o, double tol) =>
            ((long)Math.Round(p[o] / tol), (long)Math.Round(p[o + 1] / tol), (long)Math.Round(p[o + 2] / tol));

        /// <summary>Total length of the polylines, in their own units.</summary>
        public static double Length(List<double[]> lines)
        {
            double len = 0;
            foreach (var p in lines)
                for (int i = 3; i + 2 < p.Length; i += 3)
                    len += Math.Sqrt(D2(p[i - 3], p[i - 2], p[i - 1], p[i], p[i + 1], p[i + 2]));
            return len;
        }

        /// <summary>Drops inner vertices that lie within <paramref name="tol"/> of the straight
        /// line from the last kept vertex to the next one, and repeated vertices.</summary>
        private static double[] Simplify(List<double> p, double tol)
        {
            int n = p.Count / 3;
            if (n <= 2) return p.ToArray();
            var kept = new List<double>(p.Count) { p[0], p[1], p[2] };
            for (int i = 1; i < n - 1; i++)
            {
                int k = kept.Count - 3;
                double ax = kept[k], ay = kept[k + 1], az = kept[k + 2];
                double px = p[i * 3], py = p[i * 3 + 1], pz = p[i * 3 + 2];
                double bx = p[i * 3 + 3], by = p[i * 3 + 4], bz = p[i * 3 + 5];
                if (D2(ax, ay, az, px, py, pz) < tol * tol) continue;           // repeated vertex
                if (OnSegment(ax, ay, az, bx, by, bz, px, py, pz, tol)) continue; // straight through
                kept.Add(px); kept.Add(py); kept.Add(pz);
            }
            int last = (n - 1) * 3;
            kept.Add(p[last]); kept.Add(p[last + 1]); kept.Add(p[last + 2]);
            return kept.ToArray();
        }

        /// <summary>True when P lies between A and B, within tol of the segment.</summary>
        private static bool OnSegment(double ax, double ay, double az, double bx, double by, double bz,
                                      double px, double py, double pz, double tol)
        {
            double dx = bx - ax, dy = by - ay, dz = bz - az;
            double len2 = dx * dx + dy * dy + dz * dz;
            if (len2 < 1e-30) return false;
            double t = ((px - ax) * dx + (py - ay) * dy + (pz - az) * dz) / len2;
            if (t <= 0 || t >= 1) return false;   // a turn back is a real vertex
            double cx = ax + t * dx - px, cy = ay + t * dy - py, cz = az + t * dz - pz;
            return cx * cx + cy * cy + cz * cz < tol * tol;
        }

        private static double D2(double ax, double ay, double az, double bx, double by, double bz)
        {
            double dx = bx - ax, dy = by - ay, dz = bz - az;
            return dx * dx + dy * dy + dz * dz;
        }

        private static bool Finite(double x, double y, double z) =>
            !double.IsNaN(x) && !double.IsInfinity(x) && !double.IsNaN(y) && !double.IsInfinity(y) && !double.IsNaN(z) && !double.IsInfinity(z);
    }
}
