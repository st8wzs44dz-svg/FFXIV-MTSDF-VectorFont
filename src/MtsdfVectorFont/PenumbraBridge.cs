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
            string pcfg = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "pluginConfigs", "Penumbra", "config", "penumbra.json");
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

    /// <summary>Register / reload our generated mod in Penumbra and auto-enable it with highest priority in Interface collection.</summary>
    public static (bool Ok, string Message) RegisterAndEnableMod(string modFolderName, int desiredPriority = 50)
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
                return (true, $"已注册 Mod ({modFolderName})，但未检测到活动合集，请在 Penumbra 中手动启用。");

            var setMod  = pi.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5");
            var setPrio = pi.GetIpcSubscriber<Guid, string, string, int, int>("Penumbra.TrySetModPriority.V5");

            int ecEnable = setMod.InvokeFunc(target.Value.Id, modFolderName, string.Empty, true);
            int ecPrio   = setPrio.InvokeFunc(target.Value.Id, modFolderName, string.Empty, desiredPriority);

            DLog.Debug($"[MtsdfVectorFont] Penumbra IPC: add={ecAdd} reload={ecRel} enable={ecEnable} prio={ecPrio} col={target.Value.Name}");
            return (true, $"已自动部署并启用至 Penumbra [{target.Value.Name}] 合集（优先级 {desiredPriority}），重启游戏即生效！");
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] Penumbra IPC failed: {ex}");
            return (false, $"Penumbra IPC 调用失败（文件已生成，可手动在 Penumbra 刷新启用）: {ex.Message}");
        }
    }

    /// <summary>Scan Penumbra ModDirectory for other mods that modify common/font/chnaxis_*.fdt or axis_*.fdt.</summary>
    public static List<FontConflictInfo> ScanFontConflicts(string selfModFolder)
    {
        var result = new List<FontConflictInfo>();
        try
        {
            string? modRoot = GetModDirectory();
            var target = GetTargetCollection();
            if (string.IsNullOrWhiteSpace(modRoot) || target == null) return result;

            string colFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "pluginConfigs", "Penumbra", "collections", $"{target.Value.Id}.json");
            if (!File.Exists(colFile)) return result;

            using var colDoc = JsonDocument.Parse(File.ReadAllText(colFile));
            if (!colDoc.RootElement.TryGetProperty("Settings", out var settings)) return result;

            foreach (var prop in settings.EnumerateObject())
            {
                string dirName = prop.Name;
                if (dirName.Equals(selfModFolder, StringComparison.OrdinalIgnoreCase)) continue;
                if (!prop.Value.TryGetProperty("Enabled", out var en) || !en.GetBoolean()) continue;
                int prio = prop.Value.TryGetProperty("Priority", out var pr) ? pr.GetInt32() : 0;

                string metaPath = Path.Combine(modRoot, dirName, "meta.json");
                if (!File.Exists(metaPath)) continue;
                string metaTxt = File.ReadAllText(metaPath);
                if (metaTxt.Contains("chnaxis_", StringComparison.OrdinalIgnoreCase) ||
                    metaTxt.Contains("font_chn_", StringComparison.OrdinalIgnoreCase))
                {
                    string displayName = dirName;
                    try
                    {
                        using var md = JsonDocument.Parse(metaTxt);
                        if (md.RootElement.TryGetProperty("Name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString()))
                            displayName = nm.GetString()!;
                    }
                    catch { }
                    result.Add(new FontConflictInfo(dirName, displayName, prio));
                }
            }
        }
        catch { }
        return result;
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
        catch
        {
            return false;
        }
    }
}
