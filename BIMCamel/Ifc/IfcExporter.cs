using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BIMCamel.Data;
using BIMCamel.Geometry;
using static BIMCamel.Ifc.StreamingStepWriter;

namespace BIMCamel.Ifc
{
    public sealed class ExportSummary
    {
        public int ElementCount, TriangleCount;
        /// <summary>Placed triangles before mesh simplification; equals TriangleCount when it is off.</summary>
        public long SourceTriangleCount;
        public long FileSizeBytes;
        public IfcSchema Schema;
        public string Path = "";
        public double OffsetX, OffsetY, OffsetZ;
        public bool GeorefWritten;
        public string BasePointMode = "";
        public double RotationDeg;
        public bool Instanced;
        public int UniqueGeometries, InstanceCount;
        /// <summary>Element-level instancing: elements whose parts were merged into one shape, and
        /// how many distinct merged shapes that needed (the rest reuse one already written).</summary>
        public int MergedElements, MergedShapes;
        public int StoreyCount, TypeCount, MaterialCount, ClassificationCount;
        public bool QuantitiesWritten;
        public int PsetUnique, PsetRefs; // F3 dedup: distinct property sets written vs element→pset assignments
        public int PropValueReuses;      // property values pointed at instead of written again
        public int QtyUnique, QtyRefs;   // v6 Z2 dedup: the same, for base quantities
        /// <summary>v6 Z3: occurrences whose pset property NAMES differed from their type's, so the
        /// type-sharing could not express them. Zero means the export is exactly faithful.</summary>
        public int TypeShareNameMismatch;
        /// <summary>v6 Z3: property sets hoisted onto IfcElementType.HasPropertySets.</summary>
        public int TypeSharedPsets;
        public readonly List<string> Files = new(); // all output files (≥1; >1 when size-split)
        public int FileCount => Files.Count;

        // ── class-mapping outcome (F12/#12) ────────────────────────────────────────────────
        /// <summary>Elements written as their mapped IFC class.</summary>
        public int MappedCount;
        /// <summary>Elements that fell back to IfcBuildingElementProxy because no rule matched.</summary>
        public int ProxyUnmapped;
        /// <summary>
        /// Elements the user DID map, but which still exported as a proxy because the target class
        /// has no usable IFC2x3 entity. Silent before v0.8.4 — a careful mapping could produce a
        /// file of proxies with no warning anywhere.
        /// </summary>
        public int ProxyDegraded2x3;
        /// <summary>
        /// Elements whose GlobalId was already taken in this export (the same NWC appended twice,
        /// two leaves carrying one instance GUID) and were given a derived one instead. Writing the
        /// duplicate made the whole file invalid; the validator only said so afterwards.
        /// </summary>
        public int GuidCollisions;
        /// <summary>Distinct IFC entity name → element count, for the report breakdown.</summary>
        public readonly Dictionary<string, int> ByEntity = new(StringComparer.Ordinal);

        public int ProxyTotal => ProxyUnmapped + ProxyDegraded2x3;
        public double ProxyPercent => ElementCount > 0 ? 100.0 * ProxyTotal / ElementCount : 0;

        /// <summary>Set when georeferencing was requested but no CRS or survey point was supplied.</summary>
        public bool GeorefSkippedNoData;
        public string CrsName = "";
        public double SurveyE, SurveyN, SurveyH;

        /// <summary>Navisworks sets exported as IfcGroup / IfcSystem / IfcZone.</summary>
        public int GroupCount;

        /// <summary>Elements written as curves (IfcGeometricCurveSet) because they are drawn only
        /// with lines: grid lines, reference and centre lines.</summary>
        public int CurveElements;

        /// <summary>Comparison against the previous export's manifest, when there was one.</summary>
        public RevisionManifest.Diff? Revision;

        /// <summary>True when a change list was written beside the IFC.</summary>
        public bool ChangesWritten;
    }

    /// <summary>
    /// Phase-1+ exporter. Produces a structured IFC: spatial tree (multi-storey from a level
    /// property), occurrences (typed via set→class mapping) with ObjectType, base quantities
    /// computed from the mesh (IfcElementQuantity), property sets, materials
    /// (IfcRelAssociatesMaterial), and — IFC4 only — type objects (IfcRelDefinesByType) and
    /// classification (IfcRelAssociatesClassification). See IFC_STRUCTURE_NOTES.md.
    /// </summary>
    public static class IfcExporter
    {
        // Collected per emitted occurrence, for post-loop relationship batching.
        private struct Occ { public int Id; public string ClassKey, TypeName, Material, ClassCode, Group; }

