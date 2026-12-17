using System.ComponentModel;

namespace SolidWorksMcp;

// Inputs for the part-creation tools. All lengths are inches, angles degrees, in flat-pattern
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
    public double Thickness { get; set; }
    public double BendRadius { get; set; }
    public double KFactor { get; set; } = 0.5;
    public string? Material { get; set; }
    public string? Description { get; set; }
    public Dictionary<string, string>? Properties { get; set; }
    public string? Template { get; set; }
    public bool KeepOpen { get; set; }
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
