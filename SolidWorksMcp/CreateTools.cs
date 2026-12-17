using System.ComponentModel;
using ModelContextProtocol.Server;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

public class CreatePartResult
{
    public bool Success { get; set; }
    public string? Path { get; set; }
    public double? ThicknessIn { get; set; }
    public int BendCount { get; set; }
    public double? FlatLengthIn { get; set; }
    public double? FlatWidthIn { get; set; }
    public string? Material { get; set; }
    /// <summary>Left open in SolidWorks (close it with close_document).</summary>
    public bool KeptOpen { get; set; }
    public Dictionary<string, double>? Geometry { get; set; }
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>
/// MCP tools that create NEW sheet metal parts and save them to a path. They never overwrite an
/// existing file and never touch documents the user has open. Inches and degrees throughout.
/// </summary>
[McpServerToolType]
public class CreateTools
{
    private readonly DocumentSession _session;

    public CreateTools(DocumentSession session)
    {
        _session = session;
    }

    [McpServerTool(Name = "create_sheet_metal_part"), Description(
        "Creates a NEW sheet metal part (.SLDPRT) from a flat-pattern description and saves it to `path` (never overwrites). " +
        "The flat blank is an outline (rectangle with optional corner radius, circle, or polygon) with round holes and straight slots, " +
        "all in flat-pattern inches (rectangle origin = lower-left corner). Optional bends are bend centerlines in the same flat " +
        "coordinates, each made as a Sketched Bend; the region containing the fixed point (default: outline center) stays put, so bend " +
        "lines must border that region (e.g. L, U, Z brackets with the middle fixed). Returns the measured flat size and bend count.")]
    public async Task<CreatePartResult> CreateSheetMetalPart(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness, inches (e.g. 0.125, 10ga = 0.1345).")] double thickness,
        [Description("Flat blank outline.")] OutlineSpec outline,
        [Description("Round holes.")] List<HoleSpec>? holes = null,
        [Description("Straight slots (end-arc centers + width).")] List<SlotSpec>? slots = null,
        [Description("Bend lines in flat-pattern coordinates.")] List<BendSpec>? bends = null,
        [Description("Inside bend radius, inches. Default = thickness.")] double? bendRadius = null,
        [Description("K-factor. Default 0.5.")] double kFactor = 0.5,
        [Description("X of a point on the region that stays fixed when bending. Default outline center.")] double? fixedX = null,
        [Description("Y of the fixed point.")] double? fixedY = null,
        [Description("Material name from the SOLIDWORKS Materials library, e.g. \"AISI 304\", \"Plain Carbon Steel\". Otherwise written as the Material property text.")] string? material = null,
        [Description("Description custom property.")] string? description = null,
        [Description("Extra file custom properties.")] Dictionary<string, string>? properties = null,
        [Description("Leave the new part open in SolidWorks. Default false (saved and closed).")] bool keepOpen = false,
        [Description("Part template (.prtdot). Default: SolidWorks' default part template.")] string? template = null)
    {
        var options = Options(thickness, bendRadius, kFactor, material, description, properties, keepOpen, template);
        (double, double)? fixedPoint = fixedX.HasValue && fixedY.HasValue ? (fixedX.Value, fixedY.Value) : null;

        return await CreateAsync(path, options, notes => (outline, null, holes ?? new(), slots ?? new(), bends ?? new(), fixedPoint), null);
    }

