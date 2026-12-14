# BIMCamel IFC Exporter — User Guide

Export Autodesk Navisworks models (NWD / NWF / NWC and anything Navisworks
opens) to clean IFC4 or IFC2x3 — with mapped IFC classes, property sets,
quantities, classification codes, storeys and georeferencing.

This guide covers **v0.10.0 and later** (the five-tab pane with Smart setup
and the Pre-flight panel). It is the long-form manual; the
[online documentation](https://bimcamel.com/Export-Navisworks-to-Ifc/docs)
covers the same ground with screenshots, and the
[product page](https://bimcamel.com/Export-Navisworks-to-Ifc) has the
download and FAQ.

---

## Contents

1. [Requirements & install](#1-requirements--install)
2. [The two workflows](#2-the-two-workflows)
3. [Quick export — one click](#3-quick-export--one-click)
4. [The pane, tab by tab](#4-the-pane-tab-by-tab)
5. [Smart setup](#5-smart-setup)
6. [The Pre-flight panel](#6-the-pre-flight-panel)
7. [The detailed workflow, step by step](#7-the-detailed-workflow-step-by-step)
8. [Mapping deep-dive](#8-mapping-deep-dive)
9. [Coordinates & georeferencing](#9-coordinates--georeferencing)
10. [Batch export & size splitting](#10-batch-export--size-splitting)
11. [Profiles — reuse everything weekly](#11-profiles--reuse-everything-weekly)
12. [The export report & revision diff](#12-the-export-report--revision-diff)
13. [Performance](#13-performance)
14. [Limitations — what this exporter cannot do](#14-limitations--what-this-exporter-cannot-do)
15. [Troubleshooting](#15-troubleshooting)

---

## 1. Requirements & install

- **Autodesk Navisworks Manage or Simulate 2024, 2025, 2026 or 2027**, on
  Windows. A Navisworks add-in must be compiled per API year; the installer
  ships one build per supported year and Navisworks loads the matching one.
- No licence key, no account, no telemetry. MIT-licensed and
  [open source](https://github.com/mrshoma99-rgb/bimcamel-ifc-exporter).

**Install:** download
[`BIMCamelSetup.exe`](https://github.com/mrshoma99-rgb/bimcamel-ifc-exporter/releases/latest/download/BIMCamelSetup.exe)
and run it. It installs per-user into
`%APPDATA%\Autodesk\ApplicationPlugins` (no admin rights), registers an
Apps entry for uninstall, and clears Windows' "downloaded file" mark that
otherwise stops Navisworks loading manually-copied DLLs. If SmartScreen
appears (the installer is unsigned), click **More info → Run anyway**.

Restart Navisworks — a **BIMCamel** ribbon tab appears with the
**IFC exporter** button. If Dyncamelo is installed too, both tools share
that one tab. The pane checks GitHub once a day and offers new releases;
declining never nags again until the next version.

Silent deploys: `BIMCamelSetup.exe /silent`, uninstall with
`/uninstall /silent`. A zip with the same content is published next to the
setup exe for scripted rollouts, with SHA-256 checksums for both.

## 2. The two workflows

The pane is built for two different days at work:

- **The quick export.** You need geometry in IFC, now. Open the pane, click
  **Export IFC**, pick a file name. Every default is chosen for this path:
  IFC4, units read from the model, whole visible model, balanced quality,
  instancing on, validation on. Elements without mapping rules export as
  `IfcBuildingElementProxy` — an honest geometry hand-off.
- **The detailed, well-mapped deliverable.** Real IFC classes, property
  sets, storeys, classification codes, georeferencing — reviewed and
  trusted *before* the file is written, and reproducible next revision.
  That workflow is: **scope → Smart setup → review → pre-flight → export →
  save profile**, and the rest of this guide walks it.

Nothing about the detailed path ever blocks the quick one: the Pre-flight
panel is informational, and the Export button never waits on anything.

## 3. Quick export — one click

1. Open the model (or federation) in Navisworks.
2. **BIMCamel ribbon → IFC exporter.**
3. Click **Export IFC**, choose where to save.

What you get by default: every visible element with geometry, welded
meshes, all property sets, materials/colours, base quantities, repeated
geometry instanced, the file validated after writing, and a full report of
what happened. What you don't get without mapping: semantic IFC classes —
everything is `IfcBuildingElementProxy` until rules or roles say otherwise
(the report tells you exactly how many).

> **Before any big export:** deactivate DataTools / external-database links
> (Home → DataTools). They run a database query per object and can
> dominate the entire export time. The pane warns about this, and the
> report detects the symptom after the fact.

## 4. The pane, tab by tab

The blue bar at the top shows the plug-in version and the loaded profile
(hover the title for the open model's name). Its four buttons are the
profile menu, save profile, light/dark theme and About. Below it are five
tabs: **Export**, **Data**, **Mapping**, **Project** and **Report**. The
footer holds the status line, **Stop** while a scan runs, and the Export
button.

Every card in the pane wears one of three chips, so a glance answers
"what must I fill in, what is optional, what fills itself?":

| Chip | Meaning |
|---|---|
| **REQUIRED** | The export reads this. Defaults are already valid. |
| **OPTIONAL** | Enrichment. Blank/off is a legitimate choice. |
| **AUTO** | Smart setup fills it. Everything stays hand-editable. |

### Export — run it
The landing tab, laid out as five numbered steps in the order you use them:
**1 What to export** (REQUIRED: whole model / current selection / active
section box / one saved set / multiple sets batch), **2 Format** (schema,
source units, quality and compressed .ifczip, all defaulted), **3 File
name**, **4 Smart setup** (section 5: **Smart setup** scans the scope above,
**Run full check** measures it without writing anything) and **5
Pre-flight** (section 6), then the collapsed **Advanced options**.

The pane follows Navisworks: the scope rows show the selection count, the
number of saved sets and how many batch sets are ticked, and the Export
button says what it will write ("Export 3 set(s) → IFC4 .ifczip"). Every
setting is remembered between sessions; the profile menu in the blue bar
(see section 11) adds presets and a full reset.

The **file name** is built from token chips and your own text. **+ Token**
lists what can go in, each with the value it would fill in now: model
file, project name, schema, saved set name (Saved set and batch scopes),
selected element name (Current selection scope), scope, date, time and
user, plus a **Your own text** field. Type text between chips, move a chip
with its **‹ ›** arrows or by dragging it, and remove it with **×**; a chip
that does not apply to the current scope is grey and left out of the name.
"Will be saved as" under the box shows the resulting name. Save dialogs open
in the folder of the last export.

**Advanced options** is collapsed by default because its defaults suit most
exports. It holds *File size and speed* (instancing, fast instancing, merge
multi-part elements, skip empty property values, share type-level
properties, skip small geometry, simplify meshes, size splitting) and
*Checks and diagnostics* (validation after writing, size and time
breakdown), each a switch with one line saying what it does. Its header
says "defaults" or how many differ from them (e.g. "2 changed"), and
**↺ Reset advanced options** puts them all back.

### Data — what each element carries
- **What to export:** properties, materials/colours, base quantities
  (volume / area / length / width / height as `Qto_*BaseQuantities`), and
  **Auto-classify unmapped elements** (on by default, see Mapping below), and
  **Grids and other lines** (on by default): items drawn only with lines, such as
  grid lines, reference lines and centre lines, are written as curves
  (`IfcGeometricCurveSet` of `IfcPolyline`) with their properties, storey and
  group. They have no quantities. Off leaves them out, as before. Grid line
  labels drawn as text are not exported: Navisworks does not hand text over.
- **Read properties from:** three choices, one per row: which level of the selection tree each element's
  properties come from. Navisworks exports geometry, but Revit puts its
  **Element** tab on the element node *above* the geometry (SmartPlant 3D and
  E3D go several levels higher). **Geometry + parent object** (the default)
  adds the nearest composite object's properties — Navisworks' *Last Object* —
  to each piece of geometry; **Geometry + all parents** climbs to just below
  the file node; **Geometry only** is the old behaviour. Where both levels
  carry the same property, the geometry's value wins. Re-run Smart setup or
  Scan after changing it so the pset list and roles see the new categories.
- **Property sets:** the pset checklist, filled by Smart setup's
  scan of your export scope — or by **Scan selection instead**, the
  manual alternative that reads only the elements selected in Navisworks
  whatever the scope is set to (useful when the elements carrying the
  properties you care about are not the ones you are exporting).
  Nothing scanned = every pset exports. Your unticks survive rescans.
  Navisworks' own tree bookkeeping (Item, Transform, Geometry) starts
  unticked, and the line under the list counts how many sets will export.
- **Semantic roles:** which source property carries **Type**
  (→ `IfcElementType` + ObjectType), **Level** (→ `IfcBuildingStorey`),
  **Material** (→ `IfcMaterial`) and **Classification**
  (→ `IfcClassificationReference`). Smart setup proposes these from the
  scan; blank = role off. **Element name** picks the property written as
  each element's IFC Name (e.g. *Mark* or *Tag*); blank keeps the
  Navisworks name. It is never guessed. Each role says who set it:
  *filled by Smart setup*, *set by you*, or *blank · role off*.
- **Search property sets:** the box above the pset list filters it by
  name; **All** / **None** then act on the sets shown.
- **Parameter mapping:** one card per mapping (× removes it): rename a
  source property or move it into a different target pset (e.g. scattered fire ratings →
  `Pset_WallCommon.FireRating`). **Import CSV…** / **Export CSV…** move the
  list to and from a spreadsheet (columns: source category, source
  property, target pset, target name; `,` or `;` separated).

### Mapping — which IFC class each thing becomes
**Set rules**: one toolbar (Add rule, Check these rules, Clear all) above a
list of numbered rule cards. Each card: **Navisworks set → IFC class**,
optional **PredefinedType**, optional **classification code**, and × to
remove it. Unmapped elements stay `IfcBuildingElementProxy`. Drag a card by
its grip (⋮⋮) to reorder, or press **Alt+↑ / Alt+↓** in one of its fields;
the higher rule wins when an element is in two sets. The Predefined box
offers the values IFC4 defines for the chosen class. **Check these rules** resolves
the rules against your scope *before export*: the one-line result appears
under the button and the full breakdown under Pre-flight on the Export
tab.

**Rules by property value** pick a class or code straight from a
property, with no search set needed: *Element / Category equals Walls →
IfcWall*. Tests are *equals*, *contains* and *starts with*, never
case-sensitive. They only fill what the set rules left empty, and the
first matching one wins; reorder them the same way as set rules.

**Auto-classify unmapped elements** (Data tab, on by default) handles
whatever no rule above claimed, before it would become a proxy. It uses
fixed rules, no machine learning and no network, in this order: the IFC
class an IFC-sourced model already states, then the Revit category
(Walls, Floors, Pipes, Structural Framing and others with a clear IFC
class), then whole words in the family, type and element names. It is
cautious: a name naming two classes or a piece ("glazing", "elbow") is
left alone, and the element's size can veto a name. Each element it
classifies records the deciding rule in a `BIMCamel_Classification`
property set, and the report has an `Auto-classify:` line with counts per
rule. The pre-flight check counts only your rules, so auto-classified
elements still show there as proxies.

**Classification and groups** holds the classification system name,
source, edition, edition date and location (written as
`IfcClassification`) and "also export sets as" `IfcGroup` / `IfcSystem` /
`IfcZone`. Full detail in section 8.

### Project — what the model is and where it sits
**Project & spatial structure:** `IfcProject` / `IfcSite` / `IfcBuilding`
names (a blank project name uses the Navisworks file name) and the
fallback storey name for elements without a Level value. Storeys come from
the **Level role** on the Data tab, and **Check storeys** lists the storeys
the export will create with their element counts (it runs the full check
first if it has not run yet); when the model's grid levels
carry names and elevations, real elevations are written automatically.

**Base point** (how large the stored coordinates are: geometry origin /
model origin / custom, with a live preview line) and **Georeferencing**
(IFC4 `IfcMapConversion`: a switch, then CRS such as `EPSG:27700`,
eastings, northings, elevation and grid rotation; the fields dim while the
switch is off). **Check federated model origins** prints every loaded model's
origin, rotation and units and says plainly whether they agree. Section 9
explains the base-point / survey-point distinction — the one everyone
trips over.

### Report — what the last export wrote
The report console (section 12) with **Copy**, **Open file**, **Open
folder** and **Save report…**. After an export the pane switches to this
tab and its label gets a dot, so the report is easy to find again. A failed
export shows the plain reason first and the technical details below it.
Before any export the tab says what the report will contain.

## 5. Smart setup

One button on the Export tab runs every auto-detect in dependency order:

1. **Find sets** — reloads saved/search sets (they also reload whenever
   you open the Mapping tab).
2. **Collect your scope** — whatever Scope is set to on the Export tab.
   Set the scope *first*: with **Current selection**, Smart setup reads
   only your selection, not the model.
3. **Scan** the scope for property sets, reading at most ~1,000 elements.
   Above that it samples with an even stride across the scope, so a
   federation contributes every discipline rather than 1,000 elements from
   whichever model loaded first.
4. **Fill blank roles** — proposes Type / Level / Material /
   Classification sources from the scan.
5. **Propose mapping rules** — matches set names against ~90 known
   category keywords ("External Walls" → IfcWall).
6. **Check** — resolves everything against the scope collected in step 2
   and fills the Mapping console + the Pre-flight panel.

Then it prints exactly what it did: sets found, psets discovered, roles
filled vs kept, rules added, and the preview digest.

**The contract: Smart setup never overwrites anything you typed.** Roles
you set are kept (it says "2 filled, 2 kept"), rules with a class already
chosen are left alone, pset unticks survive. One nuance, stated on the
button too: a role or rule you *deliberately blanked* is indistinguishable
from one never set, so re-running proposes it again.

Cost: one collection of your scope, shared by the scan and the preview —
so narrowing the scope narrows the wait. Geometry is never read.

**Stopping it.** A **Stop** button appears beside Export in the footer while any
scan is running. It takes effect at the next progress tick, keeps whatever
roles and rules were already filled (they are proposals you can still
accept), and leaves the Pre-flight panel showing its previous, correctly
labelled numbers rather than half-computed ones. Stop is offered while the
exporter is *reading* the model and deliberately withdrawn once an export
starts *writing*, so it can never leave you a truncated IFC.

## 6. The Pre-flight panel

The trust surface: rows on the Export tab that answer *"can I trust this
file?"* before you click Export — informational only, never blocking. Each
row is a tinted card (green fine, amber a contradiction, grey for
information) with a short headline; amber rows always explain themselves,
and **Show details** opens every row's explanation plus the full breakdown
of the last check. A link on the right of a row jumps to the tab that
fixes it, and that tab gets an amber dot.

**Live rows** recompute every time you open the tab: schema, units,
georeferencing configuration, federation agreement, and configuration
contradictions — properties ON with every pset unticked, CRS filled in
while georeferencing is OFF, two batch sets whose sanitised filenames
would overwrite each other, a rule bound to a set name that exists twice.

**Scanned rows** fill after Smart setup or Run full check and carry their
provenance under the rows ("Scanned 14:32 · Whole model", or "Live rows
only" before any scan): elements collected (and how
many *hidden* subtrees were excluded — the "I hid a discipline for
viewing" catch), rule-match rate, storey coverage with the **distinct
storey count** (a wrong Level role usually still "has a value" — one bogus
storey exposes it instantly), role coverage, primitive count. Change any
setting they depend on and they drop their green and say "stale" — a stale
green tick is worse than none.

Severity follows one rule: **unset is normal (grey), contradiction is
amber.** Zero rules is a legitimate geometry hand-off. No CRS is a normal
local-grid project. Federated origins that differ are federation working.
But data that will *silently not be written*, or IFC2x3 dropping classes
you mapped — those warn, each with a pointer to the tab that fixes it.
Sampled numbers say so: "≈74% · sample 500 of 48,112", "≥ 4 storeys".

## 7. The detailed workflow, step by step

The weekly coordinator loop, using everything above:

1. **Prepare in Navisworks.** Save selection/search sets for everything
   you want classified. A search set is already an IF/THEN rule —
   "Category = Walls AND Name contains External" — build it once in Find
   Items, and the mapping stays live as the model changes. Deactivate
   DataTools links.
2. **Pick the scope** on the Export tab.
3. **Smart setup.** Sets, psets, roles, proposed rules, first preview —
   one click.
4. **Review Data:** are the four roles pointing at the right properties?
   Untick noisy psets you don't want shipped.
5. **Review Mapping:** finish what auto-mapping couldn't ("no obvious
   class" sets), add PredefinedTypes and classification codes, set the
   classification system name. **Check these rules** after edits.
6. **Project** tab once per project: names, then CRS + survey point if the deliverable
   is georeferenced; check federated origins agree.
7. **Pre-flight** on the Export tab: all green or explained amber?
8. **Export IFC.** Read the report — mapped counts, proxy counts with
   reasons, storeys, validation result, timing breakdown.
9. **Save a profile** (save icon in the blue bar). Next revision: load profile →
   Smart setup (fills anything new, keeps your decisions) → Run full check →
   Export. The revision diff in the report tells you what changed since
   last export.

## 8. Mapping deep-dive

**Rules compose.** Earlier rules win per assignment kind, and a row may
set a class, a classification code, or both — so a broad rule
("All walls → IfcWall") and a narrow one ("External walls → code
`EF_25_10`") work together instead of competing.

**PredefinedType** writes the IFC enum on classes that have one
(`IfcWall.PredefinedType = SHEAR`, doors/windows/stairs/ramps/piles…).
Unknown values fall back safely at export and validation flags them.

**Classification codes** from a rule card override the Classification
*role* (Data tab) for elements in that set. The system name field becomes
`IfcClassification.Name` ("Uniclass 2015", "OmniClass"); codes become
`IfcClassificationReference` with proper associations, in both IFC4 and
IFC2x3 arities.

**Groups.** "Also export each mapped set as" emits every mapped set as an
`IfcGroup` / `IfcSystem` / `IfcZone` with `IfcRelAssignsToGroup`
membership — use IfcSystem for MEP systems, IfcZone for spatial zones.

**IFC2x3 caution:** some classes have no 2x3 entity. Elements you mapped
to them export as proxy under 2x3 — the preview, pre-flight and report all
count these separately and say "export IFC4 to keep them".

**Set names are the binding.** Rules address sets by display name; if two
sets share a name, rules bind to the first (pre-flight warns). Renaming a
set in Navisworks orphans its rule — the row keeps the old name so you can
re-point it.

## 9. Coordinates & georeferencing

The two settings answer different questions:

- **Base point** answers *"how big are the numbers stored in the file?"*
  It never moves the model: the placement chain puts everything back at
  its world position regardless. **Geometry origin** (default) keeps
  coordinates small — the right choice for viewers and for Revit, which
  refuses geometry more than ~10 miles from the origin. **Model origin**
  keeps raw world coordinates. **Custom** lets you type a project base
  point. The live preview line shows the resulting origin.
- **The survey point** answers *"where is this model on Earth?"* — the
  IFC4 `IfcMapConversion`: a CRS name (e.g. `EPSG:27700`), eastings /
  northings / elevation of the model origin in that CRS, and grid
  rotation. Written only when you actually provide data — an empty map
  conversion is worse than none — and only in IFC4 (2x3 has no entity for
  it; the placement still carries the world offset).

**Federated models:** *Check federated model origins* before exporting a
multi-model federation. Different origins are normal (that's federation
working); **mixed declared units are not** — one unit scale applies to the
whole export, so a mixed-unit federation ships one discipline at the wrong
size. Pre-flight ambers exactly that case.

## 10. Batch export & size splitting

**Batch** (scope = "Multiple sets → one IFC each"): tick sets, choose an
output folder, get one IFC per set — the standard per-discipline or
per-zone package cut. **Search sets** filters a long list (All and None act
on the sets shown), each row shows the file name it will write, and the
**Output folder** field is used directly when it names an existing folder
(otherwise Export asks). File names come from set names (sanitised); the
pre-flight warns when two would collide. The full check under batch measures the
union of the ticked sets.

**Size splitting** (Advanced options): cap file size (default 200 MB) and
larger exports roll into `name_001.ifc`, `name_002.ifc`, … — each a
complete, standalone IFC. Composes with batch. Split parts share
deterministic identity: the project/site/building GUIDs stay stable, so
viewers federate the parts cleanly.

## 11. Profiles — reuse everything weekly

The save icon in the blue bar writes a `.json` profile; the profile
menu (the ⌄ button) loads one. A profile holds schema, units,
scope, quality, base point, coordinates and georeferencing, all
checkboxes, semantic roles, parameter rules, the full mapping grid,
property-value rules, the file name template,
classification system, group setting, spatial names, split settings.
(List *ticks* — psets and batch — and the theme are not stored.)

The line under the title shows the version and the loaded profile's name,
with a dot once you change something since loading it. Your settings are also saved automatically,
so the pane opens the way you left it.

The profile menu also offers three **presets** that set only how the file
is written (schema, quality, size and data switches) and keep your
mapping, roles, names and coordinates: *Coordination model*, *Smallest
file* and *Full data hand-off*. **Reset all settings** puts every tab back
to a fresh install, after asking.

Profiles are the loop-closer: `P03_structural.json` today is next month's
one-click setup. Keep them in the project folder, next to the deliverable.
Old profiles load in new versions — the format is stable.

## 12. The export report & revision diff

Every export writes a full account into the Report tab (**Copy** copies it):
file(s) + sizes, schema, scope, units, base point and georeferencing as
actually written, element and triangle counts, **anything that did NOT
reach the IFC and why**, instancing ratio, mapped vs proxy counts with
reasons, storeys, types/materials/classifications, pset dedup ratio,
quantities, a full timing breakdown (COM conversion, geometry read,
property harvest, weld, write, UI), peak memory, and the validation
result.

**Validation** (on by default) checks the written file for structural
damage and for the mistakes an exporter can make — wrong attribute counts,
bad enum tokens, dangling references, duplicate GUIDs.

**Revision diff:** each export writes a `.bcmanifest` sidecar. The next
export of the same file reports NEW / DELETED / MODIFIED / UNCHANGED
element counts against it — your "what changed since P02?" answer, for
free. Deterministic GUIDs make diffs meaningful across revisions and
split parts. Elements without a Navisworks instance GUID are keyed by
their place in the tree, so their GlobalIds stay stable between exports;
the first export after v0.12 gives them new ones once, so one diff will
show them as replaced.

The report also flags what an exporter should never hide: GlobalIds that
collided (a model appended twice) and were re-derived, elements whose
written shape falls outside their Navisworks bounding box, placements with
stretch or shear that were baked into the vertices, and how often shared
geometry reads were reused and re-checked.

**Text in any language.** Names and values with accents, Arabic or CJK
characters, and Windows paths are written with proper IFC escaping, so
strict readers show them as they appear in Navisworks.

## 13. Performance

What actually costs time, in order:

1. **DataTools / external-database links** — a query per object. Turn them
   off first; the report detects the symptom (slow property harvest) and
   names the fix.
2. **Geometry conversion** — inherently single-threaded through the
   Navisworks COM API; the pane streams and stays responsive, and shows
   the real breakdown in the report.
3. **Property harvest** — proportional to psets exported. Unticking noisy
   psets on the Data tab cuts it directly (excluded psets are never read).

What the exporter does for you: property scans read a bounded sample, not
every element; Smart setup collects your scope **once** and shares it
between the scan and the preview instead of walking twice; each mapping
set resolves once no matter how many rules reference it; item keys are
computed once per run; **instancing** (on by default)
stores repeated geometry once — on repetitive models that is both a much
smaller file and a faster export. **Quality** (Format card) trades weld
tolerance and coordinate precision ("Small file" / "Balanced" / "High
detail") — it cannot add detail Navisworks didn't keep, since tessellation
is fixed when the NWC is made. It can take detail away: **Simplify meshes
within _n_ mm** (Advanced options → File size & speed; off by default,
on at 10 mm in the Smallest file preset) removes triangles from flat and gently
curved regions while no surface moves further than _n_ mm, simplifying each
unique shape once for all its copies. Nothing is left out, unlike "Skip
geometry smaller than"; the report gives the triangle count before and
after.

## 14. Limitations — what this exporter cannot do

Navisworks models are triangulated geometry + properties. That means, honestly:

- **Mesh geometry only** — every element is `IfcFacetedBrep` /
  triangulated surfaces (line-only items such as grids are curves). No parametric solids, no extrusion profiles, no
  native BIM re-authoring. Editing-grade IFC needs the authoring tool.
- **No spaces/rooms** (`IfcSpace`) — Navisworks does not carry them.
  Consequently no space boundaries and no COBie space/zone sheets.
- **No openings** (`IfcOpeningElement`) or void/fill relationships —
  openings arrive from Navisworks as already-cut geometry.
- **No material layer sets** (`IfcMaterialLayerSet`) — material names and
  colours only.
- **No element connectivity** (`IfcRelConnects*`).
- **IFC2x3 cannot carry** `IfcMapConversion` georeferencing or a handful
  of newer classes (counted and reported when it drops something).

## 15. Troubleshooting

| Symptom | Cause & fix |
|---|---|
| Plugin missing after manual copy; `PLUGIN_LOAD_02` / `0x80131515` | Windows kept the browser's "downloaded" mark on the DLLs. Run the setup exe (strips it automatically), or `Get-ChildItem "$env:APPDATA\Autodesk\ApplicationPlugins\BIMCamel.bundle" -Recurse -File \| Unblock-File`. |
| SmartScreen blocks the installer | Unsigned download: **More info → Run anyway**. Verify the SHA-256 checksum published next to the release asset. |
| Export is far slower than the model size suggests; report says "SLOW PROPERTY HARVEST" | An active DataTools link queries a database per object. Home → DataTools, deactivate/delete the link, re-export. |
| Everything exports as `IfcBuildingElementProxy` | No mapping rules matched — run Smart setup, review Mapping, Run full check. The report says how many matched. |
| All elements land on one storey | The Level role points at the wrong property (pre-flight shows "1 distinct storey"). Fix it on the Data tab. |
| Model far from origin / Revit import fails | Base point = Geometry origin (default) keeps coordinates small; real-world position belongs in the survey point. See section 9. |
| A mapped class exports as proxy under IFC2x3 | That class has no 2x3 entity. Export IFC4, or accept the proxy — preview counts them. |
| Sets missing from Mapping dropdowns | The list reloads when the Mapping tab opens; sets inside folders are included. Search sets need the search saved as a *set* in Navisworks. |

---

*Found a bug or missing something? [Open an issue](https://github.com/mrshoma99-rgb/bimcamel-ifc-exporter/issues) —
the exporter is developed in the open, and pay-what-you-like
[support](https://bimcamel.com/Export-Navisworks-to-Ifc) keeps it free.*
