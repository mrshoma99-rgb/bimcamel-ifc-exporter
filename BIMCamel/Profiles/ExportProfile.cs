using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace BIMCamel.Profiles
{
    /// <summary>
    /// Serializable snapshot of every export setting (F10). Saved/loaded as JSON via the
    /// framework's DataContractJsonSerializer — no third-party dependency (keeps the open-source
    /// footprint minimal, plan §12).
    /// </summary>
    [DataContract]
    public sealed class ExportProfile
    {
        [DataMember] public int Schema;
        [DataMember] public int Units;
        [DataMember] public int Scope;
        [DataMember] public int Quality;
        [DataMember] public int BasePoint;
        [DataMember] public double CustomE;
        [DataMember] public double CustomN;
        [DataMember] public double CustomElev;
        [DataMember] public double Rotation;
        [DataMember] public bool Georef = true;
        [DataMember] public bool Props = true;
        [DataMember] public bool Materials = true;
        [DataMember] public bool Instancing;
        /// <summary>v5 E1. Defaults to false on load of an older profile, which is the safe
        /// direction: an experimental read optimisation should never arrive switched on.</summary>
        [DataMember] public bool FastInstancing;
        /// <summary>Element-level instancing. Defaults TRUE for a profile written before it existed:
        /// without it a many-part element writes one mapped item per fragment.</summary>
        [DataMember] public bool MergeParts = true;

        /// <summary>Mesh simplification (Geometry quality). OFF for a profile written before it
        /// existed: it changes the shapes a recipient sees, so it is never switched on silently.</summary>
        [DataMember] public bool Simplify;
        /// <summary>Its tolerance in millimetres, as typed.</summary>
        [DataMember] public string SimplifyMm = "10";

        // DataContract deserialization runs no constructor or field initializer, so the defaults
        // above only hold for a new profile. This makes them hold for an older one too.
        [OnDeserializing] private void SetDefaults(StreamingContext _)
        {
            MergeParts = true;
            Simplify = false;
            SimplifyMm = "10";
        }

        // ── v6 file size. Zip and SkipEmptyProps default TRUE for a profile written before v6,
        // because they are pure wins; the two that change what a recipient sees default FALSE.
        [DataMember] public bool Zip = true;
        [DataMember] public bool SkipEmptyProps = true;
        [DataMember] public bool ShareTypeProps;
        /// <summary>Which tree levels properties are read from — a <c>PropSource</c> value. An older
        /// profile loads as 0 (geometry only), which is exactly what it exported when saved.</summary>
        [DataMember] public int PropSource;
        [DataMember] public bool MinSize;
        [DataMember] public string MinSizeMm = "5";
        [DataMember] public bool Validate;
        [DataMember] public bool Quantities = true;
        /// <summary>Stored inverted so a profile saved before the option existed (no member, so
        /// false) loads with auto-classify ON, its default.</summary>
        [DataMember] public bool NoAutoClassify;
        /// <summary>Inverted for the same reason: grids and other line-only items export by default.</summary>
        [DataMember] public bool NoLines;
        [DataMember] public string Mapping = "";

        // ── real-world georeferencing (kept apart from the base point above) ──────────────
        [DataMember] public string Crs = "";
        [DataMember] public double SurveyE;
        [DataMember] public double SurveyN;
        [DataMember] public double SurveyElev;

        // ── the mapping that used to be lost on save ─────────────────────────────────────
        // Property roles, parameter rules and the spatial names drive IfcBuildingStorey,
        // IfcElementType, IfcMaterial and IfcClassificationReference — arguably the most valuable
        // configuration in the tool, and none of it survived a save/load round trip before.
        /// <summary>Roles as "cat|prop" per line: Type, Level, Material, Classification, Name
        /// (the fifth line is absent in older profiles).</summary>
        [DataMember] public string Roles = "";
        /// <summary>Parameter rules, one per line: "srcCategory | srcProperty | targetPset | targetName".</summary>
        [DataMember] public string ParamRules = "";
        /// <summary>Rules by property value, one per line:
        /// "category | property | test | value | class | predefined | classification".</summary>
        [DataMember] public string PropRules = "";
        [DataMember] public string ProjectName = "";
        [DataMember] public string SiteName = "";
        [DataMember] public string BuildingName = "";
        [DataMember] public string StoreyName = "";
        [DataMember] public string ClassificationSystem = "";
        /// <summary>Who publishes it — "NBS". Written as IfcClassification.Source.</summary>
        [DataMember] public string ClassificationSource = "";
        /// <summary>Which edition — "2015". Mandatory in IFC2x3.</summary>
        [DataMember] public string ClassificationEdition = "";
        /// <summary>The edition's date, YYYY-MM-DD. Anything else is left out rather than guessed.</summary>
        [DataMember] public string ClassificationEditionDate = "";
        /// <summary>Where it is published, as a URL. IFC4 only.</summary>
        [DataMember] public string ClassificationLocation = "";
        [DataMember] public bool Split;
        [DataMember] public string SplitMb = "200";
        /// <summary>0 = none, 1 = IfcGroup, 2 = IfcSystem, 3 = IfcZone.</summary>
        [DataMember] public int Groups;
        /// <summary>Output file name template ({model}, {schema}, {set}, {date}). Blank in an older
        /// profile, which falls back to the name the exporter always used.</summary>
        [DataMember] public string FileNameTemplate = "";

        public static void Save(ExportProfile p, string path)
        {
            var ser = new DataContractJsonSerializer(typeof(ExportProfile));
            using var fs = File.Create(path);
            ser.WriteObject(fs, p);
        }

        /// <summary>The same JSON <see cref="Save"/> writes, as a string — for the auto-saved last
        /// settings and for telling whether the pane still matches the profile it loaded.</summary>
        public static string ToJson(ExportProfile p)
        {
            var ser = new DataContractJsonSerializer(typeof(ExportProfile));
            using var ms = new MemoryStream();
            ser.WriteObject(ms, p);
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        public static ExportProfile Load(string path)
        {
            var ser = new DataContractJsonSerializer(typeof(ExportProfile));
            using var fs = File.OpenRead(path);
            return (ExportProfile)ser.ReadObject(fs)!;
        }
    }
}
