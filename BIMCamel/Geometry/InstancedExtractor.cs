using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.ComApi;
using Autodesk.Navisworks.Api.Interop.ComApi;

namespace BIMCamel.Geometry
{
    /// <summary>A unique local-space (metre) mesh, shared by all its instances.</summary>
    public sealed class LocalMesh
    {
        public List<double> Vertices = new List<double>();
        public List<int> Indices = new List<int>();
        public Data.Material? Material; // surface colour (folded into the dedup key so colour variants split)
        /// <summary>Triangles before simplification; 0 = not simplified (same as Indices).</summary>
        public int SourceTriangles;
    }

    /// <summary>
    /// One placement of a fragment's local mesh: the mesh itself + its dedup key (so the exporter can
    /// dedup per output file — v-features option C), plus rotation (3 columns) + world translation
    /// (metres, pre-offset). The exporter dedups by <see cref="Key"/> within each file; repeated
    /// geometry's mesh is re-sent here per element but only written once per file.
    /// </summary>
    public sealed class MeshInstance
    {
        public LocalMesh Mesh = null!;
        public DedupKey Key;
        public double[] Rotation = new double[9]; // column-major 3x3: [c0(0..2), c1(3..5), c2(6..8)]
        public double[] Translation = new double[3];
    }

    public sealed class InstancedElement
    {
        public string Name = "";
        public Guid InstanceGuid;
        /// <summary>Tree-path key, set only when <see cref="InstanceGuid"/> is empty, so the
        /// GlobalId fallback is stable across exports.</summary>
        public string SourceKey = "";
        public List<MeshInstance> Instances = new List<MeshInstance>();
        public List<Data.IfcProp>? Properties;
        public string? ClassKey;
        public string TypeName = "", Level = "", MaterialName = "", ClassCode = "", GroupName = "";
        /// <summary>World-space polylines in metres, before the export offset (flat x,y,z,…), for
        /// an item drawn only with lines. Set only when <see cref="Instances"/> is empty.</summary>
        public List<double[]>? Lines;
        /// <summary>The item's colour, kept for line-only elements (meshes carry their own).</summary>
        public Data.Material? LineColour;
    }

