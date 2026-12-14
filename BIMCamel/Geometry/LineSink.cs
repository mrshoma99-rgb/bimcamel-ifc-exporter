using System;
using System.Collections.Generic;
using Autodesk.Navisworks.Api.Interop.ComApi;

namespace BIMCamel.Geometry
{
    /// <summary>
    /// Primitive callback that keeps only LINE primitives, in world coordinates.
    ///
    /// <see cref="PrimitiveSink"/> keeps triangles and drops everything else, which is right for
    /// solids but loses every item that is drawn only with lines: grid lines, reference and
    /// centre lines, setting-out axes. Those items used to vanish from the IFC (they were counted
    /// as "carried no triangles"). The extractors now read an item a second time with this sink
    /// when, and only when, the triangle pass found nothing, so the hot path for solids is
    /// untouched.
    /// </summary>
    public sealed class LineSink : InwSimplePrimitivesCB
    {
        /// <summary>Segments as flat world-space (x0,y0,z0,x1,y1,z1) sextuples.</summary>
        public readonly List<double> Segments = new List<double>();

        /// <summary>Column-major 4x4 local→world matrix of the fragment being walked; null = identity.</summary>
        public double[]? CurrentTransform { get; set; }

        /// <summary>Uniform factor applied to every ordinate (model units → metres on the instanced path).</summary>
        public double Scale { get; set; } = 1.0;

        public double MinX = double.MaxValue, MinY = double.MaxValue, MinZ = double.MaxValue;
        public double MaxX = double.MinValue, MaxY = double.MinValue, MaxZ = double.MinValue;

        private readonly float[] _c3 = new float[3];

        public void Line(InwSimpleVertex v1, InwSimpleVertex v2) { Add(v1); Add(v2); }
        public void Triangle(InwSimpleVertex v1, InwSimpleVertex v2, InwSimpleVertex v3) { }
        public void Point(InwSimpleVertex v1) { }
        public void SnapPoint(InwSimpleVertex v1) { }

        private void Add(InwSimpleVertex v)
        {
            var c = (Array)v.coord;
            int lb = c.GetLowerBound(0);
            double lx, ly, lz;
            if (c is float[])
            {
                Array.Copy(c, lb, _c3, 0, 3);
                lx = _c3[0]; ly = _c3[1]; lz = _c3[2];
            }
            else
            {
                lx = Convert.ToDouble(c.GetValue(lb));
                ly = Convert.ToDouble(c.GetValue(lb + 1));
                lz = Convert.ToDouble(c.GetValue(lb + 2));
            }
            double wx = lx, wy = ly, wz = lz;
            var m = CurrentTransform;
            if (m != null)
            {
                wx = m[0] * lx + m[4] * ly + m[8] * lz + m[12];
                wy = m[1] * lx + m[5] * ly + m[9] * lz + m[13];
                wz = m[2] * lx + m[6] * ly + m[10] * lz + m[14];
            }
            double s = Scale;
            if (s != 1.0) { wx *= s; wy *= s; wz *= s; }
            Segments.Add(wx); Segments.Add(wy); Segments.Add(wz);
            if (wx < MinX) MinX = wx; if (wx > MaxX) MaxX = wx;
            if (wy < MinY) MinY = wy; if (wy > MaxY) MaxY = wy;
            if (wz < MinZ) MinZ = wz; if (wz > MaxZ) MaxZ = wz;
        }

        /// <summary>
        /// Reads every fragment's lines into world-space polylines (see <see cref="Polylines.Build"/>).
        /// Empty when the fragments hold no lines. <paramref name="tol"/> is in the output units.
        /// </summary>
        public static List<double[]> Read(IEnumerable<InwOaFragment3> frags, double scale, double tol)
        {
            var sink = new LineSink { Scale = scale };
            foreach (var frag in frags)
            {
                sink.CurrentTransform = MeshExtractor.ReadMatrix(frag);
                frag.GenerateSimplePrimitives(nwEVertexProperty.eNONE, sink);
                ExportTiming.Fragments++;
            }
            return Polylines.Build(sink.Segments, tol);
        }
    }
}