    [McpServerTool(Name = "create_flange"), Description(
        "Creates a NEW flat ring/flange sheet metal part (.SLDPRT): outside diameter, optional inside diameter, and a pattern of equally " +
        "spaced holes or slots on a bolt circle. Saved to `path` (never overwrites).")]
    public async Task<CreatePartResult> CreateFlange(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness, inches.")] double thickness,
        [Description("Outside diameter, inches.")] double outsideDiameter,
        [Description("Inside (center hole) diameter, inches. 0 = none.")] double insideDiameter = 0,
        [Description("Bolt circle diameter, inches. Required when holeCount > 0.")] double boltCircleDiameter = 0,
        [Description("Number of equally spaced holes/slots.")] int holeCount = 0,
        [Description("Hole diameter (round holes), or slot width when slotLength > 0.")] double holeDiameter = 0,
        [Description("Slot length end-arc center to center. 0 = round holes.")] double slotLength = 0,
        [Description("\"radial\" (slot runs along the radius) or \"tangential\" (straight, square to the radius).")] string slotOrientation = "radial",
        [Description("Angle of the first hole, degrees from +X, counterclockwise.")] double startAngle = 0,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null)
    {
        var options = Options(thickness, null, 0.5, material, description, properties, keepOpen, template);

        return await CreateAsync(path, options, notes =>
        {
            if (outsideDiameter <= 0) throw new ArgumentException("outsideDiameter must be > 0.");
            if (insideDiameter >= outsideDiameter) throw new ArgumentException("insideDiameter must be smaller than outsideDiameter.");

            var holes = new List<HoleSpec>();
            var slots = new List<SlotSpec>();
            if (insideDiameter > 0)
                holes.Add(new HoleSpec { X = 0, Y = 0, Diameter = insideDiameter });

            if (holeCount > 0)
            {
                if (boltCircleDiameter <= 0 || holeDiameter <= 0)
                    throw new ArgumentException("holeCount > 0 needs boltCircleDiameter and holeDiameter.");

                double rbc = boltCircleDiameter / 2;
                bool tangential = string.Equals(slotOrientation, "tangential", StringComparison.OrdinalIgnoreCase);
                for (int i = 0; i < holeCount; i++)
                {
                    double a = SwUtil.Rad(startAngle + 360.0 * i / holeCount);
                    double cx = rbc * Math.Cos(a), cy = rbc * Math.Sin(a);
                    if (slotLength > 0)
                    {
                        // Direction of the slot: along the radius, or square to it.
                        double dx = tangential ? -Math.Sin(a) : Math.Cos(a);
                        double dy = tangential ? Math.Cos(a) : Math.Sin(a);
                        double h = slotLength / 2;
                        slots.Add(new SlotSpec { X1 = cx - dx * h, Y1 = cy - dy * h, X2 = cx + dx * h, Y2 = cy + dy * h, Width = holeDiameter });
                    }
                    else
                    {
                        holes.Add(new HoleSpec { X = cx, Y = cy, Diameter = holeDiameter });
                    }
                }
            }

            var outline = new OutlineSpec { Shape = "circle", Diameter = outsideDiameter };
            return (outline, null, holes, slots, new List<BendSpec>(), null);
        }, null);
    }