        public static ExportSummary Export(
            string basePath, IfcSchema schema, IEnumerable<ElementMesh> elements,
            string author, double unitScale, CoordOptions coords, bool computeQuantities, int coordDecimals,
            (double x, double y, double z) geomMin, SpatialNames? names = null, long splitLimitBytes = 0, ExportSummary? summary = null,
            bool shareTypeProps = false)
        {
            names ??= new SpatialNames();
            summary ??= new ExportSummary();
            var meshWriter = MakeWriter(schema);
            ComputeOffset(coords, geomMin, out double minX, out double minY, out double minZ);
            var t = new CoordTransform(unitScale, minX, minY, minZ);
            // Only write georeferencing when the user actually supplied some: an IfcMapConversion
            // that says "the origin is at the origin in an unnamed CRS" is noise at best.
            bool georef = coords.WriteGeoref && schema == IfcSchema.Ifc4 && coords.HasGeorefData;
            bool split = splitLimitBytes > 0;
            // One manifest per EXPORT, not per split part — the parts are one deliverable.
            var previous = RevisionManifest.Load(basePath);
            var manifest = new RevisionManifest { Schema = schema == IfcSchema.Ifc4 ? "IFC4" : "IFC2X3", Written = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
            var guids = new HashSet<Guid>();

            int part = 1;
            var doc = new Doc(PartPath(basePath, part, split), coordDecimals, schema, coords, minX, minY, minZ, georef, author, names, manifest, shareTypeProps, guids);
            bool needRoll = false;
            int index = 0;
            foreach (var el in elements)
            {
                index++;
                if (el.Indices.Count == 0 && el.Lines == null) continue;
                // Roll lazily before the next element once the soft limit was crossed — avoids an
                // empty trailing part if the limit trips on the very last element (v-features F2).
                if (needRoll)
                {
                    doc.Finish(schema, computeQuantities, summary);
                    doc = new Doc(PartPath(basePath, ++part, split), coordDecimals, schema, coords, minX, minY, minZ, georef, author, names, manifest, shareTypeProps, guids);
                    needRoll = false;
                }
                WriteMeshElement(doc, schema, meshWriter, el, t, unitScale, computeQuantities, index);
                if (split && doc.W.BytesWritten >= splitLimitBytes) needRoll = true;
            }
            doc.Finish(schema, computeQuantities, summary);
            SaveManifest(basePath, manifest, previous, summary);
            FillSummaryMeta(summary, schema, minX, minY, minZ, georef, coords, false);
            return summary;
        }

        public static ExportSummary ExportInstanced(
            string basePath, IfcSchema schema, IEnumerable<InstancedElement> elements, string author, double unitScale, CoordOptions coords, bool computeQuantities, int coordDecimals,
            (double x, double y, double z) geomMin, SpatialNames? names = null, long splitLimitBytes = 0, ExportSummary? summary = null,
            bool shareTypeProps = false, int mergePartsAbove = 0)
        {
            names ??= new SpatialNames();
            summary ??= new ExportSummary();
            var meshWriter = MakeWriter(schema);
            var identity = new CoordTransform(1.0, 0, 0, 0);
            ComputeOffset(coords, geomMin, out double minX, out double minY, out double minZ);
            // Only write georeferencing when the user actually supplied some: an IfcMapConversion
            // that says "the origin is at the origin in an unnamed CRS" is noise at best.
            bool georef = coords.WriteGeoref && schema == IfcSchema.Ifc4 && coords.HasGeorefData;
            bool split = splitLimitBytes > 0;
            // One manifest per EXPORT, not per split part — the parts are one deliverable.
            var previous = RevisionManifest.Load(basePath);
            var manifest = new RevisionManifest { Schema = schema == IfcSchema.Ifc4 ? "IFC4" : "IFC2X3", Written = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
            var guids = new HashSet<Guid>();

            int part = 1;
            var doc = new Doc(PartPath(basePath, part, split), coordDecimals, schema, coords, minX, minY, minZ, georef, author, names, manifest, shareTypeProps, guids);
            bool needRoll = false;
            int index = 0;
            foreach (var el in elements)
            {
                index++;
                if (el.Instances.Count == 0 && el.Lines == null) continue;
                if (needRoll)
                {
                    doc.Finish(schema, computeQuantities, summary);
                    doc = new Doc(PartPath(basePath, ++part, split), coordDecimals, schema, coords, minX, minY, minZ, georef, author, names, manifest, shareTypeProps, guids);
                    needRoll = false;
                }
                WriteInstancedElement(doc, schema, meshWriter, el, identity, minX, minY, minZ, computeQuantities, index, mergePartsAbove);
                if (split && doc.W.BytesWritten >= splitLimitBytes) needRoll = true;
            }
            doc.Finish(schema, computeQuantities, summary);
            SaveManifest(basePath, manifest, previous, summary);
            FillSummaryMeta(summary, schema, minX, minY, minZ, georef, coords, true);
            return summary;
        }

        // ── per-file session + element writers (shared by single, split, and batch export) ──────
        private struct GeomDef { public int RepMapId; public MeshQty Qty; public int Tri, SrcTri; }

        /// <summary>Triangles a mesh had before simplification.</summary>
        private static int SourceTris(LocalMesh m) => m.SourceTriangles > 0 ? m.SourceTriangles : m.Indices.Count / 3;

        /// <summary>
        /// One output IFC file's writing state. The exporter rolls to a fresh Doc when the soft size
        /// limit is crossed; each Doc is a complete, standalone IFC (own header/skeleton/footer and
        /// its own instancing + pset dedup). Per-file dedup (option C) keeps memory bounded across a
        /// split: geometry that spans a boundary is simply re-emitted in each part.
        /// </summary>
        private sealed class Doc
        {
            public readonly StreamingStepWriter W;
            /// <summary>Owns the writer, and the ZIP archive behind it when the output is
            /// .ifczip (v6 Z1). Disposed by Finish — never dispose W directly.</summary>
            private readonly IfcSource.Handle _out;
            public readonly SkelBase S;
            public readonly StoreyTable Storeys;
            public readonly Ids Id;
            public readonly RevisionManifest Manifest;
            public readonly List<Occ> Occ = new();
            public readonly Dictionary<int, List<int>> ByStorey = new();
            public readonly PsetDedup Psets = new();
            public readonly QtyDedup Qtys = new();                                 // v6 Z2
            public readonly TypeShare Shared;                                      // v6 Z3
            public readonly Dictionary<(long, long, long), int> DirCache = new();   // instanced: shared IfcDirection
            public readonly Dictionary<DedupKey, GeomDef> Geom = new();             // instanced: per-file dedup
            public readonly Dictionary<DedupKey, GeomDef> ElemGeom = new();         // element-level: merged shapes
            public readonly Dictionary<(double, double, double, double), int> Styles = new(); // colour → shared style
            public readonly Dictionary<(double, double, double), int> CurveStyles = new(); // colour → shared curve style
            /// <summary>Every GlobalId written so far in this EXPORT — shared by split parts, which
            /// together are one deliverable. Guid, not its 22-char text, to keep it small.</summary>
            public readonly HashSet<Guid> Guids;
            public int Elem, Tris, Insts, UniqueGeom, MergedElems, MergedShapes, Curves;
            public long SrcTris;
            public int Mapped, ProxyUnmapped, ProxyDegraded, GuidCollisions;
            public readonly Dictionary<string, int> ByEntity = new(StringComparer.Ordinal);
            private readonly string _path;
            private readonly string _classSystem;
            private readonly string _classSource;
            private readonly string _classEdition;
            private readonly string _classEditionDate;
            private readonly string _classLocation;
            private readonly string _groupEntity;

            public Doc(string path, int coordDecimals, IfcSchema schema, CoordOptions coords,
                       double minX, double minY, double minZ, bool georef, string author, SpatialNames names,
                       RevisionManifest manifest, bool shareTypeProps, HashSet<Guid> guids)
            {
                Manifest = manifest;
                Guids = guids;
                // Type objects are IFC4-only in this exporter, so there is nowhere to hang shared
                // property sets on 2x3 — the flag is simply inert there (v6 Z3).
                Shared = new TypeShare(shareTypeProps && schema == IfcSchema.Ifc4);
                _path = path;
                _classSystem = names.ClassificationSystem;
                _classSource = names.ClassificationSource;
                _classEdition = names.ClassificationEdition;
                _classEditionDate = names.ClassificationEditionDate;
                _classLocation = names.ClassificationLocation;
                _groupEntity = names.GroupEntity;
                _out = IfcSource.Create(path, coordDecimals);
                W = _out.Writer;
                // The header names the .ifc, not the archive: inside an .ifczip the entry is the
                // IFC file and that is the name a reader will report.
                W.WriteHeader(schema, System.IO.Path.GetFileNameWithoutExtension(path) + ".ifc", author);
                // Salted by PROJECT, deliberately not by file name: a revision exported as
                // "model_P04.ifc" must reuse the ids from "model_P03.ifc" or the diff is worthless.
                // Split parts therefore share their skeleton ids, which is correct — they describe
                // the same project, site, building and storeys.
                Id = new Ids(names.Project);
                S = WriteSkeletonBase(W, Id, schema, coords, minX, minY, minZ, georef, author, names);
                Storeys = new StoreyTable(W, Id, S, names, minZ);
            }

            public void Finish(IfcSchema schema, bool computeQuantities, ExportSummary sum)
            {
                WriteSpatialContainment(W, Id, S.Owner, ByStorey, Storeys);
                WriteDeferredPsetRels(W, Id, S.Owner, Psets, sum);
                WriteDeferredQtyRels(W, Id, S.Owner, Qtys, sum);
                FinishRelationships(W, Id, schema, S.Owner, Occ, sum,
                    new ClassId(_classSystem, _classSource, _classEdition, _classEditionDate, _classLocation),
                    _groupEntity, Shared);
                sum.TypeShareNameMismatch += Shared.NameMismatch;
                Storeys.WriteAggregation();
                W.WriteFooter();
                _out.Dispose();   // flushes the writer, then finalises the archive
                sum.Files.Add(_path);
                sum.ElementCount += Elem; sum.TriangleCount += Tris; sum.SourceTriangleCount += SrcTris;
                sum.InstanceCount += Insts; sum.UniqueGeometries += UniqueGeom;
                sum.MergedElements += MergedElems; sum.MergedShapes += MergedShapes;
                sum.MappedCount += Mapped; sum.ProxyUnmapped += ProxyUnmapped; sum.ProxyDegraded2x3 += ProxyDegraded;
                sum.GuidCollisions += GuidCollisions;
                sum.CurveElements += Curves;
                foreach (var kv in ByEntity) { sum.ByEntity.TryGetValue(kv.Key, out int n); sum.ByEntity[kv.Key] = n + kv.Value; }
                if (Storeys.Count > sum.StoreyCount) sum.StoreyCount = Storeys.Count;
                if (computeQuantities && Elem > 0) sum.QuantitiesWritten = true;
                try { sum.FileSizeBytes += new System.IO.FileInfo(_path).Length; } catch { }
            }
        }

        private static void WriteMeshElement(Doc d, IfcSchema schema, IMeshWriter mw, ElementMesh el, CoordTransform t, double unitScale, bool computeQuantities, int index)
        {
            if (el.Lines != null && el.Indices.Count == 0)
            {
                WriteCurveElement(d, schema, el.Lines, el.Material, t, el.InstanceGuid, el.SourceKey, el.Name, el.Properties,
                    el.ClassKey, el.TypeName, el.Level, el.MaterialName, el.ClassCode, el.GroupName, index);
                return;
            }
            var w = d.W;
            var (storeyId, storeyPlace, storeyAxis) = d.Storeys.Get(el.Level);
            long tg = ExportTiming.Now;
            int item = mw.WriteMesh(w, el, t);
            ExportTiming.GeomWriteTicks += ExportTiming.Now - tg;
            if (el.Material != null) WriteStyle(w, schema, d.Styles, item, el.Material);
            int rep = WriteShapeRep(w, d.S.Ctx, mw.RepresentationType, item);
            int prodShape = WriteProdShape(w, rep);
            // storeyAxis cancels the storey's own elevation, so raising a storey to its real height
            // repositions the storey without moving the geometry hanging off it.
            int place = WriteLocalPlacement(w, storeyPlace, storeyAxis);
            string guid = StableGuid(d, el.InstanceGuid, el.SourceKey, el.Name, index);
            int id = WriteElement(d, w, schema, el.ClassKey, el.TypeName, guid, d.S.Owner, el.Name, place, prodShape);
            long tp = ExportTiming.Now;
            if (el.Properties != null && el.Properties.Count > 0) RegisterPropertySets(w, d.Id, d.S.Owner, id, el.Properties, d.Psets, d.Shared, TypeKeyOf(el.ClassKey, el.TypeName), el.TypeName);
            ExportTiming.PropWriteTicks += ExportTiming.Now - tp;
            if (computeQuantities)
            {
                long tq = ExportTiming.Now;
                // The extractor already accumulated these while welding (v5 E4), so the mesh is
                // not walked again here; Quantities is null only when nothing welded it.
                var q = el.Quantities ?? MeshQuantities.Compute(el.Vertices, el.Indices, unitScale);
                RegisterQuantities(w, d.Id, schema, d.S.Owner, id, q, el.ClassKey, d.Qtys);
                ExportTiming.QtyWriteTicks += ExportTiming.Now - tq;
            }
            if (!d.ByStorey.TryGetValue(storeyId, out var lst)) { lst = new List<int>(); d.ByStorey[storeyId] = lst; }
            lst.Add(id);
            d.Occ.Add(new Occ { Id = id, ClassKey = el.ClassKey ?? "", TypeName = el.TypeName ?? "", Material = el.MaterialName ?? "", ClassCode = el.ClassCode ?? "", Group = el.GroupName ?? "" });

            // Revision signature. Geometry is hashed from the vertices themselves — they are
            // already in memory here, so this is one extra pass over coordinates we have.
            var hm = RevisionManifest.Hasher.Start();
            HashSemantics(ref hm, el.ClassKey, el.TypeName, el.Level, el.MaterialName, el.ClassCode, el.GroupName);
            hm.Add(el.Indices.Count);
            for (int i = 0; i < el.Vertices.Count; i++) hm.Add(el.Vertices[i]);
            d.Manifest.Put(guid, hm.Value, el.Name, el.TypeName);

            d.Tris += el.Indices.Count / 3; d.Elem++;
            d.SrcTris += el.SourceTriangles > 0 ? el.SourceTriangles : el.Indices.Count / 3;
        }

        private static void WriteInstancedElement(Doc d, IfcSchema schema, IMeshWriter mw, InstancedElement el, CoordTransform identity, double minX, double minY, double minZ, bool computeQuantities, int index, int mergePartsAbove)
        {
            var w = d.W;
            // Defence in depth: an instance whose mesh has no triangles would emit an empty
            // IfcCartesianPointList3D / CoordIndex. Both are LIST [1:?], so an empty aggregate
            // makes the whole file schema-invalid and strict readers reject it. The extractor
            // already filters these out; never write one even if a caller slips one through.
            if (el.Instances.All(i => i.Mesh == null || i.Mesh.Indices.Count == 0))
            {
                // An item drawn only with lines (a grid line): written as curves, in metres
                // before the offset like every instance translation.
                if (el.Lines != null)
                    WriteCurveElement(d, schema, el.Lines, el.LineColour, new CoordTransform(1.0, minX, minY, minZ), el.InstanceGuid, el.SourceKey, el.Name, el.Properties,
                        el.ClassKey, el.TypeName, el.Level, el.MaterialName, el.ClassCode, el.GroupName, index);
                return;
            }

            var (storeyId, storeyPlace, storeyAxis) = d.Storeys.Get(el.Level);
            var mapped = new List<int>(el.Instances.Count);
            // Quantities are accumulated in WORLD space across every instance. Before v0.8.4 the
            // volume/area sums ignored each instance's scale factor and the size came from the
            // FIRST unique geometry's LOCAL box — so an instanced element reported a different
            // size and volume than the very same element exported with instancing off.
            double vol = 0, area = 0;
            var box = new WorldBox();
            var parts = el.Instances.Where(i => i.Mesh != null && i.Mesh.Indices.Count > 0).ToList();
            if (mergePartsAbove > 0 && parts.Count > mergePartsAbove)
                WriteMergedParts(d, schema, mw, parts, identity, minX, minY, minZ, computeQuantities, mapped, ref vol, ref area, ref box);
            else
            foreach (var inst in el.Instances)
            {
                if (inst.Mesh == null || inst.Mesh.Indices.Count == 0) continue;
                if (!d.Geom.TryGetValue(inst.Key, out var gd)) // first sighting IN THIS FILE → define it
                {
                    var lm = inst.Mesh;
                    long tg = ExportTiming.Now;
                    int item = mw.WriteMesh(w, new ElementMesh { Vertices = lm.Vertices, Indices = lm.Indices }, identity);
                    if (lm.Material != null) WriteStyle(w, schema, d.Styles, item, lm.Material); // colour shared by all instances (v4 D)
                    int rep0 = WriteShapeRep(w, d.S.Ctx, mw.RepresentationType, item);
                    // The world axis (origin, $, $) is exactly the mapping origin every map needs, so they share
                    // it instead of writing one IfcAxis2Placement3D per unique geometry.
                    int mapOrigin = d.S.Axis;
                    int repMap = w.Begin("IFCREPRESENTATIONMAP");
                    w.RefTok(mapOrigin); w.Sep(); w.RefTok(rep0); w.End();
                    ExportTiming.GeomWriteTicks += ExportTiming.Now - tg;
                    long tq0 = ExportTiming.Now;
                    // Per UNIQUE geometry (102,384 on the prova), not per instance (683,917) — so
                    // this one stays in the writer rather than folding into the per-fragment weld,
                    // where it would be computed 6.7x more often (v5 E4).
                    var qy = computeQuantities ? MeshQuantities.Compute(lm.Vertices, lm.Indices, 1.0) : default;
                    ExportTiming.QtyWriteTicks += ExportTiming.Now - tq0;
                    gd = new GeomDef { RepMapId = repMap, Qty = qy, Tri = lm.Indices.Count / 3, SrcTri = SourceTris(lm) };
                    d.Geom[inst.Key] = gd; d.UniqueGeom++;
                }
                int cto = WriteTransform(w, inst, minX, minY, minZ, d.DirCache);
                mapped.Add(WriteMappedItem(w, gd.RepMapId, cto));
                if (computeQuantities)
                {
                    double s = InstanceScale(inst.Rotation);
                    vol += gd.Qty.Volume * s * s * s;   // volume scales with the cube,
                    area += gd.Qty.Area * s * s;        // area with the square
                    box.AddTransformed(gd.Qty, inst.Rotation, inst.Translation, minX, minY, minZ);
                }
                d.Tris += gd.Tri; d.SrcTris += gd.SrcTri; d.Insts++;
            }
            int rep = WriteMappedShapeRep(w, d.S.Ctx, mapped);
            int prodShape = WriteProdShape(w, rep);
            int place = WriteLocalPlacement(w, storeyPlace, storeyAxis);
            string guid = StableGuid(d, el.InstanceGuid, el.SourceKey, el.Name, index);
            int id = WriteElement(d, w, schema, el.ClassKey, el.TypeName, guid, d.S.Owner, el.Name, place, prodShape);
            long tp = ExportTiming.Now;
            if (el.Properties != null && el.Properties.Count > 0) RegisterPropertySets(w, d.Id, d.S.Owner, id, el.Properties, d.Psets, d.Shared, TypeKeyOf(el.ClassKey, el.TypeName), el.TypeName);
            ExportTiming.PropWriteTicks += ExportTiming.Now - tp;
            if (computeQuantities)
            {
                long tq = ExportTiming.Now;
                RegisterQuantities(w, d.Id, schema, d.S.Owner, id,
                    new MeshQty { Volume = vol, Area = area, Dx = box.Dx, Dy = box.Dy, Dz = box.Dz }, el.ClassKey, d.Qtys);
                ExportTiming.QtyWriteTicks += ExportTiming.Now - tq;
            }
            if (!d.ByStorey.TryGetValue(storeyId, out var lst)) { lst = new List<int>(); d.ByStorey[storeyId] = lst; }
            lst.Add(id);
            d.Occ.Add(new Occ { Id = id, ClassKey = el.ClassKey ?? "", TypeName = el.TypeName ?? "", Material = el.MaterialName ?? "", ClassCode = el.ClassCode ?? "", Group = el.GroupName ?? "" });

            // Revision signature. Each instance already carries a 128-bit content hash of its
            // mesh, so folding those in with the placements costs nothing and is stronger than
            // any summary statistic would be.
            var hm = RevisionManifest.Hasher.Start();
            HashSemantics(ref hm, el.ClassKey, el.TypeName, el.Level, el.MaterialName, el.ClassCode, el.GroupName);
            foreach (var inst in el.Instances)
            {
                if (inst.Mesh == null || inst.Mesh.Indices.Count == 0) continue;
                hm.Add((long)inst.Key.H0); hm.Add((long)inst.Key.H1); hm.Add(inst.Key.V); hm.Add(inst.Key.T);
                for (int i = 0; i < 9; i++) hm.Add(inst.Rotation[i]);
                for (int i = 0; i < 3; i++) hm.Add(inst.Translation[i]);
            }
            d.Manifest.Put(guid, hm.Value, el.Name, el.TypeName);

            d.Elem++;
        }

        /// <summary>
        /// An element drawn only with lines — a grid line, a reference or centre line — written
        /// as an IfcGeometricCurveSet of IfcPolyline in a 'Body' representation, so viewers draw
        /// it where the model has it. Everything else (storey, properties, class, group, type,
        /// GlobalId, revision signature) is the same as for a meshed element. No quantities: a
        /// line has no volume or area, and a Qto set of zeros would only mislead.
        /// </summary>
        private static void WriteCurveElement(Doc d, IfcSchema schema, List<double[]> lines, Material? colour, CoordTransform t,
            Guid instanceGuid, string sourceKey, string name, List<IfcProp>? props,
            string? classKey, string typeName, string level, string materialName, string classCode, string groupName, int index)
        {
            var w = d.W;
            var (storeyId, storeyPlace, storeyAxis) = d.Storeys.Get(level);
            long tg = ExportTiming.Now;
            var curves = new List<int>(lines.Count);
            foreach (var pl in lines)
            {
                int n = pl.Length / 3;
                if (n < 2) continue;
                var pts = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int id = w.Begin("IFCCARTESIANPOINT");
                    w.Tok('(');
                    w.WriteReal(t.X(pl[i * 3])); w.Sep();
                    w.WriteReal(t.Y(pl[i * 3 + 1])); w.Sep();
                    w.WriteReal(t.Z(pl[i * 3 + 2]));
                    w.Tok(')');
                    w.End();
                    pts[i] = id;
                }
                int poly = w.Begin("IFCPOLYLINE");
                w.Tok('(');
                for (int i = 0; i < n; i++) { if (i > 0) w.Sep(); w.RefTok(pts[i]); }
                w.Tok(')');
                w.End();
                curves.Add(poly);
            }
            if (curves.Count == 0) return;   // IfcGeometricCurveSet.Elements is SET [1:?]
            int set = w.Begin("IFCGEOMETRICCURVESET");
            w.Tok('(');
            for (int i = 0; i < curves.Count; i++) { if (i > 0) w.Sep(); w.RefTok(curves[i]); }
            w.Tok(')');
            w.End();
            if (colour != null) WriteCurveStyle(w, schema, d.CurveStyles, set, colour);
            int rep = WriteShapeRep(w, d.S.Ctx, "GeometricCurveSet", set);
            ExportTiming.GeomWriteTicks += ExportTiming.Now - tg;
            int prodShape = WriteProdShape(w, rep);
            int place = WriteLocalPlacement(w, storeyPlace, storeyAxis);
            string guid = StableGuid(d, instanceGuid, sourceKey, name, index);
            int elId = WriteElement(d, w, schema, classKey, typeName, guid, d.S.Owner, name, place, prodShape);
            long tp = ExportTiming.Now;
            if (props != null && props.Count > 0) RegisterPropertySets(w, d.Id, d.S.Owner, elId, props, d.Psets, d.Shared, TypeKeyOf(classKey, typeName), typeName);
            ExportTiming.PropWriteTicks += ExportTiming.Now - tp;
            if (!d.ByStorey.TryGetValue(storeyId, out var lst)) { lst = new List<int>(); d.ByStorey[storeyId] = lst; }
            lst.Add(elId);
            d.Occ.Add(new Occ { Id = elId, ClassKey = classKey ?? "", TypeName = typeName ?? "", Material = materialName ?? "", ClassCode = classCode ?? "", Group = groupName ?? "" });

            var hm = RevisionManifest.Hasher.Start();
            HashSemantics(ref hm, classKey, typeName, level, materialName, classCode, groupName);
            hm.Add(-lines.Count);   // negative: never equal to a mesh's index count
            foreach (var pl in lines) for (int i = 0; i < pl.Length; i++) hm.Add(pl[i]);
            d.Manifest.Put(guid, hm.Value, name, typeName);

            d.Elem++; d.Curves++;
        }

        /// <summary>
        /// Colours a curve set. Lines take IfcCurveStyle, not the surface style a mesh gets
        /// (a surface style on a curve is ignored or rejected by most viewers). Shared per colour
        /// per file, like <see cref="WriteStyle"/>.
        /// </summary>
        private static void WriteCurveStyle(StreamingStepWriter w, IfcSchema schema, Dictionary<(double, double, double), int> styles, int item, Material m)
        {
            var key = (m.R, m.G, m.B);
            if (!styles.TryGetValue(key, out int style))
            {
                int col = w.Write($"IFCCOLOURRGB($,{R(m.R)},{R(m.G)},{R(m.B)})");
                style = schema == IfcSchema.Ifc4
                    ? w.Write($"IFCCURVESTYLE('colour',$,$,{Ref(col)},.T.)")
                    : w.Write($"IFCPRESENTATIONSTYLEASSIGNMENT(({Ref(w.Write($"IFCCURVESTYLE('colour',$,$,{Ref(col)})"))}))");
                styles[key] = style;
            }
            w.Write($"IFCSTYLEDITEM({Ref(item)},({Ref(style)}),$)");
        }

        /// <summary>
        /// Element-level instancing. An element made of many fragments (a stadium seat of ~1,440
        /// parts) used to get one IfcMappedItem per fragment, so a viewer had to place millions of
        /// tiny copies. Here the element's parts are baked into ONE shape in the frame of its first
        /// part, keyed by the parts' content keys plus their placements relative to that first part.
        /// Every further element with the same key — the next seat, rotated and moved — reuses that
        /// shape through a single IfcMappedItem. The parts' own relative transforms are baked into
        /// the vertices exactly, so nothing is lost to the operator's uniform-scale form.
        /// </summary>
        private static void WriteMergedParts(Doc d, IfcSchema schema, IMeshWriter mw, List<MeshInstance> parts, CoordTransform identity,
            double minX, double minY, double minZ, bool computeQuantities, List<int> mapped, ref double vol, ref double area, ref WorldBox box)
        {
            var w = d.W;
            var anchor = Anchor(parts[0], out double s);
            var rel = new double[parts.Count][];   // per part: 9 rotation (column-major) + 3 translation, anchor frame
            const ulong P0 = 1099511628211UL, P1 = 1099511628219UL;
            ulong h0 = 14695981039346656037UL, h1 = 1469598103934665600UL ^ 0x9E3779B97F4A7C15UL;
            int tris = 0, written = 0, source = 0;
            for (int p = 0; p < parts.Count; p++)
            {
                var r = RelativeTo(anchor.Rotation, s, anchor.Translation, parts[p]);
                rel[p] = r;
                var k = parts[p].Key;
                Mix(ref h0, ref h1, k.H0, P0, P1); Mix(ref h0, ref h1, k.H1, P0, P1);
                Mix(ref h0, ref h1, (ulong)(uint)k.V, P0, P1); Mix(ref h0, ref h1, (ulong)(uint)k.T, P0, P1);
                // Rotation to 1e-6, translation to 0.1 mm: the same grain as the mesh keys.
                for (int i = 0; i < 9; i++) Mix(ref h0, ref h1, (ulong)(long)Math.Round(r[i] * 1e6), P0, P1);
                for (int i = 9; i < 12; i++) Mix(ref h0, ref h1, (ulong)(long)Math.Round(r[i] * 1e4), P0, P1);
                tris += k.T;
                written += parts[p].Mesh.Indices.Count / 3;   // k.T is the source shape's count
                source += SourceTris(parts[p].Mesh);
            }
            var sig = new DedupKey(h0, h1, parts.Count, tris);

            if (!d.ElemGeom.TryGetValue(sig, out var gd))   // first element of this shape IN THIS FILE
            {
                long tg = ExportTiming.Now;
                // One face set per colour, so the parts keep their colours inside the one shape.
                var byColour = new Dictionary<long, (ElementMesh mesh, Material? mat)>();
                var all = computeQuantities ? new ElementMesh() : null;
                for (int p = 0; p < parts.Count; p++)
                {
                    var lm = parts[p].Mesh;
                    long ck = ColourKey(lm.Material);
                    if (!byColour.TryGetValue(ck, out var g)) { g = (new ElementMesh(), lm.Material); byColour[ck] = g; }
                    AppendTransformed(g.mesh, lm, rel[p]);
                    if (all != null) AppendTransformed(all, lm, rel[p]);
                }
                var items = new List<int>(byColour.Count);
                foreach (var g in byColour.Values)
                {
                    int item = mw.WriteMesh(w, g.mesh, identity);
                    if (g.mat != null) WriteStyle(w, schema, d.Styles, item, g.mat);
                    items.Add(item);
                }
                int rep0 = WriteShapeRepItems(w, d.S.Ctx, mw.RepresentationType, items);
                // The world axis (origin, $, $) is exactly the mapping origin every map needs, so they share
                // it instead of writing one IfcAxis2Placement3D per unique geometry.
                int mapOrigin = d.S.Axis;
                int repMap = w.Begin("IFCREPRESENTATIONMAP");
                w.RefTok(mapOrigin); w.Sep(); w.RefTok(rep0); w.End();
                ExportTiming.GeomWriteTicks += ExportTiming.Now - tg;
                long tq0 = ExportTiming.Now;
                var qy = all != null ? MeshQuantities.Compute(all.Vertices, all.Indices, 1.0) : default;
                ExportTiming.QtyWriteTicks += ExportTiming.Now - tq0;
                gd = new GeomDef { RepMapId = repMap, Qty = qy, Tri = written, SrcTri = source };
                d.ElemGeom[sig] = gd; d.MergedShapes++;
            }

            int cto = WriteTransform(w, anchor, minX, minY, minZ, d.DirCache);
            mapped.Add(WriteMappedItem(w, gd.RepMapId, cto));
            if (computeQuantities)
            {
                vol += gd.Qty.Volume * s * s * s;
                area += gd.Qty.Area * s * s;
                box.AddTransformed(gd.Qty, anchor.Rotation, anchor.Translation, minX, minY, minZ);
            }
            d.Tris += gd.Tri; d.SrcTris += gd.SrcTri; d.Insts++; d.MergedElems++;
        }

        private static void Mix(ref ulong h0, ref ulong h1, ulong q, ulong p0, ulong p1)
        {
            unchecked { h0 = (h0 ^ q) * p0; h1 = (h1 ^ q) * p1; }
        }

        private static long ColourKey(Material? m) => m == null ? -1 :
            ((long)Math.Round(m.R * 255) << 24) | ((long)Math.Round(m.G * 255) << 16) |
            ((long)Math.Round(m.B * 255) << 8) | (long)Math.Round(m.Transparency * 255);

        /// <summary>
        /// The placement a merged shape is written with: the first part's translation, and its
        /// rotation when that is a proper rotation with uniform scale — which is exactly what an
        /// IfcCartesianTransformationOperator3D can carry. Anything else (a mirror, a shear) falls
        /// back to translation only and the orientation is baked into the vertices instead.
        /// </summary>
        private static MeshInstance Anchor(MeshInstance first, out double scale)
        {
            var r = first.Rotation;
            double sx = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
            double sy = Math.Sqrt(r[3] * r[3] + r[4] * r[4] + r[5] * r[5]);
            double sz = Math.Sqrt(r[6] * r[6] + r[7] * r[7] + r[8] * r[8]);
            double sm = (sx + sy + sz) / 3.0;
            var a = new MeshInstance { Translation = (double[])first.Translation.Clone() };
            bool ok = sm > 1e-12 && Math.Abs(sx - sm) < 1e-6 * sm && Math.Abs(sy - sm) < 1e-6 * sm && Math.Abs(sz - sm) < 1e-6 * sm;
            if (ok)
            {
                double dxy = (r[0] * r[3] + r[1] * r[4] + r[2] * r[5]) / (sm * sm);
                double dxz = (r[0] * r[6] + r[1] * r[7] + r[2] * r[8]) / (sm * sm);
                double dyz = (r[3] * r[6] + r[4] * r[7] + r[5] * r[8]) / (sm * sm);
                double det = r[0] * (r[4] * r[8] - r[5] * r[7]) - r[3] * (r[1] * r[8] - r[2] * r[7]) + r[6] * (r[1] * r[5] - r[2] * r[4]);
                ok = Math.Abs(dxy) < 1e-6 && Math.Abs(dxz) < 1e-6 && Math.Abs(dyz) < 1e-6 && det > 0;
            }
            if (ok) { a.Rotation = (double[])r.Clone(); scale = sm; }
            else { a.Rotation = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }; scale = 1.0; }
            return a;
        }

