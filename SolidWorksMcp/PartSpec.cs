using System.ComponentModel;

namespace SolidWorksMcp;

// Inputs for the part-creation tools. Lengths are in the tool's `units` (converted to meters by
// SpecUnits before building), angles degrees, in flat-pattern
// (X, Y) coordinates on the sketch plane, origin at the lower-left of a rectangle outline or
// the center of a circle outline.

public class OutlineSpec
{
    [Description("\"rectangle\" (Width x Height from the origin), \"circle\" (Diameter, centered on the origin) or \"polygon\" (Points, closed automatically).")]
    public string Shape { get; set; } = "rectangle";

    public double Width { get; set; }
    public double Height { get; set; }

    [Description("Corner radius for a rectangle outline (0 = sharp corners).")]
    public double CornerRadius { get; set; }

    public double Diameter { get; set; }

    [Description("Polygon vertices as [x, y] pairs, in order.")]
    public List<double[]>? Points { get; set; }
}

public class HoleSpec
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Diameter { get; set; }
}

public class SlotSpec
{
    [Description("Center of the first end arc.")]
    public double X1 { get; set; }
    public double Y1 { get; set; }
    [Description("Center of the second end arc.")]
    public double X2 { get; set; }
    public double Y2 { get; set; }
    [Description("Slot width (= end arc diameter).")]
    public double Width { get; set; }
}

public class BendSpec
{
    [Description("Bend line start, in flat-pattern coordinates. The line is the bend centerline in the flat pattern; it is extended across the whole part.")]
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }

    [Description("Bend angle in degrees (90 = right angle).")]
    public double Angle { get; set; } = 90;

    [Description("\"up\" (toward +Z, the side the part is sketched from) or \"down\".")]
    public string Direction { get; set; } = "up";

    [Description("Inside bend radius for this bend. Defaults to the part's bend radius.")]
    public double? Radius { get; set; }
}

/// <summary>Annular sector (cone flat pattern), centered on the origin and symmetric about +Y.</summary>
public class SectorSpec
{
    public double InnerRadius { get; set; }
    public double OuterRadius { get; set; }
    public double AngleDeg { get; set; }
}

public class PartOptions
{
    /// <summary>The caller's length unit, for messages only: every length here is meters.</summary>
    public LengthUnit Unit { get; set; } = LengthUnit.Inch;
    public double Thickness { get; set; }
    public double BendRadius { get; set; }
    public double KFactor { get; set; } = 0.5;
    public string? Material { get; set; }
    public string? Description { get; set; }
    public Dictionary<string, string>? Properties { get; set; }
    public string? Template { get; set; }
    public bool KeepOpen { get; set; }
}

/// <summary>
/// A pan for the builder, in meters: outside length (X) x width (Y), and the outside height of the
/// flange on each side, from the underside of the base. A null height = no flange on that side.
/// "left"/"right" are the X = 0 / X = length edges, "bottom"/"top" the Y = 0 / Y = width edges.
/// </summary>
public class PanSpec
{
    public static readonly string[] Sides = { "left", "right", "bottom", "top" };

    public double Length { get; set; }
    public double Width { get; set; }
    public Dictionary<string, double> Heights { get; set; } = new();
    /// <summary>swSheetMetalReliefTypes_e: bend relief of the edge flange and auto relief of the base.</summary>
    public int ReliefType { get; set; } = 1;

    public IEnumerable<(string Side, double Height)> Flanges() =>
        Sides.Where(Heights.ContainsKey).Select(s => (s, Heights[s]));
}

// Inputs for create_formed_part: a formed profile (outside dimensions) extruded to a length.

public class FormedBendSpec
{
    [Description("Bend angle in degrees: how far the next leg turns from straight (90 = square, 45 = a 135 degree included angle).")]
    public double Angle { get; set; } = 90;

    [Description("Which way the next leg turns, looking at the profile: \"left\" (counterclockwise) or \"right\".")]
    public string Direction { get; set; } = "left";
}