    [McpServerTool(Name = "create_cone_flat"), Description(
        "Creates a NEW flat pattern part (.SLDPRT) for a cone frustum (e.g. a coned flange or hopper cone to be rolled): " +
        "an annular sector computed from the large and small diameters and the vertical height, laid out at the material's mean " +
        "(neutral) diameter. Optionally split into equal pieces (the part is ONE piece; make `pieces` of them). Saved to `path` (never overwrites).")]
    public async Task<CreatePartResult> CreateConeFlat(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness, inches.")] double thickness,
        [Description("Large end diameter, inches.")] double largeDiameter,
        [Description("Small end diameter, inches.")] double smallDiameter,
        [Description("Vertical height of the cone (axial distance between the ends), inches.")] double height,
        [Description("What the diameters measure: \"inside\", \"outside\" or \"mean\" (mid-thickness).")] string diameterReference = "inside",
        [Description("Split the cone into this many equal pieces (seams). Default 1.")] int pieces = 1,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null)
    {
        var options = Options(thickness, null, 0.5, material, description, properties, keepOpen, template);
        var geometry = new Dictionary<string, double>();

        return await CreateAsync(path, options, notes =>
        {
            if (largeDiameter <= smallDiameter || smallDiameter < 0 || height <= 0)
                throw new ArgumentException("Need largeDiameter > smallDiameter >= 0 and height > 0.");
            if (pieces < 1) throw new ArgumentException("pieces must be >= 1.");

            double rl = largeDiameter / 2, rs = smallDiameter / 2;
            double alpha = Math.Atan((rl - rs) / height); // wall angle from the axis
            double offset = thickness / 2 / Math.Cos(alpha); // radial shift to mid-thickness

            switch (diameterReference.Trim().ToLowerInvariant())
            {
                case "inside": rl += offset; rs += offset; break;
                case "outside": rl -= offset; rs -= offset; break;
                case "mean": break;
                default: throw new ArgumentException("diameterReference must be inside, outside or mean.");
            }

            double sin = Math.Sin(alpha);
            double outer = rl / sin, inner = rs / sin;
            double sweep = 360.0 * sin;
            double pieceSweep = sweep / pieces;

            if (inner <= 0)
                throw new ArgumentException("The small end is too small for a flat pattern ring (it would be a full point).");

            geometry["meanLargeDiameter"] = Math.Round(rl * 2, 4);
            geometry["meanSmallDiameter"] = Math.Round(rs * 2, 4);
            geometry["slantHeight"] = Math.Round(outer - inner, 4);
            geometry["flatOuterRadius"] = Math.Round(outer, 4);
            geometry["flatInnerRadius"] = Math.Round(inner, 4);
            geometry["totalSweepDeg"] = Math.Round(sweep, 4);
            geometry["pieceSweepDeg"] = Math.Round(pieceSweep, 4);
            geometry["pieces"] = pieces;

            if (pieces > 1)
                notes.Add($"This part is 1 of {pieces} identical pieces ({pieceSweep:0.###} deg each).");
            notes.Add("Flat pattern only (no formed cone). No allowance for seam gap or weld prep.");

            return (null, new SectorSpec { InnerRadius = inner, OuterRadius = outer, AngleDeg = pieceSweep },
                new List<HoleSpec>(), new List<SlotSpec>(), new List<BendSpec>(), null);
        }, geometry);
    }

    [McpServerTool(Name = "create_formed_part"), Description(
        "Creates a NEW formed sheet metal part (.SLDPRT) from its formed profile in OUTSIDE dimensions, like drawing an angle or " +
        "channel by its outside sizes instead of working out the flat blank: legs (outside lengths to the virtual sharps), the bend " +
        "between each pair of legs (angle from straight, left/right turn), and the length the profile runs. SolidWorks works out the " +
        "flat pattern from thickness, bend radius and K-factor. E.g. a 2 x 2 x 4 angle: legs [2, 2], bends [{angle 90, direction left}], " +
        "length 4; a 1.5 x 3 x 1.5 channel: legs [1.5, 3, 1.5], two left bends. Holes and slots go on a leg, positioned along the leg " +
        "from its start and along the length, and are cut square to the leg. Saved to `path` (never overwrites). Returns the flat size.")]
    public async Task<CreatePartResult> CreateFormedPart(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness, inches.")] double thickness,
        [Description("Leg lengths in profile order, inches, to the virtual sharps (outside dimensions unless dimensionsTo = inside).")] List<double> legs,
        [Description("Length the profile runs (extrude depth), inches.")] double length,
        [Description("One bend between each pair of legs (legs.Count - 1). Default: all 90 degrees, left.")] List<FormedBendSpec>? bends = null,
        [Description("\"outside\" (default) or \"inside\": which face the leg lengths measure, relative to the first bend.")] string dimensionsTo = "outside",
        [Description("Holes on legs.")] List<FormedHoleSpec>? holes = null,
        [Description("Straight slots on legs.")] List<FormedSlotSpec>? slots = null,
        [Description("Inside bend radius, inches. Default = thickness.")] double? bendRadius = null,
        [Description("K-factor. Default 0.5.")] double kFactor = 0.5,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null)
    {
        var options = Options(thickness, bendRadius, kFactor, material, description, properties, keepOpen, template);
        var legList = legs ?? new List<double>();
        var bendList = bends ?? Enumerable.Range(0, Math.Max(0, legList.Count - 1)).Select(_ => new FormedBendSpec()).ToList();
        var to = dimensionsTo?.Trim().ToLowerInvariant();
        if (to != "outside" && to != "inside")
            return new CreatePartResult { Success = false, Error = "dimensionsTo must be \"outside\" or \"inside\"." };

        return await CreateAsync(path, options, (sw, notes) => PartBuilder.BuildFormed(
            sw, options, legList, bendList, length, to == "outside", holes ?? new(), slots ?? new(), notes), null);
    }

