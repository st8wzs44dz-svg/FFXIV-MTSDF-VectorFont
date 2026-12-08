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

    /// <summary>Resolve the active XIVLauncher/XIVLauncherCN pluginConfigs root dynamically (supports CN, Global, and custom roamingPath).</summary>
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
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] Penumbra.GetModDirectory IPC fallback: {ex.Message}");
        }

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
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] Read penumbra.json failed: {ex.Message}");
        }
        return null;
    }

    public static (Guid Id, string Name)? GetCollectionByType(byte collectionType)
    {
        try
        {
            var getCol = DService.Instance().PI.GetIpcSubscriber<byte, (Guid, string)?>("Penumbra.GetCollection");
            var col = getCol.InvokeFunc(collectionType);
            if (col.HasValue && col.Value.Item1 != Guid.Empty) return col.Value;
        }
        catch { }
        return null;
    }

    public static (Guid Id, string Name)? GetTargetCollection()
    {
        return GetCollectionByType(COLLECTION_INTERFACE)
            ?? GetCollectionByType(COLLECTION_CURRENT)
            ?? GetCollectionByType(COLLECTION_DEFAULT);
    }

    public static string GetPenumbraStatusSummary()
    {
        if (!IsPenumbraAvailable()) return "Penumbra 未启用或未响应 IPC";
        var iface = GetCollectionByType(COLLECTION_INTERFACE);
        var def   = GetCollectionByType(COLLECTION_DEFAULT);
        string iStr = iface.HasValue ? iface.Value.Name : "未设置";
        string dStr = def.HasValue   ? def.Value.Name   : "空 (None)";
        return $"Penumbra 已连接 · Interface=[{iStr}] · Default=[{dStr}]";
    }

    /// <summary>
    /// Register / reload our generated mod in Penumbra and auto-enable it with highest priority
    /// in BOTH Interface (fonts) AND Default (boot-time .shcd shaders, when Default is non-empty!).
    /// </summary>
    public static (bool Ok, string Message) RegisterAndEnableMod(string modFolderName, bool includeShcd = true, int desiredPriority = 50)
    {
        try
        {
            var pi = DService.Instance().PI;

            var addMod    = pi.GetIpcSubscriber<string, int>("Penumbra.AddMod.V5");
            var reloadMod = pi.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5");
            int ecAdd = addMod.InvokeFunc(modFolderName);
            int ecRel = reloadMod.InvokeFunc(modFolderName, string.Empty);

            var ifaceCol = GetTargetCollection();
            if (ifaceCol == null)
            {
                DLog.Warning($"[MtsdfVectorFont] Penumbra AddMod={ecAdd} Reload={ecRel}, no active Interface/Current/Default collection found.");
                return (true, $"已注册 Mod ({modFolderName})，但未检测到活动合集，请在 Penumbra 中手动启用。");
            }

            var setMod  = pi.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5");
            var setPrio = pi.GetIpcSubscriber<Guid, string, string, int, int>("Penumbra.TrySetModPriority.V5");

            int ecEnable = setMod.InvokeFunc(ifaceCol.Value.Id, modFolderName, string.Empty, true);
            int ecPrio   = setPrio.InvokeFunc(ifaceCol.Value.Id, modFolderName, string.Empty, desiredPriority);
            var enabledCols = new List<string> { $"{ifaceCol.Value.Name}(Interface)" };

            // Also auto-enable in Default collection if non-empty & distinct, so boot-time .shcd shaders load even on Login Screen!
            int ecDefEnable = -1, ecDefPrio = -1;
            var defCol = GetCollectionByType(COLLECTION_DEFAULT);
            if (includeShcd && defCol.HasValue && defCol.Value.Id != ifaceCol.Value.Id)
            {
                ecDefEnable = setMod.InvokeFunc(defCol.Value.Id, modFolderName, string.Empty, true);
                ecDefPrio   = setPrio.InvokeFunc(defCol.Value.Id, modFolderName, string.Empty, desiredPriority);
                if (ecDefEnable is 0 or 1)
                    enabledCols.Add($"{defCol.Value.Name}(Default)");
            }

            DService.Instance().Log.Information($"[MtsdfVectorFont] Penumbra IPC: add={ecAdd} reload={ecRel} iface({ifaceCol.Value.Name})=[en={ecEnable},prio={ecPrio}] def({defCol?.Name ?? "None"})=[en={ecDefEnable},prio={ecDefPrio}]");

            if (ecEnable is not (0 or 1))
                return (false, $"Penumbra 启用失败 (ec={ecEnable})，请在 Penumbra 手动刷新并启用 {modFolderName}。");

            string extra = (!defCol.HasValue)
                ? "（检测到 Penumbra Default 合集为空，进游戏后将由本模块实时 DX11 着色器自动接管渲染）"
                : "";
            return (true, $"已自动部署并启用至 Penumbra [{string.Join(" + ", enabledCols)}]（优先级 {desiredPriority}），重启游戏即生效！{extra}");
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
