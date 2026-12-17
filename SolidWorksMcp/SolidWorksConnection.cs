using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;

namespace SolidWorksMcp;

/// <summary>
/// The COM connection to SolidWorks: attaches to the running instance (found in the Running
/// Object Table, since .NET 8 has no Marshal.GetActiveObject), or starts one if none is running.
/// </summary>
public class SolidWorksConnection
{
    private SldWorks? _sw;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<SldWorks> GetAsync()
    {
        if (_sw != null && IsAlive(_sw))
            return _sw;

        await _gate.WaitAsync();
        try
        {
            if (_sw != null && IsAlive(_sw))
                return _sw;

            _sw = await Task.Run(() =>
            {
                var sw = GetActiveObject("SldWorks.Application") as SldWorks;
                if (sw == null)
                {
                    var type = Type.GetTypeFromProgID("SldWorks.Application")
                        ?? throw new InvalidOperationException("SolidWorks is not installed (SldWorks.Application is not registered).");
                    sw = Activator.CreateInstance(type) as SldWorks;
                }

                if (sw == null)
                    throw new InvalidOperationException("Could not connect to SolidWorks.");

                sw.Visible = true;
                return sw;
            });

            return _sw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A cached connection goes stale if SolidWorks was closed and restarted.</summary>
    private static bool IsAlive(SldWorks sw)
    {
        try { _ = sw.RevisionNumber(); return true; }
        catch { return false; }
    }

    [DllImport("ole32.dll")]
    private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable rot);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(int reserved, out IBindCtx bindCtx);

    private static object? GetActiveObject(string progId)
    {
        IRunningObjectTable? rot = null;
        IEnumMoniker? enumMoniker = null;
        IBindCtx? bindCtx = null;

        try
        {
            if (GetRunningObjectTable(0, out rot) != 0 || rot == null)
                return null;

            rot.EnumRunning(out enumMoniker);
            if (enumMoniker == null || CreateBindCtx(0, out bindCtx) != 0 || bindCtx == null)
                return null;

            var monikers = new IMoniker[1];
            while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0)
            {
                monikers[0].GetDisplayName(bindCtx, null, out string displayName);
                if (displayName != null && displayName.IndexOf(progId, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    rot.GetObject(monikers[0], out object obj);
                    return obj;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (enumMoniker != null) Marshal.ReleaseComObject(enumMoniker);
            if (rot != null) Marshal.ReleaseComObject(rot);
            if (bindCtx != null) Marshal.ReleaseComObject(bindCtx);
        }
    }
}
