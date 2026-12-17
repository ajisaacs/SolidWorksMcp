using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

/// <summary>
/// Opens and closes SolidWorks documents by path on behalf of the MCP tools, and remembers
/// which documents this server opened. Only those may ever be closed: SolidWorks can hold
/// the user's own documents (including unsaved ones like "Part2"), and closing one of those
/// would throw away their work. Documents are never saved from here.
/// </summary>
public class DocumentSession
{
    private readonly SolidWorksConnection _connection;

    /// <summary>Full paths (upper-cased) of documents this server opened and has not closed yet.</summary>
    private readonly HashSet<string> _openedByServer = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Documents that were already loaded but hidden (e.g. a component of the user's open assembly)
    /// when this server showed them. Closing them would unload what the assembly uses, so "closing"
    /// one only hides its window again.
    /// </summary>
    private readonly HashSet<string> _shownByServer = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _lock = new();

    public DocumentSession(SolidWorksConnection connection)
    {
        _connection = connection;
    }

    public Task<SldWorks> GetSldWorksAsync() => _connection.GetAsync();

    /// <summary>
    /// Records a document this server created (a new part or drawing it saved and kept open),
    /// so close_document may close it.
    /// </summary>
    public void TrackCreated(string path)
    {
        lock (_lock)
            _openedByServer.Add(Path.GetFullPath(path));
    }

    public bool WasOpenedByServer(string path)
    {
        lock (_lock)
            return _openedByServer.Contains(Normalize(path)) || _shownByServer.Contains(Normalize(path));
    }

    /// <summary>Finds a document already loaded in SolidWorks by full path, or null.</summary>
    public static ModelDoc2? FindLoaded(SldWorks sw, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        return sw.GetOpenDocumentByName(path) as ModelDoc2;
    }

    /// <summary>
    /// Opens <paramref name="path"/> (read-only and silently unless told otherwise) and makes it the
    /// active document. A document that is already open is just activated and is left as the user's.
    /// </summary>
    public async Task<OpenOutcome> OpenAsync(string path, bool readOnly = true, string? configuration = null)
    {
        var sw = await GetSldWorksAsync();
        var fullPath = Path.GetFullPath(path);

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"File not found: {fullPath}");

        var docType = GetDocumentType(fullPath);
        if (docType == swDocumentTypes_e.swDocNONE)
            throw new ArgumentException("Only .SLDPRT, .SLDASM and .SLDDRW files can be opened.");

        var existing = FindLoaded(sw, fullPath);
        if (existing != null)
        {
            bool wasVisible = existing.Visible;
            bool tracked;
            lock (_lock)
                tracked = _openedByServer.Contains(fullPath) || _shownByServer.Contains(fullPath);

            if (!wasVisible && !tracked)
            {
                // Loaded in memory only (component of an open assembly): show it, remember to hide it again.
                lock (_lock)
                    _shownByServer.Add(fullPath);
            }

            Activate(sw, existing);
            return new OpenOutcome(existing, AlreadyOpen: wasVisible && !tracked, OpenedNow: false,
                ShownNow: !wasVisible && !tracked, Errors: 0, Warnings: 0);
        }

        int options = (int)swOpenDocOptions_e.swOpenDocOptions_Silent;
        if (readOnly)
            options |= (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;

        int errors = 0, warnings = 0;
        var model = sw.OpenDoc6(fullPath, (int)docType, options, configuration ?? "", ref errors, ref warnings) as ModelDoc2;

        if (model == null)
            throw new InvalidOperationException($"SolidWorks could not open {fullPath}: {DescribeOpenErrors(errors)}");

        lock (_lock)
            _openedByServer.Add(fullPath);

        Activate(sw, model);
        return new OpenOutcome(model, AlreadyOpen: false, OpenedNow: true, ShownNow: false, Errors: errors, Warnings: warnings);
    }

    /// <summary>
    /// Closes a document this server opened, without saving. Refuses anything else.
    /// </summary>
    public async Task<string> CloseAsync(string path)
    {
        var sw = await GetSldWorksAsync();
        var fullPath = Path.GetFullPath(path);

        bool opened, shown;
        lock (_lock)
        {
            opened = _openedByServer.Contains(fullPath);
            shown = _shownByServer.Contains(fullPath);
        }

        if (!opened && !shown)
            throw new InvalidOperationException(
                "Not closed: this document was not opened by this MCP server (it may be the user's, possibly with unsaved changes). Only documents opened with open_document/export_document can be closed here.");

        var model = FindLoaded(sw, fullPath);

        lock (_lock)
        {
            _openedByServer.Remove(fullPath);
            _shownByServer.Remove(fullPath);
        }

        if (model == null)
            return "Document was no longer open.";

        if (shown)
        {
            // Still needed by the user's assembly: hide the window instead of unloading it.
            model.Visible = false;
            return "Window hidden (document stays loaded for the user's open assembly).";
        }

        // CloseDoc never saves and never prompts.
        sw.CloseDoc(model.GetTitle());
        return "Closed without saving.";
    }

    /// <summary>
    /// Resolves the document a read tool works on: the given path (which must already be open),
    /// or the active document when no path is given.
    /// </summary>
    public async Task<ModelDoc2> ResolveAsync(string? path)
    {
        var sw = await GetSldWorksAsync();

        if (string.IsNullOrWhiteSpace(path))
        {
            return sw.ActiveDoc as ModelDoc2
                ?? throw new InvalidOperationException("No active document in SolidWorks.");
        }

        var fullPath = Path.GetFullPath(path);
        return FindLoaded(sw, fullPath)
            ?? throw new InvalidOperationException($"Document is not open: {fullPath}. Open it first with open_document.");
    }

    public static string TypeName(ModelDoc2 model) =>
        model is PartDoc ? "Part" : model is AssemblyDoc ? "Assembly" : model is DrawingDoc ? "Drawing" : "Unknown";

    public static void Activate(SldWorks sw, ModelDoc2 model)
    {
        int errors = 0;
        sw.ActivateDoc3(model.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
    }

    private static string Normalize(string path) => Path.GetFullPath(path);

    private static swDocumentTypes_e GetDocumentType(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".sldprt" => swDocumentTypes_e.swDocPART,
            ".sldasm" => swDocumentTypes_e.swDocASSEMBLY,
            ".slddrw" => swDocumentTypes_e.swDocDRAWING,
            _ => swDocumentTypes_e.swDocNONE
        };

    public static string DescribeOpenErrors(int errors)
    {
        if (errors == 0)
            return "unknown error";

        var names = Enum.GetValues<swFileLoadError_e>()
            .Where(e => (int)e != 0 && (errors & (int)e) == (int)e)
            .Select(e => e.ToString());
        return string.Join(", ", names) is { Length: > 0 } s ? s : $"error code {errors}";
    }

    public static List<string> DescribeOpenWarnings(int warnings)
    {
        if (warnings == 0)
            return new List<string>();

        return Enum.GetValues<swFileLoadWarning_e>()
            .Where(e => (int)e != 0 && (warnings & (int)e) == (int)e)
            .Select(e => e.ToString())
            .ToList();
    }
}

/// <param name="AlreadyOpen">The document was already open in a window (the user's); it must be left open.</param>
/// <param name="OpenedNow">This call loaded the document from disk.</param>
/// <param name="ShownNow">This call showed a document that was loaded but hidden (component of an open assembly).</param>
public record OpenOutcome(ModelDoc2 Model, bool AlreadyOpen, bool OpenedNow, bool ShownNow, int Errors, int Warnings);
