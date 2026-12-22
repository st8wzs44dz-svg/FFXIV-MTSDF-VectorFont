using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace DailyRoutines.ModulesLocal;

internal sealed record SystemFontEntry(string DisplayName, string FilePath);

internal static class SystemFontScanner
{
    public static List<SystemFontEntry> ScanInstalledFonts()
    {
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string sysFonts  = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        string userFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");

        ReadRegistryKey(Registry.CurrentUser,  @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts", userFonts, byPath);
        ReadRegistryKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts", sysFonts,  byPath);

        // Also sweep directories directly for any fonts not registered in registry
        foreach (var dir in new[] { userFonts, sysFonts })
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is not (".ttf" or ".otf" or ".ttc")) continue;
                        if (!byPath.ContainsKey(f))
                            byPath[f] = Path.GetFileNameWithoutExtension(f);
                    }
                    catch { }
                }
            }
            catch { }
        }

        return byPath
            .Select(kv => new SystemFontEntry(CleanDisplayName(kv.Value, kv.Key), kv.Key))
            .OrderBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void ReadRegistryKey(RegistryKey root, string subKeyPath, string defaultDir, Dictionary<string, string> byPath)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath);
            if (key == null) return;
            foreach (var name in key.GetValueNames())
            {
                try
                {
                    if (key.GetValue(name) is not string rawVal || string.IsNullOrWhiteSpace(rawVal)) continue;
                    string val = rawVal.Trim().Trim('"');
                    if (val.Length == 0 || val.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                    string fullPath = Path.IsPathRooted(val) ? val : Path.Combine(defaultDir, val);
                    string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                    if (ext is not (".ttf" or ".otf" or ".ttc")) continue;
                    if (!File.Exists(fullPath)) continue;
                    if (!byPath.ContainsKey(fullPath))
                        byPath[fullPath] = name;
                }
                catch { }
            }
        }
        catch { }
    }

    private static string CleanDisplayName(string rawName, string filePath)
    {
        string s = rawName
            .Replace(" (TrueType)", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" (OpenType)", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        string fname = Path.GetFileName(filePath);
        return string.IsNullOrWhiteSpace(s) ? fname : $"{s}  [{fname}]";
    }
}