        /// <summary>A part's transform in the anchor's frame: A⁻¹·T, where A = scale·Q (Q
        /// orthonormal), so A⁻¹ = Qᵀ/scale. Returns 9 rotation values (column-major) + 3 translation.</summary>
        private static double[] RelativeTo(double[] aRot, double scale, double[] aT, MeshInstance part)
        {
            double inv = 1.0 / (scale * scale);   // aRot columns have length = scale: Qᵀ/s = aRotᵀ/s²
            var o = new double[12];
            var pr = part.Rotation;
            for (int c = 0; c < 3; c++)
                for (int row = 0; row < 3; row++)
                    o[c * 3 + row] = (aRot[row * 3] * pr[c * 3] + aRot[row * 3 + 1] * pr[c * 3 + 1] + aRot[row * 3 + 2] * pr[c * 3 + 2]) * inv;
            double tx = part.Translation[0] - aT[0], ty = part.Translation[1] - aT[1], tz = part.Translation[2] - aT[2];
            for (int row = 0; row < 3; row++)
                o[9 + row] = (aRot[row * 3] * tx + aRot[row * 3 + 1] * ty + aRot[row * 3 + 2] * tz) * inv;
            return o;
        }

        private static void AppendTransformed(ElementMesh into, LocalMesh lm, double[] t)
        {
            int baseV = into.Vertices.Count / 3;
            var v = lm.Vertices;
            for (int i = 0; i + 2 < v.Count; i += 3)
            {
                double x = v[i], y = v[i + 1], z = v[i + 2];
                into.Vertices.Add(t[0] * x + t[3] * y + t[6] * z + t[9]);
                into.Vertices.Add(t[1] * x + t[4] * y + t[7] * z + t[10]);
                into.Vertices.Add(t[2] * x + t[5] * y + t[8] * z + t[11]);
            }
            var idx = lm.Indices;
            for (int i = 0; i < idx.Count; i++) into.Indices.Add(idx[i] + baseV);
        }


