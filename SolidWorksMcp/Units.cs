using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

/// <summary>
/// A length unit the tools take and report values in: every length unit SolidWorks offers in
/// Document Properties > Units (feet-inches is a display format, so it reads and writes as inches).
/// </summary>
public sealed class LengthUnit
{
    /// <summary>Short name reported back, e.g. "mm".</summary>
    public string Name { get; }
    public double MetersPerUnit { get; }
    public swLengthUnit_e SwUnit { get; }

    private LengthUnit(string name, double metersPerUnit, swLengthUnit_e swUnit)
    {
        Name = name;
        MetersPerUnit = metersPerUnit;
        SwUnit = swUnit;
    }

    public static readonly LengthUnit Inch = new("in", 0.0254, swLengthUnit_e.swINCHES);
    public static readonly LengthUnit Foot = new("ft", 0.3048, swLengthUnit_e.swFEET);
    public static readonly LengthUnit Mil = new("mil", 0.0000254, swLengthUnit_e.swMIL);
    public static readonly LengthUnit MicroInch = new("uin", 0.0000000254, swLengthUnit_e.swUIN);
    public static readonly LengthUnit Millimeter = new("mm", 0.001, swLengthUnit_e.swMM);
    public static readonly LengthUnit Centimeter = new("cm", 0.01, swLengthUnit_e.swCM);
    public static readonly LengthUnit Meter = new("m", 1, swLengthUnit_e.swMETER);
    public static readonly LengthUnit Micron = new("um", 1e-6, swLengthUnit_e.swMICRON);
    public static readonly LengthUnit Nanometer = new("nm", 1e-9, swLengthUnit_e.swNANOMETER);
    public static readonly LengthUnit Angstrom = new("angstrom", 1e-10, swLengthUnit_e.swANGSTROM);

    /// <summary>Text for tool parameter descriptions.</summary>
    public const string Choices =
        "\"in\" (default), \"ft\", \"mil\" (0.001 in), \"uin\" (microinch), \"mm\", \"cm\", \"m\", \"um\" (micron), \"nm\" or \"angstrom\"";

    private static readonly Dictionary<string, LengthUnit> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["in"] = Inch, ["inch"] = Inch, ["inches"] = Inch, ["\""] = Inch,
        ["ft"] = Foot, ["foot"] = Foot, ["feet"] = Foot, ["'"] = Foot,
        ["mil"] = Mil, ["mils"] = Mil, ["thou"] = Mil,
        ["uin"] = MicroInch, ["µin"] = MicroInch, ["μin"] = MicroInch, ["microinch"] = MicroInch, ["microinches"] = MicroInch,
        ["mm"] = Millimeter, ["millimeter"] = Millimeter, ["millimeters"] = Millimeter, ["millimetre"] = Millimeter, ["millimetres"] = Millimeter,
        ["cm"] = Centimeter, ["centimeter"] = Centimeter, ["centimeters"] = Centimeter, ["centimetre"] = Centimeter, ["centimetres"] = Centimeter,
        ["m"] = Meter, ["meter"] = Meter, ["meters"] = Meter, ["metre"] = Meter, ["metres"] = Meter,
        ["um"] = Micron, ["µm"] = Micron, ["μm"] = Micron, ["micron"] = Micron, ["microns"] = Micron, ["micrometer"] = Micron, ["micrometers"] = Micron,
        ["nm"] = Nanometer, ["nanometer"] = Nanometer, ["nanometers"] = Nanometer,
        ["angstrom"] = Angstrom, ["angstroms"] = Angstrom, ["Å"] = Angstrom,
    };

    /// <summary>Parses a unit name. Null or blank means inches.</summary>
    public static LengthUnit Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Inch;
        if (Aliases.TryGetValue(text.Trim(), out var unit))
            return unit;
        throw new ArgumentException($"Unknown length unit '{text}'. Use {Choices}.");
    }

    /// <summary>
    /// Parses a unit for a tool that reads a document: also takes "document", meaning the
    /// document's own length unit (Document Properties > Units).
    /// </summary>
    public static LengthUnit ParseFor(string? text, ModelDoc2 model) =>
        string.Equals(text?.Trim(), "document", StringComparison.OrdinalIgnoreCase) ? OfDocument(model) : Parse(text);

    /// <summary>The document's linear unit. Feet-inches reads as inches.</summary>
    public static LengthUnit OfDocument(ModelDoc2 model) =>
        FromSw((swLengthUnit_e)model.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear));

    public static LengthUnit FromSw(swLengthUnit_e unit) => unit switch
    {
        swLengthUnit_e.swMM => Millimeter,
        swLengthUnit_e.swCM => Centimeter,
        swLengthUnit_e.swMETER => Meter,
        swLengthUnit_e.swFEET => Foot,
        swLengthUnit_e.swMIL => Mil,
        swLengthUnit_e.swUIN => MicroInch,
        swLengthUnit_e.swMICRON => Micron,
        swLengthUnit_e.swNANOMETER => Nanometer,
        swLengthUnit_e.swANGSTROM => Angstrom,
        _ => Inch // swINCHES, swFEETINCHES
    };

    public double ToMeters(double value) => value * MetersPerUnit;
    public double FromMeters(double meters) => meters / MetersPerUnit;
    public double FromInches(double inches) => inches * Inch.MetersPerUnit / MetersPerUnit;

    /// <summary>Converts a SolidWorks (meter) value and rounds it to about <paramref name="inchDecimals"/>
    /// decimals' worth of an inch, so every unit keeps the same precision as inches.</summary>
    public double Report(double meters, int inchDecimals = 4) => Round(FromMeters(meters), inchDecimals);

    /// <summary>Rounds a value in this unit to the precision <paramref name="inchDecimals"/> decimals give in inches.</summary>
    public double Round(double value, int inchDecimals = 4)
    {
        // Enough decimals to resolve 10^-inchDecimals inch in this unit: 4 in inches, 3 in mm,
        // 6 in feet or meters, 1 in mils.
        double step = Math.Pow(10, -inchDecimals) * Inch.MetersPerUnit / MetersPerUnit;
        int decimals = (int)Math.Ceiling(-Math.Log10(step) - 1e-9);
        return Math.Round(value, Math.Clamp(decimals, 0, 15));
    }

    /// <summary>
    /// Sets a document's units to this length unit: the matching standard unit system where there
    /// is one (IPS, MMGS, CGS, MKS), else a custom system with this linear unit.
    /// </summary>
    public void ApplyTo(ModelDoc2 model)
    {
        var system = SwUnit switch
        {
            swLengthUnit_e.swINCHES => swUnitSystem_e.swUnitSystem_IPS,
            swLengthUnit_e.swMM => swUnitSystem_e.swUnitSystem_MMGS,
            swLengthUnit_e.swCM => swUnitSystem_e.swUnitSystem_CGS,
            swLengthUnit_e.swMETER => swUnitSystem_e.swUnitSystem_MKS,
            _ => swUnitSystem_e.swUnitSystem_Custom
        };

        model.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitSystem, (int)system);
        if (system == swUnitSystem_e.swUnitSystem_Custom)
            model.SetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear, (int)SwUnit);
    }

    public override string ToString() => Name;
}
