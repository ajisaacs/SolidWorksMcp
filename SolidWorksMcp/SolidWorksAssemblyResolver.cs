#nullable disable
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace SolidWorksMcp
{
    /// <summary>
    /// Loads the SolidWorks interop assemblies (SolidWorks.Interop.*) from the local
    /// SolidWorks installation's api\redist folder instead of the application folder.
    /// The project references them with Private=false so they are never copied to the
    /// build output, which keeps them out of release packages and means the app always
    /// uses the interop that matches the installed SolidWorks version.
    /// </summary>
    /// <remarks>
    /// <see cref="Register"/> must run before any code that touches a SolidWorks type is
    /// JIT-compiled, i.e. first thing in Main, with the rest of startup in a separate method.
    /// </remarks>
    public static class SolidWorksAssemblyResolver
    {
        private const string InteropPrefix = "SolidWorks.Interop.";
        private static readonly object Sync = new object();
        private static bool _registered;
        private static string _redistFolder;

        /// <summary>The api\redist folder in use, or null if SolidWorks could not be found.</summary>
        public static string RedistFolder => _redistFolder;

        public static void Register()
        {
            lock (Sync)
            {
                if (_registered)
                    return;

                _redistFolder = FindRedistFolder();
                AssemblyLoadContext.Default.Resolving += OnResolving;
                _registered = true;
            }
        }

        private static Assembly OnResolving(AssemblyLoadContext context, AssemblyName name)
        {
            if (_redistFolder == null || name.Name == null ||
                !name.Name.StartsWith(InteropPrefix, StringComparison.OrdinalIgnoreCase))
                return null;

            var path = Path.Combine(_redistFolder, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }

        private static string FindRedistFolder()
        {
            foreach (var installDir in CandidateInstallFolders())
            {
                if (string.IsNullOrWhiteSpace(installDir))
                    continue;

                try
                {
                    var redist = Path.Combine(Path.GetFullPath(installDir), "api", "redist");
                    if (File.Exists(Path.Combine(redist, "SolidWorks.Interop.sldworks.dll")))
                        return redist;
                }
                catch (Exception)
                {
                    // Malformed registry value: try the next candidate.
                }
            }

            return null;
        }

        /// <summary>
        /// Install folders in order of preference: the one COM will launch for
        /// "SldWorks.Application" (what the app actually connects to), then every
        /// version listed under HKLM\SOFTWARE\SolidWorks newest first, then the default path.
        /// </summary>
        private static IEnumerable<string> CandidateInstallFolders()
        {
            yield return FolderFromComRegistration();

            foreach (var folder in FoldersFromSetupKeys())
                yield return folder;

            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "SOLIDWORKS Corp", "SOLIDWORKS");
        }

        private static string FolderFromComRegistration()
        {
            try
            {
                using (var clsidKey = Registry.ClassesRoot.OpenSubKey(@"SldWorks.Application\CLSID"))
                {
                    var clsid = clsidKey?.GetValue(null) as string;
                    if (string.IsNullOrEmpty(clsid))
                        return null;

                    using (var serverKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\LocalServer32"))
                    {
                        var exe = (serverKey?.GetValue(null) as string)?.Trim();
                        if (string.IsNullOrEmpty(exe))
                            return null;

                        // LocalServer32 may be quoted and/or carry arguments, e.g. "C:\...\SLDWORKS.exe" /Automation
                        if (exe.StartsWith("\""))
                        {
                            var end = exe.IndexOf('"', 1);
                            exe = end > 1 ? exe.Substring(1, end - 1) : exe.Trim('"');
                        }
                        else
                        {
                            var exeEnd = exe.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                            if (exeEnd > 0)
                                exe = exe.Substring(0, exeEnd + 4);
                        }

                        return Path.GetDirectoryName(exe);
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static IEnumerable<string> FoldersFromSetupKeys()
        {
            var folders = new List<KeyValuePair<int, string>>();

            try
            {
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\SolidWorks"))
                {
                    if (root == null)
                        return Enumerable.Empty<string>();

                    foreach (var name in root.GetSubKeyNames())
                    {
                        // e.g. "SOLIDWORKS 2024"
                        if (!name.StartsWith("SOLIDWORKS ", StringComparison.OrdinalIgnoreCase) ||
                            !int.TryParse(name.Substring("SOLIDWORKS ".Length), out var year))
                            continue;

                        using (var setup = root.OpenSubKey(name + @"\Setup"))
                        {
                            if (setup?.GetValue("SolidWorks Folder") is string folder)
                                folders.Add(new KeyValuePair<int, string>(year, folder));
                        }
                    }
                }
            }
            catch (Exception)
            {
                return Enumerable.Empty<string>();
            }

            return folders.OrderByDescending(f => f.Key).Select(f => f.Value);
        }
    }
}