        /// <summary>
        /// Writes this export's manifest and, when a previous one was sitting next to the target,
        /// reports what changed. A failure here must never fail the export — the IFC is the
        /// deliverable, the manifest is a convenience.
        /// </summary>
        private static void SaveManifest(string basePath, RevisionManifest manifest, RevisionManifest? previous, ExportSummary summary)
        {
            if (previous != null && previous.Elements.Count > 0)
            {
                var diff = RevisionManifest.Compare(previous, manifest);
                summary.Revision = diff;

                // The change list, beside the IFC. Only when something actually changed: a
                // "model.ifc.changes.csv" holding nothing but a header is a file somebody opens,
                // reads as an error, and asks about.
                if (diff.Changed > 0)
                    summary.ChangesWritten = RevisionManifest.SaveChanges(basePath, diff, previous, manifest);
            }

            try { manifest.Save(basePath); } catch { }
        }


        /// <summary>The semantic half of an element's revision signature — everything we write
        /// about it that is not geometry.</summary>
        private static void HashSemantics(ref RevisionManifest.Hasher h, string? classKey, string? type, string? level, string? material, string? code, string? group)
        {
            h.Add(classKey); h.Add(type); h.Add(level); h.Add(material); h.Add(code); h.Add(group);
        }

        // basePath unchanged when not splitting; else "name_001.ifc", "name_002.ifc", … in the same folder.
        private static string PartPath(string basePath, int part, bool split)
        {
            if (!split) return basePath;
            string dir = System.IO.Path.GetDirectoryName(basePath) ?? "";
            string n = System.IO.Path.GetFileNameWithoutExtension(basePath);
            string e = System.IO.Path.GetExtension(basePath);
            return System.IO.Path.Combine(dir, $"{n}_{part:000}{e}");
        }

        private static void FillSummaryMeta(ExportSummary s, IfcSchema schema, double ox, double oy, double oz, bool georef, CoordOptions c, bool instanced)
        {
            s.Schema = schema; s.Path = s.Files.Count > 0 ? s.Files[0] : "";
            s.OffsetX = ox; s.OffsetY = oy; s.OffsetZ = oz;
            s.GeorefWritten = georef; s.BasePointMode = c.Mode.ToString(); s.RotationDeg = c.RotationDeg; s.Instanced = instanced;
            s.GeorefSkippedNoData = c.WriteGeoref && schema == IfcSchema.Ifc4 && !c.HasGeorefData;
            s.CrsName = c.CrsName; s.SurveyE = c.SurveyEastings; s.SurveyN = c.SurveyNorthings; s.SurveyH = c.SurveyElevation;
        }

        // ── spatial structure ───────────────────────────────────────────────────
        private struct SkelBase { public int Ctx, Owner, Axis, OriginPt, Building, BuildingPlace; }

        private static SkelBase WriteSkeletonBase(StreamingStepWriter w, Ids ids, IfcSchema schema, CoordOptions coords, double minX, double minY, double minZ, bool georef, string author, SpatialNames names)
        {
            int len = w.Write("IFCSIUNIT(*,.LENGTHUNIT.,$,.METRE.)");
            int area = w.Write("IFCSIUNIT(*,.AREAUNIT.,$,.SQUARE_METRE.)");
            int vol = w.Write("IFCSIUNIT(*,.VOLUMEUNIT.,$,.CUBIC_METRE.)");
            int ang = w.Write("IFCSIUNIT(*,.PLANEANGLEUNIT.,$,.RADIAN.)");
            int units = w.Write($"IFCUNITASSIGNMENT(({Ref(len)},{Ref(area)},{Ref(vol)},{Ref(ang)}))");

            int origin = w.Write("IFCCARTESIANPOINT((0.,0.,0.))");
            int axis = w.Write($"IFCAXIS2PLACEMENT3D({Ref(origin)},$,$)");
            int ctx = w.Write($"IFCGEOMETRICREPRESENTATIONCONTEXT($,'Model',3,{R(1e-5)},{Ref(axis)},$)");

            if (georef)
            {
                // IfcMapConversion carries ONLY the survey offset — where the model's world origin
                // sits in the map CRS. The base-point offset is already lifted into the IfcSite
                // placement below, which is what puts the geometry back at its world position;
                // writing that same offset here as well made any consumer honouring both apply the
                // real-world shift a second time.
                string crsName = coords.CrsName.Trim().Length > 0 ? Str(coords.CrsName.Trim()) : "'LOCAL'";
                string crsDesc = coords.CrsDescription.Trim().Length > 0 ? Str(coords.CrsDescription.Trim()) : "$";
                int projCrs = w.Write($"IFCPROJECTEDCRS({crsName},{crsDesc},$,$,$,$,$)");
                string xa = "$", xo = "$";
                if (Math.Abs(coords.RotationDeg) > 1e-9) { double rad = coords.RotationDeg * Math.PI / 180.0; xa = R(Math.Cos(rad)); xo = R(Math.Sin(rad)); }
                w.Write($"IFCMAPCONVERSION({Ref(ctx)},{Ref(projCrs)},{R(coords.SurveyEastings)},{R(coords.SurveyNorthings)},{R(coords.SurveyElevation)},{xa},{xo},$)");
            }

            int person = w.Write($"IFCPERSON($,$,{Str(author)},$,$,$,$,$)");
            int org = w.Write("IFCORGANIZATION($,'BIMCamel',$,$,$)");
            int pao = w.Write($"IFCPERSONANDORGANIZATION({Ref(person)},{Ref(org)},$)");
            int app = w.Write($"IFCAPPLICATION({Ref(org)},'0.1','BIMCamel IFC Exporter','BIMCamel')");
            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // IFC4's CorrectChangeAction rule forbids .ADDED. without a LastModifiedDate, but
            // IFC2x3 keeps .ADDED. — its IfcChangeActionEnum has no NOTDEFINED member.
            string change = schema == IfcSchema.Ifc4 ? ".NOTDEFINED." : ".ADDED.";
            int owner = w.Write($"IFCOWNERHISTORY({Ref(pao)},{Ref(app)},$,{change},$,$,$,{ts})");

            int proj = w.Write($"IFCPROJECT({ids.G("project:" + names.Project)},{Ref(owner)},{Str(names.Project)},$,$,$,$,({Ref(ctx)}),{Ref(units)})");
            int sitePt = w.Write($"IFCCARTESIANPOINT(({R(minX)},{R(minY)},{R(minZ)}))");
            int siteAxis = w.Write($"IFCAXIS2PLACEMENT3D({Ref(sitePt)},$,$)");
            int sitePlace = w.Write($"IFCLOCALPLACEMENT($,{Ref(siteAxis)})");
            int site = w.Write($"IFCSITE({ids.G("site:" + names.Site)},{Ref(owner)},{Str(names.Site)},$,$,{Ref(sitePlace)},$,$,.ELEMENT.,$,$,$,$,$)");
            int bldgPlace = w.Write($"IFCLOCALPLACEMENT({Ref(sitePlace)},{Ref(axis)})");
            int bldg = w.Write($"IFCBUILDING({ids.G("building:" + names.Building)},{Ref(owner)},{Str(names.Building)},$,$,{Ref(bldgPlace)},$,$,.ELEMENT.,$,$,$)");

            w.Write($"IFCRELAGGREGATES({ids.G("agg:project-site")},{Ref(owner)},$,$,{Ref(proj)},({Ref(site)}))");
            w.Write($"IFCRELAGGREGATES({ids.G("agg:site-building")},{Ref(owner)},$,$,{Ref(site)},({Ref(bldg)}))");

            return new SkelBase { Ctx = ctx, Owner = owner, Axis = axis, OriginPt = origin, Building = bldg, BuildingPlace = bldgPlace };
        }

