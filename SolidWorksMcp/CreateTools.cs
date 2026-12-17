using System.ComponentModel;
using ModelContextProtocol.Server;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

public class CreatePartResult
{
    public bool Success { get; set; }
    public string? Path { get; set; }
    /// <summary>Length unit of every length in this result (thickness, flat size, geometry).</summary>
    public string Units { get; set; } = "in";
    public double? Thickness { get; set; }
    public int BendCount { get; set; }
    public double? FlatLength { get; set; }
    public double? FlatWidth { get; set; }
    public string? Material { get; set; }
    /// <summary>Left open in SolidWorks (close it with close_document).</summary>
    public bool KeptOpen { get; set; }
    public Dictionary<string, double>? Geometry { get; set; }
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>
/// MCP tools that create NEW sheet metal parts and save them to a path. They never overwrite an
/// existing file and never touch documents the user has open. Lengths are in the `units` given
/// (default inches), angles in degrees. With `units` given, the new part's document units are set to match.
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
        "all in flat-pattern coordinates in `units` (default inches; rectangle origin = lower-left corner). Optional bends are bend centerlines in the same flat " +
        "coordinates, each made as a Sketched Bend; the region containing the fixed point (default: outline center) stays put, so bend " +
        "lines must border that region (e.g. L, U, Z brackets with the middle fixed). Returns the measured flat size and bend count.")]
    public async Task<CreatePartResult> CreateSheetMetalPart(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness (e.g. 0.125 in, 10ga = 0.1345 in, 3 mm).")] double thickness,
        [Description("Flat blank outline.")] OutlineSpec outline,
        [Description("Round holes.")] List<HoleSpec>? holes = null,
        [Description("Straight slots (end-arc centers + width).")] List<SlotSpec>? slots = null,
        [Description("Bend lines in flat-pattern coordinates.")] List<BendSpec>? bends = null,
        [Description("Inside bend radius. Default = thickness.")] double? bendRadius = null,
        [Description("K-factor. Default 0.5.")] double kFactor = 0.5,
        [Description("X of a point on the region that stays fixed when bending. Default outline center.")] double? fixedX = null,
        [Description("Y of the fixed point.")] double? fixedY = null,
        [Description("Material name from the SOLIDWORKS Materials library, e.g. \"AISI 304\", \"Plain Carbon Steel\". Otherwise written as the Material property text.")] string? material = null,
        [Description("Description custom property.")] string? description = null,
        [Description("Extra file custom properties.")] Dictionary<string, string>? properties = null,
        [Description("Leave the new part open in SolidWorks. Default false (saved and closed).")] bool keepOpen = false,
        [Description("Part template (.prtdot). Default: SolidWorks' default part template.")] string? template = null,
        [Description("Length unit for every length in and out: " + LengthUnit.Choices + ". When given, the new part's document units are set to it too.")] string? units = null)
    {
        if (!TryUnit(units, out var unit, out var error)) return error;
        var options = Options(unit, thickness, bendRadius, kFactor, material, description, properties, keepOpen, template);
        (double, double)? fixedPoint = fixedX.HasValue && fixedY.HasValue ? (fixedX.Value, fixedY.Value) : null;

        return await CreateAsync(path, options, unit, units, notes => (outline, null, holes ?? new(), slots ?? new(), bends ?? new(), fixedPoint), null);
    }

    [McpServerTool(Name = "create_flange"), Description(
        "Creates a NEW flat ring/flange sheet metal part (.SLDPRT): outside diameter, optional inside diameter, and a pattern of equally " +
        "spaced holes or slots on a bolt circle. Saved to `path` (never overwrites).")]
    public async Task<CreatePartResult> CreateFlange(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness.")] double thickness,
        [Description("Outside diameter.")] double outsideDiameter,
        [Description("Inside (center hole) diameter. 0 = none.")] double insideDiameter = 0,
        [Description("Bolt circle diameter. Required when holeCount > 0.")] double boltCircleDiameter = 0,
        [Description("Number of equally spaced holes/slots.")] int holeCount = 0,
        [Description("Hole diameter (round holes), or slot width when slotLength > 0.")] double holeDiameter = 0,
        [Description("Slot length end-arc center to center. 0 = round holes.")] double slotLength = 0,
        [Description("\"radial\" (slot runs along the radius) or \"tangential\" (straight, square to the radius).")] string slotOrientation = "radial",
        [Description("Angle of the first hole, degrees from +X, counterclockwise.")] double startAngle = 0,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null,
        [Description("Length unit for every length in and out: " + LengthUnit.Choices + ". When given, the new part's document units are set to it too.")] string? units = null)
    {
        if (!TryUnit(units, out var unit, out var error)) return error;
        var options = Options(unit, thickness, null, 0.5, material, description, properties, keepOpen, template);

        return await CreateAsync(path, options, unit, units, notes =>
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
        [Description("Material thickness.")] double thickness,
        [Description("Large end diameter.")] double largeDiameter,
        [Description("Small end diameter.")] double smallDiameter,
        [Description("Vertical height of the cone (axial distance between the ends).")] double height,
        [Description("What the diameters measure: \"inside\", \"outside\" or \"mean\" (mid-thickness).")] string diameterReference = "inside",
        [Description("Split the cone into this many equal pieces (seams). Default 1.")] int pieces = 1,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null,
        [Description("Length unit for every length in and out: " + LengthUnit.Choices + ". When given, the new part's document units are set to it too.")] string? units = null)
    {
        if (!TryUnit(units, out var unit, out var error)) return error;
        var options = Options(unit, thickness, null, 0.5, material, description, properties, keepOpen, template);
        var geometry = new Dictionary<string, double>();

        // Worked out in the caller's units (the math doesn't care); CreateAsync converts the sector.
        return await CreateAsync(path, options, unit, units, notes =>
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

            geometry["meanLargeDiameter"] = unit.Round(rl * 2);
            geometry["meanSmallDiameter"] = unit.Round(rs * 2);
            geometry["slantHeight"] = unit.Round(outer - inner);
            geometry["flatOuterRadius"] = unit.Round(outer);
            geometry["flatInnerRadius"] = unit.Round(inner);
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
        [Description("Material thickness.")] double thickness,
        [Description("Leg lengths in profile order, to the virtual sharps (outside dimensions unless dimensionsTo = inside).")] List<double> legs,
        [Description("Length the profile runs (extrude depth).")] double length,
        [Description("One bend between each pair of legs (legs.Count - 1). Default: all 90 degrees, left.")] List<FormedBendSpec>? bends = null,
        [Description("\"outside\" (default) or \"inside\": which face the leg lengths measure, relative to the first bend.")] string dimensionsTo = "outside",
        [Description("Holes on legs.")] List<FormedHoleSpec>? holes = null,
        [Description("Straight slots on legs.")] List<FormedSlotSpec>? slots = null,
        [Description("Inside bend radius. Default = thickness.")] double? bendRadius = null,
        [Description("K-factor. Default 0.5.")] double kFactor = 0.5,
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null,
        [Description("Length unit for every length in and out: " + LengthUnit.Choices + ". When given, the new part's document units are set to it too.")] string? units = null)
    {
        if (!TryUnit(units, out var unit, out var error)) return error;
        var options = Options(unit, thickness, bendRadius, kFactor, material, description, properties, keepOpen, template);
        var legList = (legs ?? new List<double>()).Select(unit.ToMeters).ToList();
        var bendList = bends ?? Enumerable.Range(0, Math.Max(0, legList.Count - 1)).Select(_ => new FormedBendSpec()).ToList();
        var to = dimensionsTo?.Trim().ToLowerInvariant();
        if (to != "outside" && to != "inside")
            return new CreatePartResult { Success = false, Error = "dimensionsTo must be \"outside\" or \"inside\"." };

        return await CreateAsync(path, options, unit, units, (sw, notes) => PartBuilder.BuildFormed(
            sw, options, legList, bendList, unit.ToMeters(length), to == "outside",
            (holes ?? new()).ToMeters(unit), (slots ?? new()).ToMeters(unit), notes), null);
    }

    [McpServerTool(Name = "create_pan"), Description(
        "Creates a NEW sheet metal pan (.SLDPRT): a rectangular base with a flange bent up on each chosen side, made the way you " +
        "would in SolidWorks: a flat Base-Flange rectangle plus ONE Edge-Flange feature on all the flanged edges, with SolidWorks' own " +
        "corners and bend relief. Sizes are OUTSIDE dimensions by default: length x width over the flanges, and flange height from the " +
        "underside of the base. SolidWorks develops the flat from thickness, bend radius and K-factor. E.g. a 24 x 12 x 1.5 pan: " +
        "length 24, width 12, height 1.5. `sides` picks which edges get a flange (default all four); `heights` sets a different height " +
        "for a side. Saved to `path` (never overwrites). Returns the flat size.")]
    public async Task<CreatePartResult> CreatePan(
        [Description("Full path for the new .SLDPRT. Must not exist yet.")] string path,
        [Description("Material thickness.")] double thickness,
        [Description("Length along X (the left and right flanges are its ends).")] double length,
        [Description("Width along Y (the bottom and top flanges are its ends).")] double width,
        [Description("Flange height for every flanged side, unless `heights` overrides a side.")] double height,
        [Description("Sides that get a flange: any of \"left\", \"right\", \"bottom\", \"top\". Default all four.")] List<string>? sides = null,
        [Description("Height per side, e.g. {\"left\": 2, \"right\": 2}; overrides `height` for those sides.")] Dictionary<string, double>? heights = null,
        [Description("\"outside\" (default) or \"inside\": whether length, width and heights measure the outside or the inside of the pan.")] string dimensionsTo = "outside",
        [Description("Inside bend radius. Default = thickness.")] double? bendRadius = null,
        [Description("K-factor. Default 0.5.")] double kFactor = 0.5,
        [Description("Bend relief where a flange ends at a corner: \"rectangular\" (default), \"obround\" (round) or \"tear\".")] string relief = "rectangular",
        string? material = null,
        string? description = null,
        Dictionary<string, string>? properties = null,
        bool keepOpen = false,
        string? template = null,
        [Description("Length unit for every length in and out: " + LengthUnit.Choices + ". When given, the new part's document units are set to it too.")] string? units = null)
    {
        if (!TryUnit(units, out var unit, out var error)) return error;
        var options = Options(unit, thickness, bendRadius, kFactor, material, description, properties, keepOpen, template);
        var geometry = new Dictionary<string, double>();

        PanSpec pan;
        try
        {
            pan = Pan(length, width, height, thickness, sides, heights, dimensionsTo, relief);
        }
        catch (ArgumentException ex)
        {
            return new CreatePartResult { Success = false, Error = ex.Message };
        }

        // Report the outside sizes the pan was built to, in the caller's units.
        geometry["outsideLength"] = unit.Round(pan.Length);
        geometry["outsideWidth"] = unit.Round(pan.Width);
        foreach (var (side, h) in pan.Flanges())
            geometry[side + "Height"] = unit.Round(h);

        var meters = new PanSpec
        {
            Length = unit.ToMeters(pan.Length),
            Width = unit.ToMeters(pan.Width),
            Heights = pan.Heights.ToDictionary(kv => kv.Key, kv => unit.ToMeters(kv.Value)),
            ReliefType = pan.ReliefType
        };
        return await CreateAsync(path, options, unit, units, (sw, notes) => PartBuilder.BuildPan(sw, options, meters, notes), geometry);
    }

    /// <summary>The pan in the caller's units, converted to outside dimensions.</summary>
    private static PanSpec Pan(double length, double width, double height, double thickness, List<string>? sides,
        Dictionary<string, double>? heights, string dimensionsTo, string relief)
    {
        var to = dimensionsTo?.Trim().ToLowerInvariant();
        if (to != "outside" && to != "inside")
            throw new ArgumentException("dimensionsTo must be \"outside\" or \"inside\".");

        var chosen = (sides ?? PanSpec.Sides.ToList()).Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList();
        var overrides = (heights ?? new()).ToDictionary(kv => kv.Key.Trim().ToLowerInvariant(), kv => kv.Value);
        foreach (var s in chosen.Concat(overrides.Keys))
            if (!PanSpec.Sides.Contains(s))
                throw new ArgumentException($"Unknown side \"{s}\": use left, right, bottom or top.");
        foreach (var s in overrides.Keys)
            if (!chosen.Contains(s))
                chosen.Add(s);
        if (chosen.Count == 0)
            throw new ArgumentException("sides is empty: a pan needs a flange on at least one side.");

        int reliefType = relief?.Trim().ToLowerInvariant() switch
        {
            "rectangular" or "rectangle" or null or "" => (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular,
            "obround" or "round" => (int)swSheetMetalReliefTypes_e.swSheetMetalReliefObround,
            "tear" => (int)swSheetMetalReliefTypes_e.swSheetMetalReliefTear,
            _ => throw new ArgumentException("relief must be rectangular, obround or tear.")
        };

        // Inside dimensions: each flange adds a thickness to the size across it and to its own height.
        double grow = to == "inside" ? thickness : 0;
        var pan = new PanSpec
        {
            Length = length + grow * chosen.Count(s => s is "left" or "right"),
            Width = width + grow * chosen.Count(s => s is "bottom" or "top"),
            ReliefType = reliefType
        };
        foreach (var s in chosen)
            pan.Heights[s] = (overrides.TryGetValue(s, out var h) ? h : height) + grow;
        return pan;
    }

    private static bool TryUnit(string? units, out LengthUnit unit, out CreatePartResult error)
    {
        try
        {
            unit = LengthUnit.Parse(units);
            error = null!;
            return true;
        }
        catch (ArgumentException ex)
        {
            unit = LengthUnit.Inch;
            error = new CreatePartResult { Success = false, Error = ex.Message };
            return false;
        }
    }

    /// <summary>Part options, with thickness and bend radius converted to meters for the builder.</summary>
    private static PartOptions Options(LengthUnit unit, double thickness, double? bendRadius, double kFactor, string? material,
        string? description, Dictionary<string, string>? properties, bool keepOpen, string? template) => new()
    {
        Unit = unit,
        Thickness = unit.ToMeters(thickness),
        BendRadius = unit.ToMeters(bendRadius ?? thickness),
        KFactor = kFactor,
        Material = material,
        Description = description,
        Properties = properties,
        KeepOpen = keepOpen,
        Template = template
    };

    /// <summary>Builds a flat-blank part. <paramref name="describe"/> returns its shape in <paramref name="unit"/>.</summary>
    private Task<CreatePartResult> CreateAsync(
        string path,
        PartOptions options,
        LengthUnit unit,
        string? unitsGiven,
        Func<List<string>, (OutlineSpec? Outline, SectorSpec? Sector, List<HoleSpec> Holes, List<SlotSpec> Slots, List<BendSpec> Bends, (double, double)? Fixed)> describe,
        Dictionary<string, double>? geometry) =>
        CreateAsync(path, options, unit, unitsGiven, (sw, notes) =>
        {
            var shape = describe(notes);
            (double, double)? fixedPoint = shape.Fixed is { } f ? (unit.ToMeters(f.Item1), unit.ToMeters(f.Item2)) : null;
            return PartBuilder.Build(sw, options, shape.Outline.ToMeters(unit), shape.Sector.ToMeters(unit),
                shape.Holes.ToMeters(unit), shape.Slots.ToMeters(unit), shape.Bends.ToMeters(unit), fixedPoint, notes);
        }, geometry);

    private async Task<CreatePartResult> CreateAsync(
        string path,
        PartOptions options,
        LengthUnit unit,
        string? unitsGiven,
        Func<SldWorks, List<string>, ModelDoc2> build,
        Dictionary<string, double>? geometry)
    {
        var notes = new List<string>();
        try
        {
            var fullPath = NewFilePath(path, ".sldprt");
            var sw = await _session.GetSldWorksAsync();
            var model = build(sw, notes);
            var result = new CreatePartResult { Success = true, Path = fullPath, Units = unit.Name, Geometry = geometry, Notes = notes };

            try
            {
                if (!string.IsNullOrWhiteSpace(unitsGiven))
                    unit.ApplyTo(model);
                Save(model, fullPath);
                Summarize(model, result, unit);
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

    private static void Summarize(ModelDoc2 model, CreatePartResult result, LengthUnit unit)
    {
        if (model is not PartDoc part)
            return;

        var smFeature = SwUtil.FeaturesOfType(model, "SheetMetal").FirstOrDefault();
        if (smFeature?.GetDefinition() is SheetMetalFeatureData data)
            result.Thickness = unit.Report(data.Thickness);

        result.BendCount = SwUtil.FeaturesOfType(model, "FlatPattern").Sum(fp => SwUtil.SubFeaturesOfType(fp, "UiBend").Count);
        result.Material = SwUtil.GetMaterial(part, "") is { Length: > 0 } m ? m : null;

        var size = ModelTools.MeasureFlatPattern(model, part, result.Notes);
        if (size != null)
        {
            result.FlatLength = unit.Report(size.Value.Length);
            result.FlatWidth = unit.Report(size.Value.Width);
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
