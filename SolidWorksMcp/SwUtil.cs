using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SolidWorksMcp;

/// <summary>Small SolidWorks API helpers. SolidWorks works in meters and radians; the tools speak inches and degrees.</summary>
public static class SwUtil
{
    public const double MetersPerInch = 0.0254;

    public static double In(double inches) => inches * MetersPerInch;
    public static double ToIn(double meters) => meters / MetersPerInch;
    public static double Rad(double degrees) => degrees * Math.PI / 180.0;

    public static List<Feature> FeaturesOfType(ModelDoc2 model, string typeName)
    {
        var list = new List<Feature>();
        for (var f = model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
        {
            if (f.GetTypeName2() == typeName)
                list.Add(f);
        }
        return list;
    }

    public static List<Feature> SubFeaturesOfType(Feature feature, string typeName)
    {
        var list = new List<Feature>();
        for (var s = feature.GetFirstSubFeature() as Feature; s != null; s = s.GetNextSubFeature() as Feature)
        {
            if (s.GetTypeName2() == typeName)
                list.Add(s);
        }
        return list;
    }

    public static string? GetMaterial(PartDoc part, string configuration)
    {
        try { return part.GetMaterialPropertyName2(configuration, out _); }
        catch { return null; }
    }

    private static readonly Regex XmlTag = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>SolidWorks wraps some property values in formatting tags.</summary>
    public static string StripTags(string? s) => string.IsNullOrEmpty(s) ? "" : XmlTag.Replace(s, "");
}