        /// <summary>
        /// Lazily emits IfcBuildingStorey entities as levels are first encountered during streaming
        /// (we no longer know all levels up front — v3 Part A4). A default storey is created eagerly
        /// for level-less elements; the Building→storeys IfcRelAggregates is deferred to
        /// <see cref="WriteAggregation"/> once every storey has been seen (STEP allows any ref order).
        /// </summary>
        private sealed class StoreyTable
        {
            private readonly StreamingStepWriter _w;
            private readonly Ids _ids;
            private readonly SkelBase _s;
            private readonly IReadOnlyDictionary<string, double>? _elev;
            private readonly double _zOffset;
            private readonly Dictionary<string, (int storey, int place, int axis)> _map = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<int> _order = new();
            private readonly Dictionary<int, string> _names = new();   // storey entity id → its name

            public StoreyTable(StreamingStepWriter w, Ids ids, SkelBase s, SpatialNames names, double zOffset)
            {
                _w = w; _ids = ids; _s = s; _elev = names.LevelElevations; _zOffset = zOffset;
                _map[""] = Make(names.Storey, 0.0);
            }

            /// <summary>Storey name for an entity id, so relationships can be keyed by something
            /// stable instead of by a line number that shifts whenever anything above it changes.</summary>
            public string NameOf(int storeyId) => _names.TryGetValue(storeyId, out var n) ? n : storeyId.ToString();

            /// <summary>
            /// Emits one storey at <paramref name="elevLocal"/> metres above the building origin,
            /// and returns the axis that element placements must hang off. Element geometry is
            /// absolute (world − base point), so a storey that is actually raised has to be
            /// cancelled on its children or every element in it would float up by the same amount.
            /// The compensating axis is shared by the whole storey — one extra point + placement
            /// per storey, none per element.
            /// </summary>
            private (int storey, int place, int axis) Make(string name, double elevLocal)
            {
                int place, axis;
                if (Math.Abs(elevLocal) < 1e-9)
                {
                    place = _w.Write($"IFCLOCALPLACEMENT({Ref(_s.BuildingPlace)},{Ref(_s.Axis)})");
                    axis = _s.Axis;
                }
                else
                {
                    int pt = _w.Write($"IFCCARTESIANPOINT((0.,0.,{R(elevLocal)}))");
                    int ax = _w.Write($"IFCAXIS2PLACEMENT3D({Ref(pt)},$,$)");
                    place = _w.Write($"IFCLOCALPLACEMENT({Ref(_s.BuildingPlace)},{Ref(ax)})");
                    int cpt = _w.Write($"IFCCARTESIANPOINT((0.,0.,{R(-elevLocal)}))");
                    axis = _w.Write($"IFCAXIS2PLACEMENT3D({Ref(cpt)},$,$)");
                }
                int st = _w.Write($"IFCBUILDINGSTOREY({_ids.G("storey:" + name)},{Ref(_s.Owner)},{Str(name)},$,$,{Ref(place)},$,$,.ELEMENT.,{R(elevLocal)})");
                _order.Add(st); _names[st] = name;
                return (st, place, axis);
            }

            public (int storey, int place, int axis) Get(string? level)
            {
                var l = (level ?? "").Trim();
                if (l.Length == 0) return _map[""];
                if (_map.TryGetValue(l, out var sp)) return sp;
                // Real elevation when the model's grid levels name this storey; 0 otherwise.
                double elevLocal = 0;
                if (_elev != null && _elev.TryGetValue(l, out double world)) elevLocal = world - _zOffset;
                var r = Make(l, elevLocal);
                _map[l] = r;
                return r;
            }

            public int Count => _order.Count;

            public void WriteAggregation()
            {
                var sb = new StringBuilder();
                for (int i = 0; i < _order.Count; i++) { if (i > 0) sb.Append(','); sb.Append(Ref(_order[i])); }
                _w.Write($"IFCRELAGGREGATES({_ids.G("agg:building-storeys")},{Ref(_s.Owner)},$,$,{Ref(_s.Building)},({sb}))");
            }
        }

        private static void WriteSpatialContainment(StreamingStepWriter w, Ids ids, int owner, Dictionary<int, List<int>> byStorey, StoreyTable storeys)
        {
            foreach (var kv in byStorey)
            {
                if (kv.Value.Count == 0) continue;
                w.Write($"IFCRELCONTAINEDINSPATIALSTRUCTURE({ids.G("contain:" + storeys.NameOf(kv.Key))},{Ref(owner)},$,$,({Join(kv.Value)}),{Ref(kv.Key)})");
            }
        }

        // ── post-loop relationship batches: types (IFC4), materials, classification (IFC4) ──
        /// <summary>
        /// Who publishes the classification, which edition, and where it lives.
        ///
        /// Passed as one thing rather than as five more positional strings, because five adjacent
        /// string parameters is a call nobody can read and a swap nobody would notice.
        /// </summary>
        private readonly struct ClassId
        {
            public ClassId(string? system, string? source, string? edition, string? editionDate, string? location)
            {
                SystemName = (system ?? "").Trim();
                Source = (source ?? "").Trim();
                Edition = (edition ?? "").Trim();
                EditionDate = (editionDate ?? "").Trim();
                Location = (location ?? "").Trim();
            }

            public string SystemName { get; }
            public string Source { get; }
            public string Edition { get; }
            public string EditionDate { get; }
            public string Location { get; }

            /// <summary>The system's name, or a label that does not claim to be one.</summary>
            public string Name => SystemName.Length > 0 ? SystemName : "Source classification";

            /// <summary>
            /// Who published it. Falls back to the system's own name, never to this exporter's.
            ///
            /// IFC2x3 makes Source mandatory, and the old fallback put 'BIMCamel' there — a file
            /// stating that this exporter publishes Uniclass. "Uniclass 2015" as its own source is
            /// imprecise; 'BIMCamel' is wrong, and the two are not the same kind of imperfect.
            /// </summary>
            public string SourceOrName => Source.Length > 0 ? Source : Name;

            /// <summary>The edition, or "-" where IFC2x3 demands one and nobody said.</summary>
            public string EditionOrUnstated => Edition.Length > 0 ? Edition : "-";

            /// <summary>
            /// The edition date, only when it is a plain calendar date.
            ///
            /// A malformed IfcDate is worse than an absent one: an optional attribute left out is
            /// valid, where "spring 2015" in a date field makes a strict reader reject the file.
            /// </summary>
            public bool HasEditionDate =>
                DateTime.TryParseExact(EditionDate, "yyyy-MM-dd",
                                       CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        }

        private static void FinishRelationships(StreamingStepWriter w, Ids ids, IfcSchema schema, int owner, List<Occ> occ, ExportSummary summary, ClassId classification, string groupEntity, TypeShare share)
        {
            // Type objects (IFC4 only — 2x3 type signatures diverge).
            if (schema == IfcSchema.Ifc4)
            {
                var groups = new Dictionary<string, (string cls, string predef, string type, List<int> ids)>(StringComparer.Ordinal);
                foreach (var o in occ)
                {
                    if (string.IsNullOrEmpty(o.TypeName)) continue;
                    string key = TypeKeyOf(o.ClassKey, o.TypeName);
                    if (!groups.TryGetValue(key, out var g)) { g = (TypeMapping.Friendly(o.ClassKey), TypeMapping.Predef(o.ClassKey), o.TypeName, new List<int>()); groups[key] = g; }
                    g.ids.Add(o.Id);
                }
                foreach (var kvg in groups)
                {
                    var g = kvg.Value;
                    string ent = TypeMapping.TypeEntityFor(g.cls);
                    // PredefinedType is MANDATORY on IFC4 type entities (unlike on the occurrences,
                    // where it is optional) — '$' makes the file schema-invalid and Revit refuses it.
                    string predef = string.IsNullOrEmpty(g.predef) ? ".NOTDEFINED." : "." + g.predef.Trim().ToUpperInvariant() + ".";
                    // The 9 shared IfcElementType attributes, then whatever this type adds. Door and
                    // window types carry a second mandatory enum after PredefinedType; furniture
                    // types put a mandatory AssemblyPlace before it.
                    string tail = TypeMapping.TypeTail4For(g.cls, predef);

                    // v6 Z3: the property sets hoisted off this type's occurrences. IfcTypeObject
                    // attribute order is GlobalId, OwnerHistory, Name, Description,
                    // ApplicableOccurrence, HasPropertySets, RepresentationMaps, Tag, ElementType —
                    // so HasPropertySets is the THIRD of the six '$' that follow the name.
                    string hasPsets = "$";
                    if (share.On && share.Types.TryGetValue(kvg.Key, out var sharedPsets))
                    {
                        var psetIds = WriteTypePsets(w, ids, owner, g.type, sharedPsets);
                        if (psetIds.Count > 0) { hasPsets = "(" + Join(psetIds) + ")"; summary.TypeSharedPsets += psetIds.Count; }
                    }
                    // Name, Description, ApplicableOccurrence, HasPropertySets, RepresentationMaps,
                    // Tag, ElementType — six attributes after the name, of which the third is ours.
                    int typeId = w.Write($"{ent}({ids.G("type:" + ent + ":" + g.type)},{Ref(owner)},{Str(g.type)},$,$,{hasPsets},$,$,$,{tail})");
                    w.Write($"IFCRELDEFINESBYTYPE({ids.G("reltype:" + ent + ":" + g.type)},{Ref(owner)},$,$,({Join(g.ids)}),{Ref(typeId)})");
                }
                summary.TypeCount += groups.Count;
            }

            // Materials (both schemas).
            var mats = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in occ) if (!string.IsNullOrWhiteSpace(o.Material)) AddTo(mats, o.Material, o.Id);
            foreach (var kv in mats)
            {
                int matId = schema == IfcSchema.Ifc4 ? w.Write($"IFCMATERIAL({Str(kv.Key)},$,$)") : w.Write($"IFCMATERIAL({Str(kv.Key)})");
                w.Write($"IFCRELASSOCIATESMATERIAL({ids.G("relmat:" + kv.Key)},{Ref(owner)},$,$,({Join(kv.Value)}),{Ref(matId)})");
            }
            summary.MaterialCount += mats.Count;

            // Classification — now in BOTH schemas. The entity signatures genuinely do diverge, so
            // each is written to its own shape rather than skipping 2x3 altogether (which left a
            // 2x3 deliverable silently carrying no classification at all).
            {
                var codes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in occ) if (!string.IsNullOrWhiteSpace(o.ClassCode)) AddTo(codes, o.ClassCode, o.Id);
                if (codes.Count > 0)
                {
                    var c = classification;

                    // Optional in IFC4, mandatory in 2x3, and either way a claim about somebody
                    // else's standard. What goes here now is what the person exporting said
                    // publishes it — never this exporter's own name. See ClassId.SourceOrName.
                    string src = Str(c.SourceOrName);
                    string edition = c.Edition.Length > 0 ? Str(c.Edition) : "$";
                    string editionDate = c.HasEditionDate ? Str(c.EditionDate) : "$";

                    string location = c.Location.Length > 0 ? Str(c.Location) : "$";

                    int source = schema == IfcSchema.Ifc4
                        // IFC4: Source, Edition, EditionDate, Name, Description, Location, ReferenceTokens
                        ? w.Write($"IFCCLASSIFICATION({src},{edition},{editionDate},{Str(c.Name)},$,{location},$)")
                        // IFC2x3: Source, Edition, EditionDate, Name — Source and Edition are
                        // MANDATORY, so an unstated edition is written as "-" rather than omitted:
                        // a missing mandatory attribute makes the file schema-invalid, and Location
                        // does not exist in 2x3 at all.
                        : w.Write($"IFCCLASSIFICATION({src},{Str(c.EditionOrUnstated)},{editionDate},{Str(c.Name)})");
                    foreach (var kv in codes)
                    {
                        int refId = schema == IfcSchema.Ifc4
                            // IFC4: Location, Identification, Name, ReferencedSource, Description, Sort
                            ? w.Write($"IFCCLASSIFICATIONREFERENCE($,{Str(kv.Key)},{Str(kv.Key)},{Ref(source)},$,$)")
                            // IFC2x3: Location, ItemReference, Name, ReferencedSource
                            : w.Write($"IFCCLASSIFICATIONREFERENCE($,{Str(kv.Key)},{Str(kv.Key)},{Ref(source)})");
                        w.Write($"IFCRELASSOCIATESCLASSIFICATION({ids.G("relclass:" + kv.Key)},{Ref(owner)},$,$,({Join(kv.Value)}),{Ref(refId)})");
                    }
                }
                summary.ClassificationCount += codes.Count;
            }

