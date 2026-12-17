namespace SolidWorksMcp;

public class DocumentDto
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string DocumentType { get; set; } = "";
}

public class ConnectionStatusResult
{
    public bool Success { get; set; }
    public string? SolidWorksVersion { get; set; }
    public DocumentDto? ActiveDocument { get; set; }
    public string? Error { get; set; }
}

public class ExportFlatPatternResult
{
    public bool Success { get; set; }
    public string? OutputPath { get; set; }
    public string? Configuration { get; set; }
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
}


public class OpenDocumentResult
{
    public bool Success { get; set; }
    public DocumentDto? Document { get; set; }
    /// <summary>True when the document was already open in SolidWorks (the user's); close_document will refuse it.</summary>
    public bool AlreadyOpen { get; set; }
    public bool ReadOnly { get; set; }
    public string? ActiveConfiguration { get; set; }
    public List<string> Configurations { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string? Error { get; set; }
}

public class CloseDocumentResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
}

public class OpenDocumentDto
{
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string DocumentType { get; set; } = "";
    public bool Visible { get; set; }
    public bool ReadOnly { get; set; }
    /// <summary>Has unsaved changes in SolidWorks.</summary>
    public bool Dirty { get; set; }
    public bool OpenedByServer { get; set; }
}

public class ListOpenDocumentsResult
{
    public bool Success { get; set; }
    public List<OpenDocumentDto> Documents { get; set; } = new();
    public string? Error { get; set; }
}

public class SheetMetalFeatureDto
{
    public string FeatureName { get; set; } = "";
    public double Thickness { get; set; }
    public double BendRadius { get; set; }
    /// <summary>KFactor, BendAllowance, BendDeduction, BendTable or BendCalculation.</summary>
    public string BendAllowanceType { get; set; } = "";
    public double? KFactor { get; set; }
    public double? BendAllowance { get; set; }
    public double? BendDeduction { get; set; }
    public string? BendTableFile { get; set; }
    public bool UsesGaugeTable { get; set; }
    public string? GaugeTableFile { get; set; }
    public bool AutoRelief { get; set; }
    public double? ReliefRatio { get; set; }
}

public class CutListItemDto
{
    public string Name { get; set; } = "";
    public Dictionary<string, string> Properties { get; set; } = new();
}

public class SheetMetalInfoResult
{
    public bool Success { get; set; }
    public string? Document { get; set; }
    public string? Configuration { get; set; }
    /// <summary>Length unit of every length in this result.</summary>
    public string Units { get; set; } = "in";
    public bool IsSheetMetal { get; set; }
    /// <summary>Folded, Flattened, or None.</summary>
    public string? BendState { get; set; }
    public string? Material { get; set; }
    public List<SheetMetalFeatureDto> SheetMetal { get; set; } = new();
    /// <summary>Number of bends in the flat pattern(s) (UiBend sub-features).</summary>
    public int BendCount { get; set; }
    /// <summary>Flat blank length, from the sheet metal cut-list item's "Bounding Box Length".</summary>
    public double? FlatLength { get; set; }
    /// <summary>Flat blank width, from the sheet metal cut-list item's "Bounding Box Width".</summary>
    public double? FlatWidth { get; set; }
    /// <summary>All cut-list item properties (SolidWorks' own sheet metal data: bounding box, cutting length, pierces, bends...).</summary>
    public List<CutListItemDto> CutListItems { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
}

public class CustomPropertyDto
{
    public string Name { get; set; } = "";
    /// <summary>Text as entered, e.g. "SW-Material@Part1.SLDPRT".</summary>
    public string Expression { get; set; } = "";
    /// <summary>Evaluated value.</summary>
    public string Value { get; set; } = "";
    public string Type { get; set; } = "";
}

public class ConfigurationPropertiesDto
{
    public string Configuration { get; set; } = "";
    public string? Material { get; set; }
    public List<CustomPropertyDto> Properties { get; set; } = new();
}

public class CustomPropertiesResult
{
    public bool Success { get; set; }
    public string? Document { get; set; }
    public string? ActiveConfiguration { get; set; }
    public List<CustomPropertyDto> FileProperties { get; set; } = new();
    public List<ConfigurationPropertiesDto> Configurations { get; set; } = new();
    public List<CutListItemDto> CutListItems { get; set; } = new();
    public string? Error { get; set; }
}

public class FeatureDto
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Suppressed { get; set; }
    public List<FeatureDto>? SubFeatures { get; set; }
}

public class FeaturesResult
{
    public bool Success { get; set; }
    public string? Document { get; set; }
    public string? Configuration { get; set; }
    public List<FeatureDto> Features { get; set; } = new();
    public string? Error { get; set; }
}

public class DimensionDto
{
    /// <summary>Full dimension name, e.g. "D1@Sketch1@PART.SLDPRT" (name@feature@document).</summary>
    public string FullName { get; set; } = "";
    public string Feature { get; set; } = "";
    public double Value { get; set; }
    /// <summary>Length unit (e.g. "in", "mm") or "deg".</summary>
    public string Unit { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>True for driving (model-controlling) dimensions, false for driven/reference ones.</summary>
    public bool Driving { get; set; }
}

public class DimensionsResult
{
    public bool Success { get; set; }
    public string? Document { get; set; }
    public string? Configuration { get; set; }
    public List<DimensionDto> Dimensions { get; set; } = new();
    public string? Error { get; set; }
}

public class ComponentDto
{
    public string Name { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string Configuration { get; set; } = "";
    /// <summary>Name of the parent sub-assembly component, or null for top level.</summary>
    public string? Parent { get; set; }
    public string Suppression { get; set; } = "";
    public bool IsVirtual { get; set; }
    public bool ExcludeFromBom { get; set; }
}

public class ComponentSummaryDto
{
    public string FilePath { get; set; } = "";
    public string Configuration { get; set; } = "";
    /// <summary>Count of unsuppressed instances (all levels, or top level only when topLevelOnly).</summary>
    public int Quantity { get; set; }
}

public class ListComponentsResult
{
    public bool Success { get; set; }
    public string? Document { get; set; }
    public string? Configuration { get; set; }
    public List<ComponentDto> Components { get; set; } = new();
    public List<ComponentSummaryDto> Summary { get; set; } = new();
    public string? Error { get; set; }
}
