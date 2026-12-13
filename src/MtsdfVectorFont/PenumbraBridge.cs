using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OmenTools;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesLocal;

internal sealed record FontConflictInfo(string ModDir, string ModName, int Priority);

internal static class PenumbraBridge
{
    private const byte COLLECTION_DEFAULT   = 224;
    private const byte COLLECTION_INTERFACE = 225;
    private const byte COLLECTION_CURRENT   = 226;

    public static bool IsPenumbraAvailable()
    {
        try
        {
            var sub = DService.Instance().PI.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
            return sub.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    public static string? GetPluginConfigsDir()
    {
        try
        {
            var piDir = DService.Instance().PI.ConfigDirectory;
            if (piDir?.Parent != null && Directory.Exists(piDir.Parent.FullName))
                return piDir.Parent.FullName;
        }
        catch { }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var launcher in new[] { "XIVLauncherCN", "XIVLauncher" })
        {
            string p = Path.Combine(appData, launcher, "pluginConfigs");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }

    public static string? GetModDirectory()
    {
        try
        {
            var sub = DService.Instance().PI.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
            string dir = sub.InvokeFunc();
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                return dir;
        }
        catch { }

        // Fallback: read Penumbra config JSON directly
        try
        {
            string? cfgRoot = GetPluginConfigsDir();
            if (cfgRoot != null)
            {
                string pcfg = Path.Combine(cfgRoot, "Penumbra", "config", "penumbra.json");
                if (File.Exists(pcfg))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(pcfg));
                    if (doc.RootElement.TryGetProperty("ModDirectory", out var md))
                    {
                        string? dir = md.GetString();
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                            return dir;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    public static (Guid Id, string Name)? GetTargetCollection()
    {
        try
        {
            var getCol = DService.Instance().PI.GetIpcSubscriber<byte, (Guid, string)?>("Penumbra.GetCollection");
            var iface = getCol.InvokeFunc(COLLECTION_INTERFACE);
            if (iface.HasValue && iface.Value.Item1 != Guid.Empty) return iface.Value;
            var cur = getCol.InvokeFunc(COLLECTION_CURRENT);
            if (cur.HasValue && cur.Value.Item1 != Guid.Empty) return cur.Value;
            var def = getCol.InvokeFunc(COLLECTION_DEFAULT);
            if (def.HasValue && def.Value.Item1 != Guid.Empty) return def.Value;
        }
        catch { }
        return null;
    }

    public static (Guid Id, string Name)? GetShaderCollection()
    {
        try
        {
            var getCol = DService.Instance().PI.GetIpcSubscriber<byte, (Guid, string)?>("Penumbra.GetCollection");
            var def = getCol.InvokeFunc(COLLECTION_DEFAULT);
            if (def.HasValue && def.Value.Item1 != Guid.Empty) return def.Value;
            var cur = getCol.InvokeFunc(COLLECTION_CURRENT);
            if (cur.HasValue && cur.Value.Item1 != Guid.Empty) return cur.Value;
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] GetShaderCollection failed: {ex.Message}");
        }
        return null;
    }

    /// <summary>Register / reload our generated mod in Penumbra and auto-enable it with highest priority in Interface (+ Default when shader syncing).</summary>
    public static (bool Ok, string Message) RegisterAndEnableMod(string modFolderName, int desiredPriority = 50, bool syncDefaultCollection = false)
    {
        try
        {
            var pi = DService.Instance().PI;

            // 1. AddMod or ReloadMod
            var addMod    = pi.GetIpcSubscriber<string, int>("Penumbra.AddMod.V5");
            var reloadMod = pi.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5");
            int ecAdd = addMod.InvokeFunc(modFolderName);
            int ecRel = reloadMod.InvokeFunc(modFolderName, string.Empty);

            // 2. Enable in Interface (fallback Current/Default) collection and boost priority
            var target = GetTargetCollection();
            if (target == null)
                return (true, $"已注册 Mod ({modFolderName})，未检测到活动合集，请在 Penumbra 中手动启用。");

            var setMod  = pi.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5");
            var setPrio = pi.GetIpcSubscriber<Guid, string, string, int, int>("Penumbra.TrySetModPriority.V5");

            int ecEnable = setMod.InvokeFunc(target.Value.Id, modFolderName, string.Empty, true);
            int ecPrio   = setPrio.InvokeFunc(target.Value.Id, modFolderName, string.Empty, desiredPriority);

            string colLabel = $"[{target.Value.Name}]";
            if (syncDefaultCollection)
            {
                var shaderCol = GetShaderCollection();
                if (shaderCol.HasValue && shaderCol.Value.Id != target.Value.Id)
                {
                    setMod.InvokeFunc(shaderCol.Value.Id, modFolderName, string.Empty, true);
                    setPrio.InvokeFunc(shaderCol.Value.Id, modFolderName, string.Empty, desiredPriority);
                    colLabel += $" + [{shaderCol.Value.Name}]";
                }
            }

            DLog.Debug($"[MtsdfVectorFont] Penumbra IPC: add={ecAdd} reload={ecRel} enable={ecEnable} prio={ecPrio} col={colLabel}");
            return (true, $"已注册并启用至 Penumbra {colLabel}（优先级 {desiredPriority}）");
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] Penumbra IPC failed: {ex}");
            return (false, $"Penumbra IPC 调用失败（文件已生成，可手动在 Penumbra 刷新启用）: {ex.Message}");
        }
    }

    /// <summary>Scan Penumbra ModDirectory for other mods that modify font FDT/TEX paths.</summary>
    public static List<FontConflictInfo> ScanFontConflicts(
        string selfModFolder, string? allowedCombatModFolder = null, bool includeCombatPatterns = true)
    {
        var result = new List<FontConflictInfo>();
        try
        {
            string? modRoot = GetModDirectory();
            var target = GetTargetCollection();
            if (string.IsNullOrWhiteSpace(modRoot) || target == null) return result;

            string? cfgRoot = GetPluginConfigsDir();
            if (cfgRoot == null) return result;
            string colFile = Path.Combine(cfgRoot, "Penumbra", "collections", $"{target.Value.Id}.json");
            if (!File.Exists(colFile)) return result;

            using var colDoc = JsonDocument.Parse(File.ReadAllText(colFile));
            if (!colDoc.RootElement.TryGetProperty("Settings", out var settings)) return result;

            foreach (var prop in settings.EnumerateObject())
            {
                string dirName = prop.Name;
                if (dirName.Equals(selfModFolder, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(allowedCombatModFolder) &&
                    dirName.Equals(allowedCombatModFolder, StringComparison.OrdinalIgnoreCase)) continue;
                if (!prop.Value.TryGetProperty("Enabled", out var en) || !en.GetBoolean()) continue;
                int prio = prop.Value.TryGetProperty("Priority", out var pr) ? pr.GetInt32() : 0;

                string metaPath = Path.Combine(modRoot, dirName, "meta.json");
                if (!File.Exists(metaPath)) continue;

                string displayName = dirName;
                bool hasConflict = false;
                try
                {
                    using var md = JsonDocument.Parse(File.ReadAllText(metaPath));
                    if (md.RootElement.TryGetProperty("Name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString()))
                        displayName = nm.GetString()!;

                    if (md.RootElement.TryGetProperty("DefaultData", out var dd) &&
                        dd.TryGetProperty("Files", out var files) &&
                        files.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var f in files.EnumerateObject())
                        {
                            if (IsFontConflictPath(f.Name, includeCombatPatterns))
                            {
                                hasConflict = true;
                                break;
                            }
                        }
                    }
                    else
                    {
                        hasConflict = IsFontConflictPath(md.RootElement.GetRawText(), includeCombatPatterns);
                    }
                }
                catch
                {
                    hasConflict = IsFontConflictPath(File.ReadAllText(metaPath), includeCombatPatterns);
                }

                if (hasConflict)
                    result.Add(new FontConflictInfo(dirName, displayName, prio));
            }
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] ScanFontConflicts failed: {ex.Message}");
        }
        return result;
    }

    private static bool IsFontConflictPath(string s, bool includeCombatPatterns)
    {
        if (s.Contains("chnaxis_", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("font_chn_", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("font1.tex", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("miedingermid_", StringComparison.OrdinalIgnoreCase))
            return true;
        if (includeCombatPatterns && (
            s.Contains("jupiter_45", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("jupiter_16", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("font2.tex", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static bool DisableConflictingMods(IEnumerable<FontConflictInfo> conflicts)
    {
        try
        {
            var target = GetTargetCollection();
            if (target == null) return false;
            var setMod = DService.Instance().PI.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5");
            foreach (var c in conflicts)
                setMod.InvokeFunc(target.Value.Id, c.ModDir, string.Empty, false);
            return true;
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] DisableConflictingMods failed: {ex.Message}");
            return false;
        }
    }
}