            // Groups / systems / zones from Navisworks sets. A saved or search set is exactly the
            // membership IfcRelAssignsToGroup wants, so this is the one commonly-expected
            // relationship we can reconstruct honestly rather than infer.
            if (groupEntity.Length > 0)
            {
                var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach (var o in occ) if (!string.IsNullOrWhiteSpace(o.Group)) AddTo(groups, o.Group, o.Id);
                foreach (var kv in groups)
                {
                    // IfcGroup and IfcSystem are 5 attributes; IFC4's IfcZone adds LongName.
                    string tail = groupEntity == "IFCZONE" && schema == IfcSchema.Ifc4 ? ",$" : "";
                    int gid = w.Write($"{groupEntity}({ids.G("group:" + kv.Key)},{Ref(owner)},{Str(kv.Key)},$,${tail})");
                    w.Write($"IFCRELASSIGNSTOGROUP({ids.G("relgroup:" + kv.Key)},{Ref(owner)},$,$,({Join(kv.Value)}),$,{Ref(gid)})");
                }
                summary.GroupCount += groups.Count;
            }
        }

        // ── quantities ───────────────────────────────────────────────────────────
        /// <summary>
        /// Writes the element's base quantities into its class's standard buildingSMART set
        /// (Qto_WallBaseQuantities, Qto_SlabBaseQuantities…) rather than one fixed non-standard
        /// name, so a takeoff consumer keying on the standard sets actually matches.
        ///
        /// Length/Width/Height are derived from the world bounding box: Height is the vertical
        /// extent and Length/Width are the longer and shorter plan extents. That is a real
        /// improvement on "Length = longest edge of the box" but it is still a bounding box, not a
        /// parametric dimension — a diagonal brace reports its box, not its length.
        /// </summary>
        /// <summary>
        /// Quantity-set dedup, the same shape v4's F3 gave property sets (v6 Z2).
        ///
        /// Before this, every element got 7 entities of its own — five IfcQuantity*, an
        /// IfcElementQuantity and an IfcRelDefinesByProperties — no matter how many identical parts
        /// the model contained. On a model with 6.7x geometry instancing most repeated parts have
        /// identical quantities, so almost all of that was duplicate bytes.
        ///
        /// Honest limit: on the INSTANCED path Dx/Dy/Dz come from the world-space box, so a
        /// ROTATED copy of a part has different dimensions and will not share. Axis-aligned copies
        /// will. The hit rate is data-dependent, which is why the report prints it.
        /// </summary>
        private sealed class QtyDedup
        {
            public readonly Dictionary<long, int> ByHash = new();
            public readonly Dictionary<int, List<int>> Members = new();  // IfcElementQuantity id → objects
            public readonly Dictionary<int, long> HashOf = new();
            public int Refs;
        }

        private static void RegisterQuantities(StreamingStepWriter w, Ids ids, IfcSchema schema, int owner, int occId, MeshQty q, string? classKey, QtyDedup d)
        {
            string set = TypeMapping.QtoSetFor(TypeMapping.Friendly(classKey));

            // Hash the five values EXACTLY as they will be written, so two elements share an entity
            // only when their serialised quantities are byte-identical.
            long h = HashQty(set, q);
            if (!d.ByHash.TryGetValue(h, out int eq))
            {
                string f = schema == IfcSchema.Ifc4 ? ",$" : ""; // IFC4 IfcQuantity* has a trailing Formula
                int qv = w.Write($"IFCQUANTITYVOLUME('NetVolume',$,$,{R(q.Volume)}{f})");
                int qa = w.Write($"IFCQUANTITYAREA('NetSurfaceArea',$,$,{R(q.Area)}{f})");
                int ql = w.Write($"IFCQUANTITYLENGTH('Length',$,$,{R(q.Length)}{f})");
                int qw = w.Write($"IFCQUANTITYLENGTH('Width',$,$,{R(q.Width)}{f})");
                int qh = w.Write($"IFCQUANTITYLENGTH('Height',$,$,{R(q.Height)}{f})");
                eq = w.Write($"IFCELEMENTQUANTITY({ids.G("qty:" + set + ":" + h.ToString("x"))},{Ref(owner)},{Str(set)},$,$,({Ref(qv)},{Ref(qa)},{Ref(ql)},{Ref(qw)},{Ref(qh)}))");
                d.ByHash[h] = eq; d.HashOf[eq] = h;
            }
            if (!d.Members.TryGetValue(eq, out var mem)) { mem = new List<int>(); d.Members[eq] = mem; }
            mem.Add(occId);
            d.Refs++;
        }

        private static void WriteDeferredQtyRels(StreamingStepWriter w, Ids ids, int owner, QtyDedup d, ExportSummary summary)
        {
            foreach (var kv in d.Members)
                w.Write($"IFCRELDEFINESBYPROPERTIES({ids.G("relqty:" + (d.HashOf.TryGetValue(kv.Key, out var qh) ? qh.ToString("x") : kv.Key.ToString()))},{Ref(owner)},$,$,({Join(kv.Value)}),{Ref(kv.Key)})");
            summary.QtyUnique += d.ByHash.Count;
            summary.QtyRefs += d.Refs;
        }