    private static PartOptions Options(double thickness, double? bendRadius, double kFactor, string? material,
        string? description, Dictionary<string, string>? properties, bool keepOpen, string? template) => new()
    {
        Thickness = thickness,
        BendRadius = bendRadius ?? thickness,
        KFactor = kFactor,
        Material = material,
        Description = description,
        Properties = properties,
        KeepOpen = keepOpen,
        Template = template
    };

    private Task<CreatePartResult> CreateAsync(
        string path,
        PartOptions options,
        Func<List<string>, (OutlineSpec? Outline, SectorSpec? Sector, List<HoleSpec> Holes, List<SlotSpec> Slots, List<BendSpec> Bends, (double, double)? Fixed)> describe,
        Dictionary<string, double>? geometry) =>
        CreateAsync(path, options, (sw, notes) =>
        {
            var shape = describe(notes);
            return PartBuilder.Build(sw, options, shape.Outline, shape.Sector, shape.Holes, shape.Slots, shape.Bends, shape.Fixed, notes);
        }, geometry);

    private async Task<CreatePartResult> CreateAsync(
        string path,
        PartOptions options,
        Func<SldWorks, List<string>, ModelDoc2> build,
        Dictionary<string, double>? geometry)
    {
        var notes = new List<string>();
        try
        {
            var fullPath = NewFilePath(path, ".sldprt");
            var sw = await _session.GetSldWorksAsync();
            var model = build(sw, notes);
            var result = new CreatePartResult { Success = true, Path = fullPath, Geometry = geometry, Notes = notes };

            try
            {
                Save(model, fullPath);
                Summarize(model, result);
            }
            finally
            {
                if (options.KeepOpen && File.Exists(fullPath))
                {
                    _session.TrackCreated(fullPath);
                    result.KeptOpen = true;
                }
                else
                {
                    sw.CloseDoc(model.GetTitle());
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            return new CreatePartResult { Success = false, Error = ex.Message, Notes = notes };
        }
    }

    private static void Summarize(ModelDoc2 model, CreatePartResult result)
    {
        if (model is not PartDoc part)
            return;

        var smFeature = SwUtil.FeaturesOfType(model, "SheetMetal").FirstOrDefault();
        if (smFeature?.GetDefinition() is SheetMetalFeatureData data)
            result.ThicknessIn = Math.Round(SwUtil.ToIn(data.Thickness), 4);

        result.BendCount = SwUtil.FeaturesOfType(model, "FlatPattern").Sum(fp => SwUtil.SubFeaturesOfType(fp, "UiBend").Count);
        result.Material = SwUtil.GetMaterial(part, "") is { Length: > 0 } m ? m : null;

        var size = ModelTools.MeasureFlatPattern(model, part, result.Notes);
        if (size != null)
        {
            result.FlatLengthIn = Math.Round(SwUtil.ToIn(size.Value.Length), 4);
            result.FlatWidthIn = Math.Round(SwUtil.ToIn(size.Value.Width), 4);
        }
    }

    /// <summary>Validates a path for a new file: right extension, does not exist; creates its folder.</summary>
    internal static string NewFilePath(string path, string extension)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path is required.");

        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(fullPath), extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"path must end in {extension.ToUpperInvariant()}.");
        if (File.Exists(fullPath))
            throw new InvalidOperationException($"Not overwriting existing file: {fullPath}");

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        return fullPath;
    }

    internal static void Save(ModelDoc2 model, string fullPath)
    {
        int errors = 0, warnings = 0;
        bool ok = model.Extension.SaveAs(fullPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
            (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, ref errors, ref warnings);

        if (!ok || !File.Exists(fullPath))
            throw new InvalidOperationException($"SolidWorks could not save {fullPath} (error code {errors}).");
    }
}