    /// <summary>
    /// Fixed-size geometry dedup key: two independent 64-bit hashes over the mesh quantised to 0.1 mm
    /// plus vertex/triangle counts and colour. Public so the exporter can dedup per output file.
    /// </summary>
    public readonly struct DedupKey : IEquatable<DedupKey>
    {
        public readonly ulong H0, H1;
        public readonly int V, T;
        public DedupKey(ulong h0, ulong h1, int v, int t) { H0 = h0; H1 = h1; V = v; T = t; }
        public bool Equals(DedupKey o) => H0 == o.H0 && H1 == o.H1 && V == o.V && T == o.T;
        public override bool Equals(object? o) => o is DedupKey k && Equals(k);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = (int)(H0 ^ (H0 >> 32));
                h = h * 31 + (int)(H1 ^ (H1 >> 32));
                h = h * 31 + V; h = h * 31 + T;
                return h;
            }
        }
    }

    /// <summary>
    /// Geometry instancing (IMPLEMENTATION_PLAN.md §5/F2; v3 Part A4). Streams one element at a time:
    /// extracts each fragment's LOCAL geometry plus its local→world transform, deduplicates identical
    /// local meshes (so repeated parts — bolts, fittings… — are stored once and referenced many times
    /// via IfcMappedItem), and yields each element carrying only the geometries it newly introduced.
    /// Nothing is held for the whole model except the small dedup hash table, so peak memory is
    /// bounded regardless of model size.
    ///
    /// Dedup key = a 128-bit hash of the mesh quantized to 0.1 mm plus vertex/triangle counts (see
    /// <see cref="DedupKey"/>). UI-thread only (STA — the read API is single-threaded).
    /// </summary>
    public static class InstancedExtractor
    {
        public static IEnumerable<InstancedElement> ExtractStream(IEnumerable<ModelItem> items, double unitScale, ExtractOptions o, Action<int>? onProgress = null)
        {
            bool hasClass = o.ClassMap != null && o.ClassMap.Count > 0;
            bool hasCode = o.ClassificationMap != null && o.ClassificationMap.Count > 0;
            bool hasGroup = o.GroupMap != null && o.GroupMap.Count > 0;
            bool hasRoles = o.Roles != null && o.Roles.Any;
            int done = 0;

            // Opt-in shape cache that lets a repeated element skip its triangle reads (v5 E1).
            var cache = o.FastInstancing ? new GeometryCache(o.FastInstancingBudgetBytes) : null;
            // Simplified meshes by source key, so each unique shape is simplified once.
            var simplified = o.SimplifyTol > 0 ? new SimplifiedTable(o.SimplifyTol) : null;
            // Navisworks' own instancing: shared nodes are read once (InstanceGroups).
            var groups = new InstanceGroups();

            // Each item straight to its path when that is cheap, else one per chunk (ComScope.ChunkPaths).
            ComScope.ResetMode();
            foreach (var chunk in ComScope.Chunks(items, ComScope.ChunkSize))
            {
                var paths = new ComScope.ChunkPaths(chunk);
                for (int ci = 0; ci < chunk.Count; ci++)
                {
                    var item = chunk[ci];
                    InstancedElement? el;
                    // One unreadable item must not abort the whole export: before this, a COM failure
                    // or OutOfMemory on a single heavy mesh threw out of the iterator, leaving a
                    // truncated IFC on disk (the writer's footer/flush never ran).
                    try
                    {
                        var mine = paths.For(ci);
                        el = BuildElement(item, mine, unitScale, o, cache, simplified, groups, hasClass, hasCode, hasGroup, hasRoles);
                    }
                    catch (Exception ex) { ExportIssues.Fail(MeshExtractor.SafeName(item), ex); el = null; }

                    done++;
                    long tp = Probe.Now;
                    onProgress?.Invoke(done);
                    Probe.Add(Probe.K.Progress, tp);
                    if (el != null) yield return el;
                }
            }
        }

        /// <summary>Reads one item's instanced meshes + semantics; null when it contributes nothing.</summary>
        private static InstancedElement? BuildElement(ModelItem item, IEnumerable<InwOaPath3> comPaths, double unitScale,
                                                     ExtractOptions o, GeometryCache? cache, SimplifiedTable? simplified, InstanceGroups groups,
                                                     bool hasClass, bool hasCode, bool hasGroup, bool hasRoles)
        {
            long t = Probe.Now;
            string key = hasClass || hasCode || hasGroup ? Collect.ItemCollector.ItemKey(item, o.KeyCache) : "";
            t = Probe.Lap(Probe.K.ItemKey, t);
            var el = new InstancedElement { Name = item.DisplayName ?? "" };
            t = Probe.Lap(Probe.K.ItemName, t);
            el.InstanceGuid = item.InstanceGuid;
            t = Probe.Lap(Probe.K.ItemGuid, t);
            el.ClassKey = hasClass && o.ClassMap!.TryGetValue(key, out var ck) ? ck : null;
            var itemMat = o.Materials ? Data.PropertyHarvester.GetMaterial(item) : null; // per-item colour
            Probe.Add(Probe.K.Colour, t);

            // The fragments, gathered once. Enumerating them costs nothing near a triangle read,
            // and the count is part of the shape identity below (v5 E1).
            var frags = new List<InwOaFragment3>();
            // Only this path's own fragments: an instanced node lists every instance's. Each one's
            // instance group rides alongside, so a shape Navisworks shares is read only once.
            var fragGroups = new List<InstanceGroups.Group?>();
            foreach (InwOaPath3 path in comPaths)
            {
                var own = groups.Own(path, out var g);
                frags.AddRange(own);
                for (int i = 0; i < own.Count; i++) fragGroups.Add(g);
            }

            string? shapeKey = cache?.KeyFor(item, frags.Count, itemMat);
            CachedShape? hit = shapeKey != null ? cache!.Get(shapeKey) : null;
            // Every VerifyEvery-th occurrence is read for real and checked against the cache.
            bool verifying = hit != null && GeometryCache.DueForVerify(hit);

            int collapsedFrags;
            if (hit != null && !verifying)
            {
                collapsedFrags = ReplayCached(el, hit, frags, unitScale);
                hit.UsesSinceVerify++;
                ExportTiming.GeomReadsSkipped += frags.Count;
            }
            else
            {
                var fresh = ReadFragments(el, frags, fragGroups, unitScale, itemMat, o.WeldTol, o.MinFragmentSize, simplified);
                collapsedFrags = fresh.CollapsedFrags;

                if (verifying)
                {
                    ExportTiming.GeomVerifications++;
                    hit!.UsesSinceVerify = 0;
                    // The guess said these two occurrences are the same shape. If the real read
                    // disagrees, the shape is wrong for this key: drop it and stop trusting it.
                    // This element keeps the geometry just read, so the FILE is always correct.
                    if (!SameShape(hit, fresh)) cache!.Reject(shapeKey!);
                }
                else if (shapeKey != null && cache != null)
                {
                    cache.Store(shapeKey, fresh);
                }
            }

            if (el.Instances.Count == 0 && collapsedFrags == 0 && o.Lines)
            {
                // No triangles at all: maybe an item drawn only with lines, such as a grid line.
                // Read once more for its lines, in metres like the meshes. Only these items pay.
                el.Lines = MeshExtractor.ReadLines(frags, unitScale, o.WeldTol);
                el.LineColour = itemMat;
            }

            if (el.Instances.Count == 0 && el.Lines == null)
            {
                // Nothing survived. Distinguish "this node never had triangles" (a group or
                // annotation — normal) from "the weld ate all of it" (a real, actionable loss).
                if (collapsedFrags > 0) ExportIssues.CollapsedByWeld++; else ExportIssues.NoTriangles++;
                return null; // don't harvest or emit it
            }

            // Some parts of this element were welded away but others survived, so no element
            // was lost — counted separately so the report cannot imply phantom data loss.
            ExportIssues.CollapsedFragments += collapsedFrags;
            if (el.InstanceGuid == Guid.Empty)
            {
                t = Probe.Now;
                el.SourceKey = Collect.ItemCollector.ItemKey(item, o.KeyCache);
                Probe.Add(Probe.K.ItemKey, t);
            }

            // Ground truth: the placed instances must fit in the box Navisworks gives this item
            // (BoundsCheck). Also guards a cached shape that Fast instancing replayed wrongly.
            t = Probe.Now;
            if (el.Instances.Count > 0) CheckBounds(item, el, unitScale, 10 * o.WeldTol);
            Probe.Add(Probe.K.Hash, t);

            // Harvest only now that we know the item is actually exported — skips property reads
            // for the (often ~half) of HasGeometry leaves that produce no triangles (v4).
            long th = ExportTiming.Now;
            // ONE pass over this item's properties for both the psets and the roles (v5 E2).
            el.Properties = Data.PropertyHarvester.HarvestAndRoles(item, o.Props, o.PsetFilter, hasRoles ? o.Roles : null, out var rv);
            if (el.Properties != null) Data.PsetCatalog.Apply(el.Properties, o.ParamMap);
            if (hasRoles)
            {
                el.TypeName = rv.Type; el.Level = rv.Level; el.MaterialName = rv.Material; el.ClassCode = rv.Classification;
                if (!string.IsNullOrWhiteSpace(rv.Name)) el.Name = rv.Name.Trim();
            }
            // A set rule is an explicit decision by the user; it outranks whatever the source
            // property happened to contain.
            if (hasCode && o.ClassificationMap!.TryGetValue(key, out var cc)) el.ClassCode = cc;
            if (o.PropRules != null)
            {
                string? pk = el.ClassKey, pc = hasCode && o.ClassificationMap!.ContainsKey(key) ? el.ClassCode : null;
                long tr = ExportTiming.Now;
                Data.PropertyRules.Apply(item, o.PropRules, ref pk, ref pc);
                ExportTiming.PropRuleTicks += ExportTiming.Now - tr;
                Probe.Add(Probe.K.PropRules, tr);
                el.ClassKey = pk; if (!string.IsNullOrEmpty(pc)) el.ClassCode = pc!;
            }
            if (hasGroup && o.GroupMap!.TryGetValue(key, out var gn)) el.GroupName = gn;
            // No set rule claimed it: try the fixed rules (category, IFC class, name words) before
            // it falls to IfcBuildingElementProxy. Counted inside HarvestTicks — it is a property read.
            if (o.AutoClassify && string.IsNullOrEmpty(el.ClassKey))
            {
                long tk = ExportTiming.Now;
                var guess = Data.RuleClassifier.ClassifyItem(item, o.ClassifyUnitScale, o.CategoryCache);
                ExportTiming.ClassifyTicks += ExportTiming.Now - tk;
                if (guess is { } guessed)
                {
                    long ta = Probe.Now;
                    el.ClassKey = guessed.ClassKey;
                    el.Properties = Data.RuleClassifier.Apply(guessed, el.Properties, o.Props);
                    Probe.Add(Probe.K.ClassifyRules, ta);
                }
            }
            ExportTiming.HarvestTicks += ExportTiming.Now - th;

            return el;
        }

        /// <summary>
        /// The real thing: read every fragment's triangles, weld, hash, and build this element's
        /// instances. Also returns the shape, ready to cache. A fragment whose instance group
        /// already holds its mesh is not read at all — only placed (InstanceGroups).
        /// </summary>
        private static CachedShape ReadFragments(InstancedElement el, List<InwOaFragment3> frags, List<InstanceGroups.Group?> fragGroups,
                                                 double unitScale, Data.Material? itemMat, double weldTol, double minSize, SimplifiedTable? simplified)
        {
            var shape = new CachedShape();
            for (int fi = 0; fi < frags.Count; fi++)
            {
                var frag = frags[fi];
                var g = fragGroups[fi];
                InstanceGroups.Outcome outcome;
                List<double>? lv = null;
                List<int>? li = null;

                bool reuse = g != null && g.Result != InstanceGroups.Outcome.Unknown && !g.Distrusted
                             && ++g.UsesSinceVerify < InstanceGroups.VerifyEvery;
                if (reuse)
                {
                    outcome = g!.Result;
                    if (outcome == InstanceGroups.Outcome.Mesh) { lv = g.Mesh!.Vertices; li = g.Mesh.Indices; }
                    ExportTiming.GroupReadsShared++;
                }
                else
                {
                    outcome = ReadOne(frag, unitScale, weldTol, minSize, out lv, out li);
                    if (g != null && !g.Distrusted)
                    {
                        if (g.Result == InstanceGroups.Outcome.Unknown)
                        {
                            g.Result = outcome;
                            if (outcome == InstanceGroups.Outcome.Mesh)
                            {
                                g.Mesh = new LocalMesh { Vertices = lv!, Indices = li! };
                                g.ShapeKey = Key(g.Mesh);
                            }
                        }
                        else
                        {
                            // A sampled re-read of a shape the group already holds: must agree.
                            ExportTiming.GroupVerifications++;
                            g.UsesSinceVerify = 0;
                            bool same = outcome == g.Result &&
                                        (outcome != InstanceGroups.Outcome.Mesh || Key(new LocalMesh { Vertices = lv!, Indices = li! }).Equals(g.ShapeKey));
                            if (!same) { g.Distrusted = true; g.Mesh = null; ExportTiming.GroupMismatches++; }
                        }
                    }
                }

                if (outcome == InstanceGroups.Outcome.NoTriangles) continue;
                if (outcome == InstanceGroups.Outcome.TooSmall) { ExportIssues.TooSmall++; continue; }
                // Welding can leave every triangle degenerate (a part smaller than the
                // tolerance). Emitting that instance wrote an EMPTY IfcCartesianPointList3D
                // / CoordIndex — both are LIST [1:?], so the whole file became schema
                // invalid and strict readers (Revit) refuse it.
                if (outcome == InstanceGroups.Outcome.Collapsed) { shape.CollapsedFrags++; continue; }

                var lm = new LocalMesh { Vertices = lv!, Indices = li!, Material = itemMat };
                long th = Probe.Now;
                var dk = Key(lm);
                Probe.Add(Probe.K.Hash, th);
                if (simplified != null) simplified.Apply(ref lm, ref dk);
                shape.FragIndex.Add(fi);
                shape.Meshes.Add(lm);
                shape.Keys.Add(dk);
                shape.Bytes += GeometryCache.SizeOf(lm);

                el.Instances.Add(Place(frag, lm, dk, unitScale));
            }
            return shape;
        }

        /// <summary>Reads, filters and welds one fragment's local mesh.</summary>
        private static InstanceGroups.Outcome ReadOne(InwOaFragment3 frag, double unitScale, double weldTol, double minSize,
                                                      out List<double>? lv, out List<int>? li)
        {
            lv = null; li = null;
            long tr = ExportTiming.Now;
            // Scale folded into the read: local geometry arrives already in metres,
            // so there is no second pass and no second vertex list.
            var sink = new PrimitiveSink { Scale = unitScale }; // CurrentTransform null → LOCAL coords
            // eNONE: PrimitiveSink reads only v.coord, so asking for normals made
            // Navisworks generate and marshal a per-vertex field we then discarded.
            frag.GenerateSimplePrimitives(nwEVertexProperty.eNONE, sink);
            ExportTiming.ReadTicks += ExportTiming.Now - tr; ExportTiming.Fragments++;
            Probe.Add(Probe.K.Triangles, tr);
            if (sink.TriangleCount == 0) return InstanceGroups.Outcome.NoTriangles;

            // v6 Z7: drop screen-only detail — washers, fasteners, tiny fittings. The sink
            // already tracked the extents while reading, so the test is free.
            if (minSize > 0)
            {
                double sx = sink.MaxX - sink.MinX, sy = sink.MaxY - sink.MinY, sz = sink.MaxZ - sink.MinZ;
                if (Math.Max(sx, Math.Max(sy, sz)) < minSize) return InstanceGroups.Outcome.TooSmall;
            }

            lv = sink.Vertices;
            li = sink.Indices;
            if (weldTol > 0) { long tw = ExportTiming.Now; MeshWelder.Weld(ref lv, ref li, weldTol); ExportTiming.WeldTicks += ExportTiming.Now - tw; Probe.Add(Probe.K.Weld, tw); }
            return li.Count == 0 ? InstanceGroups.Outcome.Collapsed : InstanceGroups.Outcome.Mesh;
        }

        /// <summary>
        /// Rebuild this element from a cached shape WITHOUT reading a triangle: only each
        /// fragment's local→world matrix is read, which is one COM call and no marshalled vertices.
        /// Returns the collapsed-fragment count the original read recorded, so the issue tally does
        /// not quietly change depending on whether an occurrence hit the cache.
        /// </summary>
        private static int ReplayCached(InstancedElement el, CachedShape shape, List<InwOaFragment3> frags, double unitScale)
        {
            for (int i = 0; i < shape.Meshes.Count; i++)
            {
                int fi = shape.FragIndex[i];
                if (fi < 0 || fi >= frags.Count) continue;   // shape/fragment mismatch: skip, never guess
                el.Instances.Add(Place(frags[fi], shape.Meshes[i], shape.Keys[i], unitScale));
            }
            return shape.CollapsedFrags;
        }

        /// <summary>
        /// Simplified meshes by the content key of the welded source mesh. Simplification is
        /// deterministic, so the first occurrence of a shape is simplified and every later one
        /// (another fragment, another element) gets the same <see cref="LocalMesh"/> back. The key
        /// handed on is the source key with the tolerance mixed in: the shape still dedups exactly
        /// as before, and the revision manifest sees a change when the setting changes.
        /// </summary>
        private sealed class SimplifiedTable
        {
            private const long BudgetBytes = 256L * 1024 * 1024;   // past this, simplify again rather than keep
            private readonly Dictionary<DedupKey, LocalMesh> _done = new Dictionary<DedupKey, LocalMesh>();
            private readonly double _tol;
            private readonly ulong _salt;
            private long _bytes;

            public SimplifiedTable(double tol)
            {
                _tol = tol;
                _salt = unchecked((ulong)BitConverter.DoubleToInt64Bits(tol) * 0x9E3779B97F4A7C15UL);
            }

            public void Apply(ref LocalMesh lm, ref DedupKey key)
            {
                var src = key;
                key = new DedupKey(src.H0 ^ _salt, src.H1 ^ (_salt >> 7) ^ 0xD1B54A32D192ED03UL, src.V, src.T);
                if (_done.TryGetValue(src, out var hit)) { lm = hit; ExportTiming.SimplifyReused++; return; }

                long t = ExportTiming.Now;
                int before = lm.Indices.Count / 3;
                var v = lm.Vertices; var i = lm.Indices;
                if (MeshDecimator.Simplify(ref v, ref i, _tol) && i.Count > 0)
                    lm = new LocalMesh { Vertices = v, Indices = i, Material = lm.Material, SourceTriangles = before };
                ExportTiming.SimplifyCount(before, lm.Indices.Count / 3, ExportTiming.Now - t);
                Probe.Add(Probe.K.Simplify, t);

                long size = GeometryCache.SizeOf(lm);
                if (_bytes + size <= BudgetBytes) { _done[src] = lm; _bytes += size; }
            }
        }

        /// <summary>Places one local mesh using its fragment's local→world matrix.</summary>
        private static MeshInstance Place(InwOaFragment3 frag, LocalMesh lm, DedupKey dk, double unitScale)
        {
            // local→world matrix (model units, column-major 4x4)
            long t = Probe.Now;
            var m = MeshExtractor.ReadMatrix(frag);
            Probe.Add(Probe.K.Matrix, t);
            var inst = new MeshInstance();
            if (m == null)
            {
                inst.Rotation = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
                inst.Translation = new double[] { 0, 0, 0 };
            }
            else
            {
                inst.Rotation = new[] { m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10] };
                inst.Translation = new[] { m[12] * unitScale, m[13] * unitScale, m[14] * unitScale };
            }

            // IfcCartesianTransformationOperator3D carries ONE uniform scale, and the writer used
            // to put the average of the three axis lengths there — a block stretched 2x along one
            // axis came out uniformly 1.33x. Such a placement is baked into the vertices instead:
            // the mesh then has its own key (identical stretched copies still share it) and is
            // placed by translation alone.
            if (!IsSimilarity(inst.Rotation))
            {
                t = Probe.Now;
                lm = Bake(lm, inst.Rotation);
                dk = Key(lm);
                Probe.Add(Probe.K.Hash, t);
                inst.Rotation = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
                ExportIssues.BakedTransforms++;
            }
            else if (Det(inst.Rotation) < 0)
            {
                // A mirrored copy (a mirrored link, group or family instance). Its matrix is a
                // reflection, which IfcCartesianTransformationOperator3D cannot carry reliably:
                // viewers rebuild a right-handed frame from Axis1/Axis3, so the copy came out
                // rotated instead of mirrored and looked distorted or misplaced. The matrix is
                // split as M = (M·F)·F with F = flip of local Z: F is baked into the mesh (once
                // per source mesh, so every mirrored copy still shares one shape) and M·F, a
                // proper rotation, is what gets written.
                t = Probe.Now;
                var mir = Mirrored.GetValue(lm, MirrorZ);
                Probe.Add(Probe.K.Hash, t);
                lm = mir.Mesh; dk = mir.Key;
                inst.Rotation[6] = -inst.Rotation[6]; inst.Rotation[7] = -inst.Rotation[7]; inst.Rotation[8] = -inst.Rotation[8];
            }
            inst.Mesh = lm;
            inst.Key = dk;   // the exporter dedups by this key, per output file (option C)
            return inst;
        }

        /// <summary>True when the 3x3 is a rotation (or mirror) times one uniform scale. A mirror
        /// passes here but is split off by the caller before writing.</summary>
        private static bool IsSimilarity(double[] r)
        {
            double sx = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
            double sy = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]);
            double sz = Math.Sqrt(r[6] * r[6] + r[7] * r[7] + r[8] * r[8]);
            double s = (sx + sy + sz) / 3.0;
            if (!(s > 1e-12)) return false;
            // Navisworks stores single-precision matrices; 1e-5 clears their rounding and is far
            // below any stretch a person would see (10 µm per metre).
            const double tol = 1e-5;
            if (Math.Abs(sx - s) > tol * s || Math.Abs(sy - s) > tol * s || Math.Abs(sz - s) > tol * s) return false;
            double s2 = s * s;
            return Math.Abs(r[0] * r[3] + r[1] * r[4] + r[2] * r[5]) <= tol * s2
                && Math.Abs(r[0] * r[6] + r[1] * r[7] + r[2] * r[8]) <= tol * s2
                && Math.Abs(r[3] * r[6] + r[4] * r[7] + r[5] * r[8]) <= tol * s2;
        }

        private sealed class MirroredMesh { public LocalMesh Mesh = null!; public DedupKey Key; }

        /// <summary>Each source mesh's Z-mirrored twin, made once and shared by all its mirrored
        /// copies. Weak keys: an entry lives only as long as its source mesh.</summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LocalMesh, MirroredMesh> Mirrored =
            new System.Runtime.CompilerServices.ConditionalWeakTable<LocalMesh, MirroredMesh>();

        private static MirroredMesh MirrorZ(LocalMesh lm)
        {
            var m = Bake(lm, new double[] { 1, 0, 0, 0, 1, 0, 0, 0, -1 });
            m.SourceTriangles = lm.SourceTriangles;
            return new MirroredMesh { Mesh = m, Key = Key(m) };
        }

        private static double Det(double[] r)
            => r[0] * (r[4] * r[8] - r[5] * r[7]) - r[3] * (r[1] * r[8] - r[2] * r[7]) + r[6] * (r[1] * r[5] - r[2] * r[4]);

        /// <summary>The local mesh with a 3x3 (column-major) applied to every vertex. A mirroring
        /// map turns triangles inside out, so their winding is reversed to keep normals outward.</summary>
        private static LocalMesh Bake(LocalMesh lm, double[] r)
        {
            var v = lm.Vertices;
            var nv = new List<double>(v.Count);
            for (int i = 0; i + 2 < v.Count; i += 3)
            {
                double x = v[i], y = v[i + 1], z = v[i + 2];
                nv.Add(r[0] * x + r[3] * y + r[6] * z);
                nv.Add(r[1] * x + r[4] * y + r[7] * z);
                nv.Add(r[2] * x + r[5] * y + r[8] * z);
            }
            double det = Det(r);
            var idx = lm.Indices;
            if (det < 0)
            {
                idx = new List<int>(lm.Indices.Count);
                for (int k = 0; k + 2 < lm.Indices.Count; k += 3)
                { idx.Add(lm.Indices[k]); idx.Add(lm.Indices[k + 2]); idx.Add(lm.Indices[k + 1]); }
            }
            return new LocalMesh { Vertices = nv, Indices = idx, Material = lm.Material };
        }

        /// <summary>World box of everything this element places, checked against Navisworks'.</summary>
        private static void CheckBounds(ModelItem item, InstancedElement el, double unitScale, double slack)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue;
            double x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
            foreach (var inst in el.Instances)
            {
                var r = inst.Rotation; var t = inst.Translation; var v = inst.Mesh.Vertices;
                for (int i = 0; i + 2 < v.Count; i += 3)
                {
                    double x = v[i], y = v[i + 1], z = v[i + 2];
                    double wx = r[0] * x + r[3] * y + r[6] * z + t[0];
                    double wy = r[1] * x + r[4] * y + r[7] * z + t[1];
                    double wz = r[2] * x + r[5] * y + r[8] * z + t[2];
                    if (wx < x0) x0 = wx; if (wx > x1) x1 = wx;
                    if (wy < y0) y0 = wy; if (wy > y1) y1 = wy;
                    if (wz < z0) z0 = wz; if (wz > z1) z1 = wz;
                }
            }
            BoundsCheck.Check(item, unitScale, slack, x0, y0, z0, x1, y1, z1);
        }

        /// <summary>
        /// Did the cached shape and a fresh read of another occurrence actually produce the same
        /// geometry? Compares the 128-bit content hashes, fragment for fragment — the same keys the
        /// exporter dedups on, so agreement here IS agreement about what would be written.
        /// </summary>
        private static bool SameShape(CachedShape cached, CachedShape fresh)
        {
            if (cached.Meshes.Count != fresh.Meshes.Count) return false;
            if (cached.CollapsedFrags != fresh.CollapsedFrags) return false;
            for (int i = 0; i < cached.Keys.Count; i++)
            {
                if (cached.FragIndex[i] != fresh.FragIndex[i]) return false;
                if (!cached.Keys[i].Equals(fresh.Keys[i])) return false;
            }
            return true;
        }

        /// <summary>
        /// Content key for one local mesh, in a single hashing pass. Colour is folded in, so
        /// identical geometry in two colours stays two unique meshes (each styled once on its
        /// own IfcRepresentationMap).
        /// </summary>
        private static DedupKey Key(LocalMesh lm)
        {
            const ulong P0 = 1099511628211UL, P1 = 1099511628219UL; // two distinct odd multipliers
            ulong h0 = 14695981039346656037UL;
            ulong h1 = 1469598103934665600UL ^ 0x9E3779B97F4A7C15UL;

            var verts = lm.Vertices;
            for (int i = 0; i < verts.Count; i++)
            {
                ulong q = (ulong)(long)Math.Round(verts[i] * 10000.0); // quantise to 0.1 mm
                h0 = (h0 ^ q) * P0;
                h1 = (h1 ^ q) * P1;
            }
            var idx = lm.Indices;
            for (int i = 0; i < idx.Count; i++)
            {
                ulong q = (uint)idx[i];
                h0 = (h0 ^ q) * P0;
                h1 = (h1 ^ q) * P1;
            }

            // Fold quantised colour in so identical geometry in different colours becomes distinct
            // unique meshes (each styled once on its IfcRepresentationMap) — v4 D.
            if (lm.Material is Data.Material m)
            {
                ulong c = (ulong)(uint)(
                    ((long)Math.Round(m.R * 255) << 24) | ((long)Math.Round(m.G * 255) << 16) |
                    ((long)Math.Round(m.B * 255) << 8) | (long)Math.Round(m.Transparency * 255));
                h0 = (h0 ^ c) * P0; h1 = (h1 ^ c) * P1;
            }
            return new DedupKey(h0, h1, verts.Count / 3, idx.Count / 3);
        }
    }
}