        /// <summary>FNV-1a over the Qto set name and the five quantities, rounded to the precision
        /// they are written at so float noise cannot split two identical parts.</summary>
        private static long HashQty(string set, MeshQty q)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void Mix(string? str)
                {
                    if (str != null) foreach (char c in str) { h ^= c; h *= 1099511628211UL; }
                    h ^= 0x1FUL; h *= 1099511628211UL;
                }
                void MixD(double v) { h ^= (ulong)(long)Math.Round(v * 1e6); h *= 1099511628211UL; }
                Mix(set);
                MixD(q.Volume); MixD(q.Area); MixD(q.Length); MixD(q.Width); MixD(q.Height);
                return (long)h;
            }
        }

        /// <summary>
        /// Uniform scale carried by an instance's 3x3 matrix — the mean column length, matching
        /// what <see cref="WriteTransform"/> puts on the IfcCartesianTransformationOperator3D.
        /// </summary>
        private static double InstanceScale(double[] rot)
        {
            double sx = Math.Sqrt(rot[0] * rot[0] + rot[1] * rot[1] + rot[2] * rot[2]);
            double sy = Math.Sqrt(rot[3] * rot[3] + rot[4] * rot[4] + rot[5] * rot[5]);
            double sz = Math.Sqrt(rot[6] * rot[6] + rot[7] * rot[7] + rot[8] * rot[8]);
            if (sx < 1e-12) sx = 1; if (sy < 1e-12) sy = 1; if (sz < 1e-12) sz = 1;
            double s = (sx + sy + sz) / 3.0;
            return s > 0 && !double.IsNaN(s) ? s : 1.0;
        }

        // ── element entity ───────────────────────────────────────────────────────
        private static int WriteElement(Doc d, StreamingStepWriter w, IfcSchema schema, string? classKey, string typeName, string guid, int owner, string name, int place, int shape)
        {
            string friendly = TypeMapping.Friendly(classKey);
            string predef = TypeMapping.Predef(classKey);
            TypeMapping.IfcClass cls = default;
            bool mapped = friendly.Length > 0 && TypeMapping.Catalog.TryGetValue(friendly, out cls);

            string ent, tail;
            bool typed2x3 = false, isProxy;
            if (schema == IfcSchema.Ifc4)
            {
                // Attribute shape is per-class: most are 8 IfcElement attrs + PredefinedType, but
                // doors, windows, stair flights and piles are not. Tail4For knows which.
                ent = mapped ? cls.Ifc4! : "IFCBUILDINGELEMENTPROXY";
                string p = string.IsNullOrEmpty(predef) ? "$" : "." + predef.Trim().ToUpperInvariant() + ".";
                tail = mapped ? TypeMapping.Tail4For(friendly, p) : p;
                isProxy = !mapped;
            }
            else if (mapped && cls.Ifc2x3!.Length > 0)
            {
                // IFC2x3 generic flow/control class: 8 attrs (control element = 9, optional 9th).
                ent = cls.Ifc2x3; tail = cls.Args2x3 == 9 ? "$" : ""; typed2x3 = true; isProxy = false;
            }
            else
            {
                ent = "IFCBUILDINGELEMENTPROXY"; tail = "$"; // 9th = CompositionType
                isProxy = true;
                // The user mapped this to a real class; 2x3 simply has no usable entity for it.
                // Counted apart from "never mapped" so the report can say which happened.
                if (mapped) d.ProxyDegraded++;
            }

            if (isProxy) { if (!mapped) d.ProxyUnmapped++; } else d.Mapped++;
            d.ByEntity.TryGetValue(ent, out int n); d.ByEntity[ent] = n + 1;

            // ObjectType: keep the user's intended class visible on 2x3 typed elements; else the type name.
            string label = typed2x3 ? friendly : typeName;
            string objType = string.IsNullOrEmpty(label) ? "$" : Str(label);

            string head = $"{ent}('{guid}',{Ref(owner)},{Str(name)},$,{objType},{Ref(place)},{Ref(shape)},$";
            return w.Write(tail.Length == 0 ? head + ")" : head + "," + tail + ")");
        }

        // ── property sets (F3: content dedup) ───────────────────────────────────────
        // Property sets were 52% of the prova file. The same pset content (e.g. type-level
        // categories) recurs across thousands of elements, so we write each *distinct* pset once and,
        // at the end, emit ONE IfcRelDefinesByProperties per pset relating all its objects (RelatedObjects
        // is a SET in both IFC4 and IFC2x3). Element-unique categories (Id, Mark…) simply don't dedup —
        // no worse than before. Memory: a hash→id map + per-pset object-id lists (ints), bounded.
        /// <summary>
        /// Type-level property sharing (v6 Z3) — the case F3 structurally cannot catch.
        ///
        /// F3 hashes the WHOLE property set, so a Revit pset with 19 type-constant properties and
        /// one per-element Id hashes differently for every element and all 20 get written every
        /// time. This splits the pset: the constant part goes on the IfcElementType via
        /// HasPropertySets, and each occurrence writes only what DIFFERS — which is exactly the
        /// merge rule IFC_STRUCTURE_NOTES.md records ("type Psets are shared, occurrence Psets
        /// override").
        ///
        /// SINGLE PASS, BOUNDED MEMORY. The first occurrence of a type defines the candidate; later
        /// ones override by name. The tables are keyed by (type, pset name), so memory is
        /// types x categories — thousands of entries, never one per element.
        ///
        /// THE FAILURE MODE, NAMED. IFC gives an occurrence no way to REMOVE a property its type
        /// supplies. So an occurrence whose pset carries a different set of property NAMES cannot
        /// be expressed by overriding: it writes its full pset, and may additionally inherit a type
        /// property it did not originally carry. Every occurrence under one Navisworks type node
        /// normally carries the same names and differs only in values, so this should be zero —
        /// and because "should be" is not "is", it is counted and printed. Zero means the export is
        /// exactly faithful.
        /// </summary>
        private sealed class SharedPset
        {
            public readonly List<IfcProp> Props;
            public readonly Dictionary<string, IfcProp> ByName = new(StringComparer.Ordinal);
            public SharedPset(List<IfcProp> props)
            {
                Props = props;
                foreach (var p in props) ByName[p.Name] = p;
            }
        }

        private sealed class TypeShare
        {
            public readonly bool On;
            /// <summary>type key → pset name → the candidate captured from the first occurrence.</summary>
            public readonly Dictionary<string, Dictionary<string, SharedPset>> Types =
                new(StringComparer.Ordinal);
            public int NameMismatch;
            public TypeShare(bool on) { On = on; }

            public Dictionary<string, SharedPset> For(string typeKey)
            {
                if (!Types.TryGetValue(typeKey, out var t)) { t = new Dictionary<string, SharedPset>(StringComparer.Ordinal); Types[typeKey] = t; }
                return t;
            }
        }

        /// <summary>
        /// What this occurrence still has to say, given what its type already says (v6 Z3).
        ///
        /// Returns null when the occurrence matches the type exactly — nothing is written at all,
        /// which is the whole point. Returns only the DIFFERING properties in the normal case; they
        /// override the type's by name. Returns the FULL list when the occurrence's property names
        /// differ from the type's, because IFC cannot express "the type says this but I do not have
        /// it" — that case is counted so the report can say whether it ever happened.
        /// </summary>
        private static List<IfcProp>? Reduce(List<IfcProp> list, SharedPset shared, TypeShare share)
        {
            if (list.Count != shared.Props.Count) { share.NameMismatch++; return list; }
            foreach (var p in list)
                if (!shared.ByName.ContainsKey(p.Name)) { share.NameMismatch++; return list; }

            List<IfcProp>? diff = null;
            foreach (var p in list)
            {
                var t = shared.ByName[p.Name];
                if (t.Kind == p.Kind && string.Equals(t.Value, p.Value, StringComparison.Ordinal)) continue;
                (diff ??= new List<IfcProp>()).Add(p);
            }
            return diff;   // null → identical to the type
        }

        /// <summary>
        /// Writes the property sets hoisted onto one type and returns their ids, for
        /// IfcElementType.HasPropertySets. Called as the type objects are written, at end of file.
        /// </summary>
        private static List<int> WriteTypePsets(StreamingStepWriter w, Ids ids, int owner, string typeName, Dictionary<string, SharedPset> psets)
        {
            var result = new List<int>(psets.Count);
            foreach (var kv in psets)
            {
                var list = kv.Value.Props;
                if (list.Count == 0) continue;
                var valueIds = new List<int>(list.Count);
                foreach (var p in list)
                {
                    int pv = w.Begin("IFCPROPERTYSINGLEVALUE");
                    w.WriteStr(p.Name); w.Sep(); w.Tok("$"); w.Sep(); WriteNominal(w, p); w.Sep(); w.Tok("$");
                    w.End();
                    valueIds.Add(pv);
                }
                int id = w.Begin("IFCPROPERTYSET");
                w.Tok(ids.G("typepset:" + typeName + ":" + kv.Key)); w.Sep(); w.RefTok(owner); w.Sep();
                w.WriteStr(kv.Key); w.Sep(); w.Tok("$"); w.Sep();
                w.Tok("(");
                for (int i = 0; i < valueIds.Count; i++) { if (i > 0) w.Sep(); w.RefTok(valueIds[i]); }
                w.Tok(")");
                w.End();
                result.Add(id);
            }
            return result;
        }

        /// <summary>The one spelling of "which type is this occurrence", shared by the property
        /// sharing and by the IfcRelDefinesByType grouping so the two cannot drift apart.</summary>
        private static string TypeKeyOf(string? classKey, string? typeName) =>
            (classKey ?? "") + "\u001F" + (typeName ?? "");

        private sealed class PsetDedup
        {
            public readonly Dictionary<long, int> ByHash = new();
            public readonly Dictionary<int, List<int>> Members = new(); // psetId → object ids
            public readonly Dictionary<int, long> HashOf = new();       // psetId → its content hash
            public readonly List<int> Scratch = new();                  // reused per-pset value ids
            public int Refs;

            /// <summary>
            /// (name, kind, value) → its IfcPropertySingleValue, so a value is written once per
            /// file and every property set that holds it points at that one entity. Whole-set dedup
            /// alone misses the usual Revit case: a set with one per-element value (Id, Mark) is
            /// unique per element, so all its other values were written again for every element.
            /// Capped so a model of all-distinct values cannot grow it without bound; past the cap
            /// new values are simply written each time, as before.
            /// </summary>
            public readonly Dictionary<(ulong, ulong), int> Values = new();
            public const int MaxValues = 2_000_000;
            public int ValueReuses;
        }

        private static void RegisterPropertySets(StreamingStepWriter w, Ids ids, int owner, int objId, List<IfcProp> props, PsetDedup d,
                                                 TypeShare share, string typeKey, string? typeName)
        {
            var groups = new Dictionary<string, List<IfcProp>>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var p in props)
            {
                if (!groups.TryGetValue(p.Pset, out var l)) { l = new List<IfcProp>(); groups[p.Pset] = l; order.Add(p.Pset); }
                l.Add(p);
            }

            // v6 Z3: only elements that actually HAVE a type can share through one.
            bool sharing = share.On && !string.IsNullOrEmpty(typeName);
            var table = sharing ? share.For(typeKey) : null;

            foreach (var pset in order)
            {
                var list = groups[pset];

                if (sharing)
                {
                    if (!table!.TryGetValue(pset, out var shared))
                    {
                        // First occurrence of this type: it defines the shared set, and writes
                        // nothing of its own — everything it has now lives on the type.
                        table[pset] = new SharedPset(list);
                        continue;
                    }

                    var reduced = Reduce(list, shared, share);
                    if (reduced == null) continue;              // identical to the type: write nothing
                    list = reduced;                             // only what differs, or the full set
                }

                long h = HashPset(pset, list);
                if (!d.ByHash.TryGetValue(h, out int psetId))
                {
                    // Stream every entity token-by-token — no per-entity string interpolation,
                    // no Str()/Nominal() allocations (this path runs millions of times).
                    var valueIds = d.Scratch; valueIds.Clear();
                    foreach (var p in list) valueIds.Add(PropValue(w, d, p));
                    psetId = w.Begin("IFCPROPERTYSET");
                    w.Tok(ids.G("pset:" + pset + ":" + h.ToString("x"))); w.Sep(); w.RefTok(owner); w.Sep(); w.WriteStr(pset); w.Sep(); w.Tok("$"); w.Sep();
                    w.Tok("(");
                    for (int i = 0; i < valueIds.Count; i++) { if (i > 0) w.Sep(); w.RefTok(valueIds[i]); }
                    w.Tok(")");
                    w.End();
                    d.ByHash[h] = psetId; d.HashOf[psetId] = h;
                }
                if (!d.Members.TryGetValue(psetId, out var mem)) { mem = new List<int>(); d.Members[psetId] = mem; }
                mem.Add(objId);
                d.Refs++;
            }
        }

        /// <summary>The IfcPropertySingleValue for one property: reused when this file already holds
        /// one with the same name, kind and value (<see cref="PsetDedup.Values"/>).</summary>
        private static int PropValue(StreamingStepWriter w, PsetDedup d, IfcProp p)
        {
            var key = HashProp(p);
            if (d.Values.TryGetValue(key, out int id)) { d.ValueReuses++; return id; }
            id = w.Begin("IFCPROPERTYSINGLEVALUE");
            w.WriteStr(p.Name); w.Sep(); w.Tok("$"); w.Sep(); WriteNominal(w, p); w.Sep(); w.Tok("$");
            w.End();
            if (d.Values.Count < PsetDedup.MaxValues) d.Values[key] = id;
            return id;
        }

        /// <summary>Two independent 64-bit FNV-1a hashes over (name, kind, value): 128 bits, so a
        /// collision — which would silently put one value where another belongs — is not a
        /// practical concern even at the cap.</summary>
        private static (ulong, ulong) HashProp(IfcProp p)
        {
            unchecked
            {
                const ulong P0 = 1099511628211UL, P1 = 1099511628219UL;
                ulong h0 = 14695981039346656037UL, h1 = 1469598103934665600UL ^ 0x9E3779B97F4A7C15UL;
                void Mix(string? str)
                {
                    if (str != null) foreach (char c in str) { h0 = (h0 ^ c) * P0; h1 = (h1 ^ c) * P1; }
                    h0 = (h0 ^ 0x1FUL) * P0; h1 = (h1 ^ 0x1FUL) * P1;   // field separator
                }
                Mix(p.Name);
                h0 = (h0 ^ (ulong)p.Kind) * P0; h1 = (h1 ^ (ulong)p.Kind) * P1;
                Mix(p.Value);
                return (h0, h1);
            }
        }

        // Streams the typed nominal value (matches the previous Nominal() output exactly).
        private static void WriteNominal(StreamingStepWriter w, IfcProp p)
        {
            switch (p.Kind)
            {
                case PropKind.Boolean: w.Tok("IFCBOOLEAN(."); w.Tok(p.Value); w.Tok(".)"); break;
                case PropKind.Real: w.Tok("IFCREAL("); w.Tok(p.Value); w.Tok(")"); break;
                case PropKind.Integer: w.Tok("IFCINTEGER("); w.Tok(p.Value); w.Tok(")"); break;
                default: w.Tok("IFCTEXT("); w.WriteStr(string.IsNullOrEmpty(p.Value) ? " " : p.Value); w.Tok(")"); break;
            }
        }

        private static void WriteDeferredPsetRels(StreamingStepWriter w, Ids ids, int owner, PsetDedup d, ExportSummary summary)
        {
            foreach (var kv in d.Members)
                w.Write($"IFCRELDEFINESBYPROPERTIES({ids.G("relpset:" + (d.HashOf.TryGetValue(kv.Key, out var ph) ? ph.ToString("x") : kv.Key.ToString()))},{Ref(owner)},$,$,({Join(kv.Value)}),{Ref(kv.Key)})");
            summary.PsetUnique += d.ByHash.Count;
            summary.PsetRefs += d.Refs;
            summary.PropValueReuses += d.ValueReuses;
        }

        // FNV-1a 64-bit over the pset name + each property's (name, kind, value). A 64-bit collision
        // among a few hundred-thousand distinct psets is negligible.
        private static long HashPset(string pset, List<IfcProp> props)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void Mix(string? s)
                {
                    if (s != null) foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
                    h ^= 0x1FUL; h *= 1099511628211UL; // field separator
                }
                Mix(pset);
                foreach (var p in props) { Mix(p.Name); h ^= (ulong)p.Kind; h *= 1099511628211UL; Mix(p.Value); }
                return (long)h;
            }
        }

        // ── material colour style ──────────────────────────────────────────────────
        /// <summary>
        /// Styles one representation item with a colour. The colour itself (IfcColourRgb, its
        /// rendering, the surface style and, on 2x3, the assignment) is written once per distinct
        /// colour per file and shared; only the IfcStyledItem is per item. It used to be all four
        /// or five entities per item: per unique mesh when instancing, per ELEMENT otherwise, for
        /// a model that typically has a few dozen colours.
        /// </summary>
        private static void WriteStyle(StreamingStepWriter w, IfcSchema schema, Dictionary<(double, double, double, double), int> styles, int item, Material m)
        {
            var key = (m.R, m.G, m.B, m.Transparency);
            if (!styles.TryGetValue(key, out int style))
            {
                int col = w.Write($"IFCCOLOURRGB($,{R(m.R)},{R(m.G)},{R(m.B)})");
                int rend = w.Write($"IFCSURFACESTYLERENDERING({Ref(col)},{R(m.Transparency)},$,$,$,$,$,$,.NOTDEFINED.)");
                style = w.Write($"IFCSURFACESTYLE('colour',.BOTH.,({Ref(rend)}))");
                if (schema != IfcSchema.Ifc4) style = w.Write($"IFCPRESENTATIONSTYLEASSIGNMENT(({Ref(style)}))");
                styles[key] = style;
            }
            w.Write($"IFCSTYLEDITEM({Ref(item)},({Ref(style)}),$)");
        }

        // ── instance transform ─────────────────────────────────────────────────────
        private static int WriteTransform(StreamingStepWriter w, MeshInstance inst, double ox, double oy, double oz, Dictionary<(long, long, long), int> dirCache)
        {
            (double[] xd, double sx) = NormAxis(inst.Rotation[0], inst.Rotation[1], inst.Rotation[2], 1, 0, 0);
            (double[] yd, double sy) = NormAxis(inst.Rotation[3], inst.Rotation[4], inst.Rotation[5], 0, 1, 0);
            (double[] zd, double sz) = NormAxis(inst.Rotation[6], inst.Rotation[7], inst.Rotation[8], 0, 0, 1);
            double scale = (sx + sy + sz) / 3.0; if (scale <= 0 || double.IsNaN(scale)) scale = 1.0;
            int op = w.Begin("IFCCARTESIANPOINT");
            w.Tok('(');
            w.WriteReal6(inst.Translation[0] - ox); w.Sep();
            w.WriteReal6(inst.Translation[1] - oy); w.Sep();
            w.WriteReal6(inst.Translation[2] - oz);
            w.Tok(')');
            w.End();

            // Axis1/Axis2/Axis3 and Scale are OPTIONAL on IfcCartesianTransformationOperator3D and
            // default to the context axes / 1.0. The common axis-aligned, unit-scale instance can
            // therefore omit all three directions — 3 fewer entities per instance (v4 F1).
            bool identity = IsAxis(xd, 1, 0, 0) && IsAxis(yd, 0, 1, 0) && IsAxis(zd, 0, 0, 1) && Math.Abs(scale - 1.0) < 1e-9;
            if (identity)
            {
                int cid = w.Begin("IFCCARTESIANTRANSFORMATIONOPERATOR3D");
                w.Tok("$,$,"); w.RefTok(op); w.Tok(",$,$");
                w.End();
                return cid;
            }

            // Rotated/scaled: share IfcDirection entities across instances (only a handful of distinct axes).
            int xId = DirId(w, dirCache, xd);
            int yId = DirId(w, dirCache, yd);
            int zId = DirId(w, dirCache, zd);
            string sc = Math.Abs(scale - 1.0) < 1e-9 ? "$" : R(scale);
            return w.Write($"IFCCARTESIANTRANSFORMATIONOPERATOR3D({Ref(xId)},{Ref(yId)},{Ref(op)},{sc},{Ref(zId)})");
        }

        private static bool IsAxis(double[] d, double x, double y, double z)
            => Math.Abs(d[0] - x) < 1e-9 && Math.Abs(d[1] - y) < 1e-9 && Math.Abs(d[2] - z) < 1e-9;

        private static int DirId(StreamingStepWriter w, Dictionary<(long, long, long), int> cache, double[] d)
        {
            var key = ((long)Math.Round(d[0] * 1e6), (long)Math.Round(d[1] * 1e6), (long)Math.Round(d[2] * 1e6));
            if (cache.TryGetValue(key, out int id)) return id;
            id = w.Write($"IFCDIRECTION(({R(d[0])},{R(d[1])},{R(d[2])}))");
            cache[key] = id;
            return id;
        }
        private static (double[] dir, double len) NormAxis(double x, double y, double z, double fx, double fy, double fz)
        {
            double len = Math.Sqrt(x * x + y * y + z * z);
            if (len < 1e-12) return (new[] { fx, fy, fz }, 1.0);
            return (new[] { x / len, y / len, z / len }, len);
        }

        // ── per-element / per-instance entities, streamed (v5 E5) ───────────────────
        // These were interpolated strings. They are small, but they repeat once per ELEMENT
        // (674,641) or once per INSTANCE (683,917) on the prova model, so each one was a string
        // allocation — and the transform's point was three double.ToString() calls on top — in the
        // hottest loop in the writer, feeding the GC that the peak-heap line tracks. The writer
        // already had a zero-allocation entity API; the mesh used it and everything around the mesh
        // did not. The emitted bytes are unchanged, which is what makes this safe.

        /// <summary>IFCSHAPEREPRESENTATION(#ctx,'Body','&lt;type&gt;',(#item))</summary>
        private static int WriteShapeRep(StreamingStepWriter w, int ctx, string repType, int item)
        {
            int id = w.Begin("IFCSHAPEREPRESENTATION");
            w.RefTok(ctx); w.Sep(); w.Tok("'Body'"); w.Sep();
            w.Tok('\''); w.Tok(repType); w.Tok('\''); w.Sep();
            w.Tok('('); w.RefTok(item); w.Tok(')');
            w.End();
            return id;
        }

        /// <summary>IFCSHAPEREPRESENTATION(#ctx,'Body','&lt;type&gt;',(#a,#b,…)) — a merged element's
        /// face sets, one per colour.</summary>
        private static int WriteShapeRepItems(StreamingStepWriter w, int ctx, string repType, List<int> items)
        {
            int id = w.Begin("IFCSHAPEREPRESENTATION");
            w.RefTok(ctx); w.Sep(); w.Tok("'Body'"); w.Sep();
            w.Tok('\''); w.Tok(repType); w.Tok('\''); w.Sep();
            w.Tok('(');
            for (int i = 0; i < items.Count; i++) { if (i > 0) w.Sep(); w.RefTok(items[i]); }
            w.Tok(')');
            w.End();
            return id;
        }

        /// <summary>IFCSHAPEREPRESENTATION(#ctx,'Body','MappedRepresentation',(#a,#b,…)) — the list
        /// is streamed straight from the ids, so the per-element StringBuilder is gone too.</summary>
        private static int WriteMappedShapeRep(StreamingStepWriter w, int ctx, List<int> items)
        {
            int id = w.Begin("IFCSHAPEREPRESENTATION");
            w.RefTok(ctx); w.Sep(); w.Tok("'Body'"); w.Sep(); w.Tok("'MappedRepresentation'"); w.Sep();
            w.Tok('(');
            for (int i = 0; i < items.Count; i++) { if (i > 0) w.Sep(); w.RefTok(items[i]); }
            w.Tok(')');
            w.End();
            return id;
        }

        /// <summary>IFCPRODUCTDEFINITIONSHAPE($,$,(#rep))</summary>
        private static int WriteProdShape(StreamingStepWriter w, int rep)
        {
            int id = w.Begin("IFCPRODUCTDEFINITIONSHAPE");
            w.Tok("$,$,("); w.RefTok(rep); w.Tok(')');
            w.End();
            return id;
        }

        /// <summary>IFCLOCALPLACEMENT(#rel,#axis)</summary>
        private static int WriteLocalPlacement(StreamingStepWriter w, int rel, int axis)
        {
            int id = w.Begin("IFCLOCALPLACEMENT");
            w.RefTok(rel); w.Sep(); w.RefTok(axis);
            w.End();
            return id;
        }

        /// <summary>IFCMAPPEDITEM(#repMap,#operator)</summary>
        private static int WriteMappedItem(StreamingStepWriter w, int repMap, int op)
        {
            int id = w.Begin("IFCMAPPEDITEM");
            w.RefTok(repMap); w.Sep(); w.RefTok(op);
            w.End();
            return id;
        }

        // ── helpers ─────────────────────────────────────────────────────────────────
        private static IMeshWriter MakeWriter(IfcSchema schema) => schema == IfcSchema.Ifc4 ? new Ifc4MeshWriter() : (IMeshWriter)new Ifc2x3MeshWriter();

        // geomMin is the scope's world-space min corner in METRES (caller scales from model units).
        private static void ComputeOffset(CoordOptions c, (double x, double y, double z) geomMin, out double x, out double y, out double z)
        {
            switch (c.Mode)
            {
                case BasePointMode.ModelOrigin: x = y = z = 0; break;
                case BasePointMode.Custom: x = c.CustomEastings; y = c.CustomNorthings; z = c.CustomElevation; break;
                default: x = geomMin.x; y = geomMin.y; z = geomMin.z; break;
            }
        }

        private static string Join(List<int> ids)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < ids.Count; i++) { if (i > 0) sb.Append(','); sb.Append(Ref(ids[i])); }
            return sb.ToString();
        }
        private static void AddTo(Dictionary<string, List<int>> d, string key, int id)
        {
            if (!d.TryGetValue(key, out var l)) { l = new List<int>(); d[key] = l; }
            l.Add(id);
        }

        /// <summary>
        /// The element's GlobalId: its Navisworks instance GUID when it has one, else a hash of its
        /// tree path (stable across exports, unlike its position in the stream, which shifts
        /// whenever the scope does), else name#index as a last resort. A GlobalId already used in
        /// this export is re-derived deterministically from itself, so the file stays valid and a
        /// re-export assigns the same ids in the same order.
        /// </summary>
        private static string StableGuid(Doc d, Guid instanceGuid, string sourceKey, string name, int index)
        {
            Guid g = instanceGuid != Guid.Empty ? instanceGuid
                   : DeterministicGuid(sourceKey.Length > 0 ? sourceKey : $"{name}#{index}");
            if (!d.Guids.Add(g))
            {
                var first = g;
                for (int n = 2; !d.Guids.Add(g = DeterministicGuid(first.ToString("N") + "#" + n)); n++) { }
                d.GuidCollisions++;
            }
            return IfcGuid.ToIfcGuid(g);
        }
        private static Guid DeterministicGuid(string key) { using var md5 = MD5.Create(); return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes(key))); }

        /// <summary>
        /// Deterministic GlobalIds for everything that is not an element.
        ///
        /// These were all <c>Guid.NewGuid()</c>, so every re-export minted a brand-new identity for
        /// the project, site, building, every storey, every property set, every type object and
        /// every relationship. Element GlobalIds were stable, but a diff of two exports still
        /// showed the entire surrounding structure as changed — which made the "re-exports diff
        /// cleanly" promise true only of the elements themselves.
        ///
        /// Each id is now derived from a stable key describing WHAT the entity is (its name, its
        /// content hash, its subject) rather than when it happened to be written. Keys that
        /// genuinely repeat get a disambiguating ordinal, so ids stay unique within the file while
        /// remaining reproducible across runs.
        /// </summary>
        private sealed class Ids
        {
            private readonly string _salt;
            private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);
            private readonly MD5 _md5 = MD5.Create();   // reused: this runs once per pset/element

            /// <param name="salt">Per-file, so split parts don't collide but re-splitting the same
            /// model the same way reproduces the same ids.</param>
            public Ids(string salt) { _salt = salt; }

            public string G(string key)
            {
                _seen.TryGetValue(key, out int n);
                _seen[key] = n + 1;
                // Explicit separators, or a key seen twice and a literal key ending in "1"
                // could hash to the same id.
                const string SEP = "\u0001";
                string full = n == 0 ? _salt + SEP + key : _salt + SEP + key + SEP + n.ToString();
                var g = new Guid(_md5.ComputeHash(Encoding.UTF8.GetBytes(full)));
                return "'" + IfcGuid.ToIfcGuid(g) + "'";
            }
        }
    }
}
