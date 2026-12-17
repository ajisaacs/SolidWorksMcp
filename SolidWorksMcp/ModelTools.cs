using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

/// <summary>
/// MCP tools for opening SolidWorks files by path and reading what's in them (sheet metal data,
/// custom properties, features, dimensions, assembly components). Nothing here saves or edits a
/// model; documents are opened read-only, and only documents this server opened can be closed.
/// Lengths are reported in the `units` asked for (default inches), angles in degrees.
/// </summary>
[McpServerToolType]
public class ModelTools
{
    private readonly DocumentSession _session;

    public ModelTools(DocumentSession session)
    {
        _session = session;
    }

    [McpServerTool(Name = "get_connection_status"), Description("Connects to SolidWorks (starting it if needed) and reports its version and the active document.")]
    public async Task<ConnectionStatusResult> GetConnectionStatus()
    {
        try
        {
            var sw = await _session.GetSldWorksAsync();
            return new ConnectionStatusResult
            {
                Success = true,
                SolidWorksVersion = sw.RevisionNumber(),
                ActiveDocument = sw.ActiveDoc is ModelDoc2 active ? ToDto(active) : null
            };
        }
        catch (Exception ex)
        {
            return new ConnectionStatusResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "export_flat_pattern"), Description("Exports a sheet metal part's flat pattern to a NEW DXF (or DWG) file using SolidWorks' own flat-pattern export (outline, holes and bend lines). Opens the part read-only if it isn't open and closes it again without saving. Never overwrites an existing file.")]
    public async Task<ExportFlatPatternResult> ExportFlatPattern(
        [Description("Full path of the .SLDPRT.")]
        string path,
        [Description("Full path of the new .dxf or .dwg. Default: next to the part, same name, .dxf.")]
        string? outputPath = null,
        [Description("Include bend lines. Default true.")]
        bool includeBendLines = true)
    {
        OpenOutcome? outcome = null;
        var result = new ExportFlatPatternResult();
        try
        {
            var target = string.IsNullOrWhiteSpace(outputPath) ? Path.ChangeExtension(Path.GetFullPath(path), ".dxf") : outputPath;
            var ext = Path.GetExtension(target).ToLowerInvariant();
            var fullOut = CreateTools.NewFilePath(target, ext == ".dwg" ? ".dwg" : ".dxf");

            outcome = await _session.OpenAsync(path, readOnly: true);
            var model = outcome.Model;
            if (model is not PartDoc part)
                throw new InvalidOperationException("Only parts have a flat pattern.");
            if (SwUtil.FeaturesOfType(model, "FlatPattern").Count == 0)
                throw new InvalidOperationException("This part has no flat pattern (not sheet metal).");

            bool wasDirty = model.GetSaveFlag();

            // Bits: 1 = flat-pattern geometry, 4 = bend lines.
            int options = 1 | (includeBendLines ? 4 : 0);
            bool ok = part.ExportToDWG2(fullOut, model.GetPathName(), (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                true, null, false, false, options, null);

            if (!ok || !File.Exists(fullOut))
                throw new InvalidOperationException("SolidWorks did not write the flat pattern file.");

            if (outcome.AlreadyOpen && !wasDirty && model.GetSaveFlag())
                result.Notes.Add("SolidWorks now marks this (your open) part as changed after the export; nothing was saved, and you can close it without saving.");

            result.Success = true;
            result.OutputPath = fullOut;
            result.Configuration = ActiveConfigName(model);
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
        }

        if (outcome != null && (outcome.OpenedNow || outcome.ShownNow))
        {
            try { await _session.CloseAsync(path); }
            catch (Exception ex) { result.Notes.Add($"Could not close {path}: {ex.Message}"); }
        }

        return result;
    }

    [McpServerTool(Name = "open_document"), Description("Opens a SolidWorks file (.SLDPRT, .SLDASM or .SLDDRW) by full path, read-only and silently by default, and makes it the active document. If it is already open (e.g. by the user) it is just activated and left as theirs. Close it afterwards with close_document; it is never saved.")]
    public async Task<OpenDocumentResult> OpenDocument(
        [Description("Full path to the .SLDPRT/.SLDASM/.SLDDRW file.")]
        string path,
        [Description("Configuration to open (parts/assemblies). Defaults to the one saved active.")]
        string? configuration = null,
        [Description("Open read-only (default true). The file is never saved either way.")]
        bool readOnly = true)
    {
        try
        {
            var outcome = await _session.OpenAsync(path, readOnly, configuration);
            var model = outcome.Model;

            return new OpenDocumentResult
            {
                Success = true,
                Document = ToDto(model),
                AlreadyOpen = outcome.AlreadyOpen,
                ReadOnly = model.IsOpenedReadOnly(),
                ActiveConfiguration = ActiveConfigName(model),
                Configurations = ConfigNames(model),
                Warnings = DocumentSession.DescribeOpenWarnings(outcome.Warnings)
            };
        }
        catch (Exception ex)
        {
            return new OpenDocumentResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "close_document"), Description("Closes a document WITHOUT saving. Only documents opened by this MCP server (open_document/export_document) can be closed; the user's own documents are refused.")]
    public async Task<CloseDocumentResult> CloseDocument(
        [Description("Full path of the document, as given to open_document.")]
        string path)
    {
        try
        {
            var message = await _session.CloseAsync(path);
            return new CloseDocumentResult { Success = true, Message = message };
        }
        catch (Exception ex)
        {
            return new CloseDocumentResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "list_open_documents"), Description("Lists documents open in SolidWorks with path, type, read-only/unsaved-changes flags, and whether this MCP server opened them (only those can be closed with close_document). Hidden documents loaded as assembly components are omitted unless includeHidden.")]
    public async Task<ListOpenDocumentsResult> ListOpenDocuments(
        [Description("Also list documents loaded only as components of open assemblies.")]
        bool includeHidden = false)
    {
        try
        {
            var sw = await _session.GetSldWorksAsync();
            var docs = new List<OpenDocumentDto>();

            if (sw.GetDocuments() is object[] all)
            {
                foreach (var obj in all)
                {
                    if (obj is not ModelDoc2 model)
                        continue;
                    if (!includeHidden && !model.Visible)
                        continue;

                    var path = model.GetPathName();
                    docs.Add(new OpenDocumentDto
                    {
                        Title = model.GetTitle(),
                        FilePath = path,
                        DocumentType = DocumentSession.TypeName(model),
                        Visible = model.Visible,
                        ReadOnly = model.IsOpenedReadOnly(),
                        Dirty = model.GetSaveFlag(),
                        OpenedByServer = !string.IsNullOrEmpty(path) && _session.WasOpenedByServer(path)
                    });
                }
            }

            return new ListOpenDocumentsResult { Success = true, Documents = docs };
        }
        catch (Exception ex)
        {
            return new ListOpenDocumentsResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "get_sheet_metal_info"), Description("Reads sheet metal data from a part: thickness, bend radius, K-factor / bend allowance / bend deduction (per Sheet-Metal feature), bend count, flat blank size, material, and SolidWorks' sheet metal cut-list properties. Works on the active document, or on an open document by path.")]
    public async Task<SheetMetalInfoResult> GetSheetMetalInfo(
        [Description("Full path of an open part. Omit for the active document.")]
        string? path = null,
        [Description("Length unit to report in: " + LengthUnit.Choices + ", or \"document\" for the document's own units.")]
        string? units = null)
    {
        try
        {
            var model = await _session.ResolveAsync(path);
            var unit = LengthUnit.ParseFor(units, model);
            if (model is not PartDoc part)
                return new SheetMetalInfoResult { Success = false, Error = $"{model.GetTitle()} is not a part." };

            var config = ActiveConfigName(model);
            var result = new SheetMetalInfoResult
            {
                Success = true,
                Document = model.GetPathName(),
                Configuration = config,
                Units = unit.Name,
                Material = SwUtil.GetMaterial(part, config ?? ""),
                BendState = ((swSMBendState_e)model.GetBendState()).ToString().Replace("swSMBendState", "")
            };

            foreach (var feature in AllFeatures(model).Where(f => f.GetTypeName2() == "SheetMetal"))
            {
                if (feature.GetDefinition() is SheetMetalFeatureData data)
                    result.SheetMetal.Add(ToDto(feature, data, unit));
            }

            result.IsSheetMetal = result.SheetMetal.Count > 0;
            if (!result.IsSheetMetal)
            {
                result.Notes.Add("No Sheet-Metal feature found; this is not a sheet metal part.");
                return result;
            }

            result.BendCount = SwUtil.FeaturesOfType(model, "FlatPattern")
                .Sum(fp => SwUtil.SubFeaturesOfType(fp, "UiBend").Count);

            result.CutListItems = ReadCutListItems(model);

            var docUnit = LengthUnit.OfDocument(model);
            var sheetItems = result.CutListItems
                .Where(i => i.Properties.ContainsKey("Bounding Box Length"))
                .ToList();

            if (sheetItems.Count > 0)
            {
                result.FlatLength = ParseLength(sheetItems[0].Properties["Bounding Box Length"], docUnit, unit);
                result.FlatWidth = sheetItems[0].Properties.TryGetValue("Bounding Box Width", out var w)
                    ? ParseLength(w, docUnit, unit)
                    : null;

                if (sheetItems.Count > 1)
                    result.Notes.Add($"{sheetItems.Count} sheet metal bodies; flat size is from the first cut-list item, see CutListItems for the rest.");
            }
            else if (_session.WasOpenedByServer(model.GetPathName()))
            {
                // No cut list (older part). This document was opened by this server and is never
                // saved, so flatten it briefly and read SolidWorks' own flat-pattern bounding box.
                var size = MeasureFlatPattern(model, part, result.Notes);
                if (size != null)
                {
                    result.FlatLength = unit.Report(size.Value.Length);
                    result.FlatWidth = unit.Report(size.Value.Width);
                }
            }
            else
            {
                result.Notes.Add("No sheet metal cut-list item with a bounding box, so the flat size is unknown. This document is the user's own, so it was not flattened to measure it.");
            }

            return result;
        }
        catch (Exception ex)
        {
            return new SheetMetalInfoResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "get_custom_properties"), Description("Reads custom properties (description, material, part number, etc.) of a part, assembly or drawing: file-level properties, every configuration's properties and material, and cut-list item properties. Each has its expression (e.g. \"SW-Material@...\") and evaluated value.")]
    public async Task<CustomPropertiesResult> GetCustomProperties(
        [Description("Full path of an open document. Omit for the active document.")]
        string? path = null,
        [Description("Only read this configuration's properties. Omit for all configurations.")]
        string? configuration = null)
    {
        try
        {
            var model = await _session.ResolveAsync(path);
            var result = new CustomPropertiesResult
            {
                Success = true,
                Document = model.GetPathName(),
                ActiveConfiguration = ActiveConfigName(model),
                FileProperties = ReadProperties(model.Extension.CustomPropertyManager[""])
            };

            if (model is not DrawingDoc)
            {
                var configs = string.IsNullOrWhiteSpace(configuration)
                    ? ConfigNames(model)
                    : new List<string> { configuration };

                foreach (var config in configs)
                {
                    result.Configurations.Add(new ConfigurationPropertiesDto
                    {
                        Configuration = config,
                        Material = model is PartDoc part ? NullIfEmpty(SwUtil.GetMaterial(part, config)) : null,
                        Properties = ReadProperties(model.Extension.CustomPropertyManager[config])
                    });
                }
            }

            if (model is PartDoc)
                result.CutListItems = ReadCutListItems(model);

            return result;
        }
        catch (Exception ex)
        {
            return new CustomPropertiesResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "get_features"), Description("Lists the FeatureManager tree of a part, assembly or drawing: feature names, type names (e.g. SheetMetal, BaseFlange, EdgeFlange, Cut, FlatPattern, ProfileFeature for sketches) and suppression state, with sub-features (sketches, bends) nested.")]
    public async Task<FeaturesResult> GetFeatures(
        [Description("Full path of an open document. Omit for the active document.")]
        string? path = null,
        [Description("How many levels of sub-features to include (0 = top level only). Default 1.")]
        int subFeatureDepth = 1,
        [Description("Include system folders (History, Sensors, Annotations, Solid Bodies, Equations, Material, ...). Default false.")]
        bool includeSystemFolders = false)
    {
        try
        {
            var model = await _session.ResolveAsync(path);
            var features = new List<FeatureDto>();

            for (var f = model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
            {
                if (!includeSystemFolders && IsSystemFolder(f.GetTypeName2()))
                    continue;

                features.Add(ToDto(f, subFeatureDepth));
            }

            return new FeaturesResult
            {
                Success = true,
                Document = model.GetPathName(),
                Configuration = ActiveConfigName(model),
                Features = features
            };
        }
        catch (Exception ex)
        {
            return new FeaturesResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "get_dimensions"), Description("Lists the dimensions of a part or assembly (sketch and feature dimensions) with full names like \"D1@Sketch1@PART.SLDPRT\", owning feature, value (lengths in `units`, default inches; angles in degrees; in the active configuration) and whether each is driving or driven.")]
    public async Task<DimensionsResult> GetDimensions(
        [Description("Full path of an open document. Omit for the active document.")]
        string? path = null,
        [Description("Only dimensions of features whose name contains this text (case-insensitive), e.g. \"Sketch1\" or \"Edge-Flange\".")]
        string? featureFilter = null,
        [Description("Include driven (reference) dimensions. Default false: driving dimensions only.")]
        bool includeDriven = false,
        [Description("Length unit to report in: " + LengthUnit.Choices + ", or \"document\" for the document's own units.")]
        string? units = null)
    {
        try
        {
            var model = await _session.ResolveAsync(path);
            var unit = LengthUnit.ParseFor(units, model);
            var dims = new List<DimensionDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var feature in AllFeatures(model))
            {
                var featureName = feature.Name;
                if (!string.IsNullOrWhiteSpace(featureFilter)
                    && featureName.IndexOf(featureFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                for (var dd = feature.GetFirstDisplayDimension() as DisplayDimension;
                     dd != null;
                     dd = feature.GetNextDisplayDimension(dd) as DisplayDimension)
                {
                    var dim = dd.GetDimension2(0) as Dimension;
                    if (dim == null || !seen.Add(dim.FullName))
                        continue;

                    bool driving = dim.DrivenState == (int)swDimensionDrivenState_e.swDimensionDriving;
                    if (!driving && !includeDriven)
                        continue;

                    var kind = (swDimensionType_e)dd.Type2;
                    bool angular = kind == swDimensionType_e.swAngularDimension;
                    double system = dim.SystemValue;

                    dims.Add(new DimensionDto
                    {
                        FullName = dim.FullName,
                        Feature = featureName,
                        Value = angular ? Math.Round(system * 180.0 / Math.PI, 6) : unit.Report(system, 6),
                        Unit = angular ? "deg" : unit.Name,
                        Kind = kind.ToString().Replace("sw", "").Replace("Dimension", ""),
                        Driving = driving
                    });
                }
            }

            return new DimensionsResult
            {
                Success = true,
                Document = model.GetPathName(),
                Configuration = ActiveConfigName(model),
                Dimensions = dims
            };
        }
        catch (Exception ex)
        {
            return new DimensionsResult { Success = false, Error = ex.Message };
        }
    }

    [McpServerTool(Name = "list_components"), Description("Lists the components of an assembly with file paths, referenced configuration, parent sub-assembly and suppression state, plus a quantity summary per file+configuration (unsuppressed, not excluded from BOM). Components can then be opened with open_document.")]
    public async Task<ListComponentsResult> ListComponents(
        [Description("Full path of an open assembly. Omit for the active document.")]
        string? path = null,
        [Description("Only top-level components. Default false (all levels).")]
        bool topLevelOnly = false)
    {
        try
        {
            var model = await _session.ResolveAsync(path);
            if (model is not AssemblyDoc assembly)
                return new ListComponentsResult { Success = false, Error = $"{model.GetTitle()} is not an assembly." };

            var components = new List<ComponentDto>();
            if (assembly.GetComponents(topLevelOnly) is object[] all)
            {
                foreach (var obj in all)
                {
                    if (obj is not Component2 comp)
                        continue;

                    components.Add(new ComponentDto
                    {
                        Name = comp.Name2,
                        FilePath = comp.GetPathName() ?? "",
                        Configuration = comp.ReferencedConfiguration ?? "",
                        Parent = (comp.GetParent() as Component2)?.Name2,
                        Suppression = ((swComponentSuppressionState_e)comp.GetSuppression()).ToString().Replace("swComponent", ""),
                        IsVirtual = comp.IsVirtual,
                        ExcludeFromBom = comp.ExcludeFromBOM
                    });
                }
            }

            var summary = components
                .Where(c => c.Suppression != "Suppressed" && !c.ExcludeFromBom)
                .GroupBy(c => (Path: c.FilePath.ToUpperInvariant(), c.Configuration))
                .Select(g => new ComponentSummaryDto
                {
                    FilePath = g.First().FilePath,
                    Configuration = g.Key.Configuration,
                    Quantity = g.Count()
                })
                .OrderBy(s => Path.GetFileName(s.FilePath), StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new ListComponentsResult
            {
                Success = true,
                Document = model.GetPathName(),
                Configuration = ActiveConfigName(model),
                Components = components,
                Summary = summary
            };
        }
        catch (Exception ex)
        {
            return new ListComponentsResult { Success = false, Error = ex.Message };
        }
    }

    #region Helpers

    /// <summary>
    /// Flattens the part, reads the flat-pattern Bounding-Box sketch (falls back to the flat body's
    /// box), then restores the original bend state. Only for documents this server opened.
    /// Returns length/width in meters.
    /// </summary>
    internal static (double Length, double Width)? MeasureFlatPattern(ModelDoc2 model, PartDoc part, List<string> notes)
    {
        // Unsuppressing the Flat-Pattern feature is what SolidWorks' own Flatten command does
        // (SetBendState does not flatten a part saved in the Sharps state).
        var flats = SwUtil.FeaturesOfType(model, "FlatPattern");
        var wasSuppressed = flats.Select(IsSuppressed).ToList();
        try
        {
            foreach (var flat in flats.Where((f, i) => wasSuppressed[i]))
                flat.SetSuppression2((int)swFeatureSuppressionAction_e.swUnSuppressFeature,
                    (int)swInConfigurationOpts_e.swThisConfiguration, null);
            model.EditRebuild3();

            foreach (var flat in SwUtil.FeaturesOfType(model, "FlatPattern"))
            {
                for (var sub = flat.GetFirstSubFeature() as Feature; sub != null; sub = sub.GetNextSubFeature() as Feature)
                {
                    if (!sub.Name.StartsWith("Bounding-Box", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (sub.GetSpecificFeature2() is not Sketch sketch || sketch.GetSketchSegments() is not object[] segs)
                        continue;

                    var lengths = segs.OfType<SketchSegment>()
                        .Where(sg => sg.GetType() == (int)swSketchSegments_e.swSketchLINE && !sg.ConstructionGeometry)
                        .Select(sg => sg.GetLength())
                        .ToList();

                    if (lengths.Count >= 4)
                    {
                        notes.Add("Flat size measured from the flat pattern's Bounding-Box sketch.");
                        return (lengths.Max(), lengths.Min());
                    }
                }
            }

            if (part.GetBodies2((int)swBodyType_e.swSolidBody, true) is object[] bodies && bodies.FirstOrDefault() is Body2 body
                && FlatExtents(body) is { } extents)
            {
                notes.Add("Flat size measured from the flattened body in its own plane (no Bounding-Box sketch): the smaller of the rectangle along its longest straight edge and the model-axis rectangle.");
                return extents;
            }

            notes.Add("Could not measure the flat pattern.");
            return null;
        }
        catch (Exception ex)
        {
            notes.Add($"Could not measure the flat pattern: {ex.Message}");
            return null;
        }
        finally
        {
            for (int i = 0; i < flats.Count; i++)
            {
                if (wasSuppressed[i] && !IsSuppressed(flats[i]))
                    flats[i].SetSuppression2((int)swFeatureSuppressionAction_e.swSuppressFeature,
                        (int)swInConfigurationOpts_e.swThisConfiguration, null);
            }
            model.EditRebuild3();
        }
    }

    /// <summary>
    /// Size of a flattened sheet metal body in its own plane: the flat can sit at any angle in the
    /// model (it lies on the fixed face), so an axis-aligned box is no good. Measures along the
    /// largest face's longest straight edge and square to it, using the body's extreme points.
    /// </summary>
    private static (double Length, double Width)? FlatExtents(Body2 body)
    {
        if (body.GetFaces() is not object[] faces)
            return null;

        Face2? sheet = null;
        double bestArea = 0;
        foreach (Face2 f in faces)
        {
            if (f.GetSurface() is Surface s && s.IsPlane() && f.GetArea() > bestArea)
            {
                bestArea = f.GetArea();
                sheet = f;
            }
        }
        if (sheet == null || ((Surface)sheet.GetSurface()).PlaneParams is not double[] plane)
            return null;

        var n = Unit(new[] { plane[0], plane[1], plane[2] });

        // In-plane direction: the longest straight edge of the sheet face, else any direction in the plane.
        double[]? u = null;
        double longest = 0;
        if (sheet.GetEdges() is object[] edges)
        {
            foreach (Edge e in edges)
            {
                if (e.GetCurve() is not Curve c || !c.IsLine()
                    || e.GetStartVertex() is not Vertex v1 || e.GetEndVertex() is not Vertex v2)
                    continue;
                var a = (double[])v1.GetPoint();
                var b = (double[])v2.GetPoint();
                var d = new[] { b[0] - a[0], b[1] - a[1], b[2] - a[2] };
                double len = Math.Sqrt(Dot(d, d));
                if (len > longest)
                {
                    longest = len;
                    u = Unit(d);
                }
            }
        }
        u ??= Unit(Math.Abs(n[2]) < 0.9 ? Cross(n, new[] { 0.0, 0, 1 }) : Cross(n, new[] { 1.0, 0, 0 }));
        var v = Unit(Cross(n, u));

        double Extent(double[] dir)
        {
            body.GetExtremePoint(dir[0], dir[1], dir[2], out double x1, out double y1, out double z1);
            body.GetExtremePoint(-dir[0], -dir[1], -dir[2], out double x2, out double y2, out double z2);
            return Math.Abs((x1 - x2) * dir[0] + (y1 - y2) * dir[1] + (z1 - z2) * dir[2]);
        }

        // Candidate frames: along the longest edge, and (when the flat lies in a model plane) the model
        // axes in that plane. Keep the smaller rectangle: a blank rotated in its plane gets its edge
        // frame, an irregular blank (cone sector, flange) keeps the axis frame.
        var frames = new List<(double[] U, double[] V)> { (u, v) };
        int axis = Array.FindIndex(n, c => Math.Abs(c) > 1 - 1e-9);
        if (axis >= 0)
        {
            var a1 = new double[3]; a1[(axis + 1) % 3] = 1;
            var a2 = new double[3]; a2[(axis + 2) % 3] = 1;
            frames.Add((a1, a2));
        }

        var best = frames.Select(f => (A: Extent(f.U), B: Extent(f.V))).OrderBy(e => e.A * e.B).First();
        return (Math.Max(best.A, best.B), Math.Min(best.A, best.B));

        static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        static double[] Unit(double[] a) { double l = Math.Sqrt(Dot(a, a)); return new[] { a[0] / l, a[1] / l, a[2] / l }; }
    }

    private static readonly HashSet<string> SystemFolderTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "HistoryFolder", "SelectionSetFolder", "SensorFolder", "DocsFolder", "DetailCabinet",
        "SurfaceBodyFolder", "SolidBodyFolder", "CommentsFolder", "FavoriteFolder", "EqnFolder",
        "MaterialFolder", "InkMarkupFolder", "EnvFolder", "DisplayStateFolder", "MarkupCommentFolder",
        "LiveSectionFolder", "BlockFolder", "SketchSliceFolder", "3DTextFolder", "CameraFolder",
        "LightFolder", "MateReferenceGroupFolder", "ExplodeFolder", "TitleBlockTableFolder",
        "BomTemplateFolder", "GeneralTableFeatFolder", "RevisionTableFolder", "BendTableFolder"
    };

    private static bool IsSystemFolder(string typeName) => SystemFolderTypes.Contains(typeName);

    /// <summary>Every feature in the tree, sub-features included (absorbed sketches, bends, cut-list folders).</summary>
    private static IEnumerable<Feature> AllFeatures(ModelDoc2 model)
    {
        for (var f = model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
        {
            yield return f;
            foreach (var sub in SubFeatures(f, 4))
                yield return sub;
        }
    }

    private static IEnumerable<Feature> SubFeatures(Feature feature, int depth)
    {
        if (depth <= 0)
            yield break;

        for (var s = feature.GetFirstSubFeature() as Feature; s != null; s = s.GetNextSubFeature() as Feature)
        {
            yield return s;
            foreach (var deeper in SubFeatures(s, depth - 1))
                yield return deeper;
        }
    }

    private static FeatureDto ToDto(Feature feature, int depth)
    {
        var dto = new FeatureDto
        {
            Name = feature.Name,
            Type = feature.GetTypeName2(),
            Suppressed = IsSuppressed(feature)
        };

        if (depth > 0)
        {
            var subs = new List<FeatureDto>();
            for (var s = feature.GetFirstSubFeature() as Feature; s != null; s = s.GetNextSubFeature() as Feature)
                subs.Add(ToDto(s, depth - 1));

            if (subs.Count > 0)
                dto.SubFeatures = subs;
        }

        return dto;
    }

    private static bool IsSuppressed(Feature feature)
    {
        try
        {
            var states = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null) as bool[];
            return states is { Length: > 0 } ? states[0] : feature.IsSuppressed();
        }
        catch
        {
            return false;
        }
    }

    private static SheetMetalFeatureDto ToDto(Feature feature, SheetMetalFeatureData data, LengthUnit unit)
    {
        var dto = new SheetMetalFeatureDto
        {
            FeatureName = feature.Name,
            Thickness = unit.Report(data.Thickness, 6),
            BendRadius = unit.Report(data.BendRadius, 6),
            AutoRelief = data.UseAutoRelief,
            ReliefRatio = data.UseAutoRelief ? data.ReliefRatio : null
        };

        try
        {
            data.GetUseGaugeTable(out bool useGauge, out string gaugePath);
            dto.UsesGaugeTable = useGauge;
            dto.GaugeTableFile = useGauge ? NullIfEmpty(gaugePath) : null;
        }
        catch { }

        var custom = data.GetCustomBendAllowance() as CustomBendAllowance;
        var type = (swBendAllowanceTypes_e)(custom?.Type ?? data.BendAllowanceType);
        dto.BendAllowanceType = type.ToString().Replace("swBendAllowance", "");

        switch (type)
        {
            case swBendAllowanceTypes_e.swBendAllowanceKFactor:
                dto.KFactor = custom?.KFactor ?? data.KFactor;
                break;
            case swBendAllowanceTypes_e.swBendAllowanceDirect:
                dto.BendAllowance = unit.Report(custom?.BendAllowance ?? data.BendAllowance, 6);
                break;
            case swBendAllowanceTypes_e.swBendAllowanceDeduction:
                dto.BendDeduction = unit.Report(custom?.BendDeduction ?? data.BendAllowance, 6);
                break;
            default:
                dto.BendTableFile = NullIfEmpty(custom?.BendTableFile ?? data.BendTableFile);
                dto.KFactor = data.KFactor > 0 ? data.KFactor : null;
                break;
        }

        return dto;
    }

    private static List<CutListItemDto> ReadCutListItems(ModelDoc2 model)
    {
        var items = new List<CutListItemDto>();

        foreach (var feature in AllFeatures(model).Where(f => f.GetTypeName2() == "CutListFolder"))
        {
            var props = ReadProperties(feature.CustomPropertyManager);
            if (props.Count == 0)
                continue;

            items.Add(new CutListItemDto
            {
                Name = feature.Name,
                Properties = props.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase)
            });
        }

        return items;
    }

    private static List<CustomPropertyDto> ReadProperties(CustomPropertyManager? manager)
    {
        var list = new List<CustomPropertyDto>();
        if (manager?.GetNames() is not object[] names)
            return list;

        foreach (var nameObj in names)
        {
            if (nameObj is not string name || string.IsNullOrEmpty(name))
                continue;

            try
            {
                manager.Get6(name, false, out string raw, out string resolved, out _, out _);
                string type;
                try { type = ((swCustomInfoType_e)manager.GetType2(name)).ToString().Replace("swCustomInfo", ""); }
                catch { type = ""; }

                list.Add(new CustomPropertyDto
                {
                    Name = name,
                    Expression = SwUtil.StripTags(raw ?? ""),
                    Value = SwUtil.StripTags(string.IsNullOrEmpty(resolved) ? raw ?? "" : resolved),
                    Type = type
                });
            }
            catch
            {
                // Skip a property SolidWorks won't evaluate rather than fail the whole read.
            }
        }

        return list;
    }

    private static readonly Regex LeadingNumber = new(@"-?\d+(\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex FeetInches = new(@"^\s*(-?\d+(?:\.\d+)?)\s*'\s*-?\s*(\d+(?:\.\d+)?)?", RegexOptions.Compiled);

    /// <summary>
    /// Reads a cut-list length (text in the document's units, e.g. "12.5" or, in feet-inches,
    /// "1'-0.5\"") and converts it to <paramref name="to"/>.
    /// </summary>
    private static double? ParseLength(string text, LengthUnit docUnit, LengthUnit to)
    {
        text ??= "";
        var fi = FeetInches.Match(text);
        if (fi.Success)
        {
            double feet = double.Parse(fi.Groups[1].Value, CultureInfo.InvariantCulture);
            double inches = fi.Groups[2].Success ? double.Parse(fi.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            return to.Round(to.FromInches(feet * 12 + Math.Sign(feet == 0 ? 1 : feet) * inches));
        }

        var m = LeadingNumber.Match(text);
        if (!m.Success || !double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            return null;
        return to.Report(docUnit.ToMeters(v));
    }

    private static string? ActiveConfigName(ModelDoc2 model)
    {
        try { return (model.ConfigurationManager?.ActiveConfiguration as Configuration)?.Name; }
        catch { return null; }
    }

    private static List<string> ConfigNames(ModelDoc2 model)
    {
        if (model is DrawingDoc)
            return new List<string>();

        return (model.GetConfigurationNames() as object[])?.OfType<string>().ToList() ?? new List<string>();
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    internal static DocumentDto ToDto(ModelDoc2 model) => new()
    {
        Title = model.GetTitle(),
        FilePath = model.GetPathName(),
        DocumentType = DocumentSession.TypeName(model)
    };

    #endregion
}