public class FormedHoleSpec
{
    [Description("Leg number, 0-based in profile order.")]
    public int Leg { get; set; }

    [Description("Distance along the leg from its start (leg 0: its free end; later legs: the virtual sharp of the bend before it), on the dimensioned face.")]
    public double X { get; set; }

    [Description("Distance along the part's length from its starting edge.")]
    public double Y { get; set; }

    public double Diameter { get; set; }
}

public class FormedSlotSpec
{
    [Description("Leg number, 0-based in profile order.")]
    public int Leg { get; set; }

    [Description("First end-arc center: X along the leg, Y along the length (same as a hole).")]
    public double X1 { get; set; }
    public double Y1 { get; set; }
    [Description("Second end-arc center.")]
    public double X2 { get; set; }
    public double Y2 { get; set; }
    [Description("Slot width (= end arc diameter).")]
    public double Width { get; set; }
}

/// <summary>
/// Converts tool inputs from the caller's length unit into the meters the builder (and SolidWorks) works in.
/// Angles, counts and the K-factor are left alone.
/// </summary>
public static class SpecUnits
{
    public static OutlineSpec? ToMeters(this OutlineSpec? o, LengthUnit u) => o == null ? null : new OutlineSpec
    {
        Shape = o.Shape,
        Width = u.ToMeters(o.Width),
        Height = u.ToMeters(o.Height),
        CornerRadius = u.ToMeters(o.CornerRadius),
        Diameter = u.ToMeters(o.Diameter),
        Points = o.Points?.Select(p => p.Select(u.ToMeters).ToArray()).ToList()
    };

    public static List<HoleSpec> ToMeters(this List<HoleSpec> holes, LengthUnit u) =>
        holes.Select(h => new HoleSpec { X = u.ToMeters(h.X), Y = u.ToMeters(h.Y), Diameter = u.ToMeters(h.Diameter) }).ToList();

    public static List<SlotSpec> ToMeters(this List<SlotSpec> slots, LengthUnit u) =>
        slots.Select(s => new SlotSpec
        {
            X1 = u.ToMeters(s.X1), Y1 = u.ToMeters(s.Y1),
            X2 = u.ToMeters(s.X2), Y2 = u.ToMeters(s.Y2),
            Width = u.ToMeters(s.Width)
        }).ToList();

    public static List<BendSpec> ToMeters(this List<BendSpec> bends, LengthUnit u) =>
        bends.Select(b => new BendSpec
        {
            X1 = u.ToMeters(b.X1), Y1 = u.ToMeters(b.Y1),
            X2 = u.ToMeters(b.X2), Y2 = u.ToMeters(b.Y2),
            Angle = b.Angle,
            Direction = b.Direction,
            Radius = b.Radius.HasValue ? u.ToMeters(b.Radius.Value) : null
        }).ToList();

    public static SectorSpec? ToMeters(this SectorSpec? s, LengthUnit u) => s == null ? null : new SectorSpec
    {
        InnerRadius = u.ToMeters(s.InnerRadius),
        OuterRadius = u.ToMeters(s.OuterRadius),
        AngleDeg = s.AngleDeg
    };

    public static List<FormedHoleSpec> ToMeters(this List<FormedHoleSpec> holes, LengthUnit u) =>
        holes.Select(h => new FormedHoleSpec { Leg = h.Leg, X = u.ToMeters(h.X), Y = u.ToMeters(h.Y), Diameter = u.ToMeters(h.Diameter) }).ToList();

    public static List<FormedSlotSpec> ToMeters(this List<FormedSlotSpec> slots, LengthUnit u) =>
        slots.Select(s => new FormedSlotSpec
        {
            Leg = s.Leg,
            X1 = u.ToMeters(s.X1), Y1 = u.ToMeters(s.Y1),
            X2 = u.ToMeters(s.X2), Y2 = u.ToMeters(s.Y2),
            Width = u.ToMeters(s.Width)
        }).ToList();
}
