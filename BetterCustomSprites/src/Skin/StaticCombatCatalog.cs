using System;
using System.Collections.Generic;
using System.IO;
using ACS.API;

namespace ACS.Skin;

/// <summary>
/// <c>bcs_static_map.ini</c> 的目录：把「base 皮肤 id → 外来静态战斗图皮肤 id」的映射读进来，
/// 补写进 <c>dictSkins</c> 的 <c>_bcs_combat</c> 槽。
///
/// <b>为什么单独一个文件</b>：这段是磁盘编目（枚举包目录、读 ini、按 mtime 判重读），
/// 与「挑哪张片播」是两个职责。原先塞在 <c>FrameChoice</c> 尾部，导致选片模块里混着
/// <c>File.ReadAllLines</c> / <c>Path.GetFullPath</c>，成了分层污染最明显的一处。
/// 行为逐行沿用原实现，只是换了个家。
/// </summary>
internal static class StaticCombatCatalog
{
    private const string StaticMapFileName = "bcs_static_map.ini";
    private const string StaticMapSection = "combat";

    /// <summary>
    /// <b>唯一一张</b>映射表：base skin id → 外来静态战斗皮肤 id。
    /// 以前「建映射」（StaticCombatMap）与「应用映射」（StaticCombatMapApply）是两个类、
    /// 两张表、两个 Invalidate —— 没有第二种实现，就不该单开一层，现在并回这里。
    /// </summary>
    private static readonly Dictionary<string, string> StaticCombatByBase =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已读入的 ini 路径 → 上次读到的写入时间（判要不要重读）。</summary>
    private static readonly Dictionary<string, DateTime> StaticCombatFiles =
        new(StringComparer.OrdinalIgnoreCase);

    private static bool _staticCombatHadFile;

    /// <summary>
    /// 同一个 source 查不到时<b>只报一次</b>。<c>ListSkins()</c> 在读档 / 切区域 / 每次打开
    /// 换肤界面都会重跑，一次坏映射原本会刷几十行同样的告警。
    /// </summary>
    private static readonly Dictionary<string, string> StaticCombatWarned = new(StringComparer.Ordinal);

    /// <summary>素材换了 / <c>ACS.ReloadAcs</c> 后重置：让 bad 映射能重新报一次、ini 重新读。</summary>
    internal static void InvalidateStaticCombatMap()
    {
        StaticCombatFiles.Clear();
        _staticCombatHadFile = false;
        StaticCombatWarned.Clear();
    }

    /// <summary>
    /// 把 <c>[combat]</c> 映射写进 <paramref name="dictSkins"/> 的 <c>_bcs_combat</c> 槽。
    /// 原生 <c>{base}_bcs_combat</c> 永远优先，映射只补缺。
    /// </summary>
    /// <returns>新注入的 (baseId, combatData) 对，供 ListSkins 广播给已加载的 NPC 运行时实例。</returns>
    internal static List<(string BaseId, SpriteData Data)> ApplyStaticCombatMap(
        Dictionary<string, SpriteReplacer> dictSkins)
    {
        var applied = new List<(string BaseId, SpriteData Data)>();
        if (dictSkins is null) {
            return applied;
        }

        RefreshStaticCombatMap(CollectStaticSkinDirs(dictSkins));
        if (StaticCombatByBase.Count == 0) {
            return applied;
        }

        // 原版 ListSkins 用文件名直接当 key，素材里 NJYM_objC_819_2 .png 这种带空格的
        // 名字会让 dictSkins 的 key 和 ini 里干净的 id 对不上。建一份归一索引兜底，
        // 只在 ListSkins（读档 / 打开换肤界面）时跑一次，不进渲染热路径。
        var byNormalizedId = new Dictionary<string, SpriteReplacer>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in dictSkins) {
            if (kv.Value is null) {
                continue;
            }

            string key = SkinIndex.NormalizeId(kv.Key);
            if (!key.IsEmpty() && !byNormalizedId.ContainsKey(key)) {
                byNormalizedId[key] = kv.Value;
            }
        }

        SpriteReplacer? FindSkin(string id)
            => dictSkins.TryGetValue(id, out var exact) ? exact
               : (byNormalizedId.TryGetValue(SkinIndex.NormalizeId(id), out var normalized) ? normalized : null);

        foreach (var pair in StaticCombatByBase) {
            string baseId = pair.Key;
            string sourceId = pair.Value;
            if (baseId.IsEmpty() || sourceId.IsEmpty()) {
                continue;
            }

            try {
                var existingBase = FindSkin(baseId);
                if (existingBase is not null && HasStaticCombat(existingBase)) {
                    continue;
                }

                var sourceSkin = FindSkin(sourceId);
                if (sourceSkin is null) {
                    WarnStaticCombatSourceMissingOnce(sourceId, baseId);
                    continue;
                }

                SpriteData? combatData = GetBaseSpriteData(sourceSkin);
                if (combatData is null || combatData.path.IsEmpty()) {
                    AcsMod.Warn($"static combat map source '{sourceId}' has no sprite data for base '{baseId}'");
                    continue;
                }

                var baseSkin = FindSkin(baseId);
                if (baseSkin is null) {
                    baseSkin = new SpriteReplacer {
                        data = combatData,
                    };
                    baseSkin.suffixes[AcsSuffixes.BaseKey] = combatData;
                    baseSkin.suffixes[AcsSuffixes.StaticCombat] = combatData;
                    dictSkins[baseId] = baseSkin;
                    applied.Add((baseId, combatData));
                    AcsMod.Log($"skin '{baseId}' created from map source '{sourceId}' with static combat");
                    continue;
                }

                if (baseSkin.suffixes is null || HasStaticCombat(baseSkin)) {
                    continue;
                }

                baseSkin.suffixes[AcsSuffixes.StaticCombat] = combatData;
                applied.Add((baseId, combatData));
                AcsMod.Log($"skin '{baseId}' static combat from map source '{sourceId}'");
            }
            catch (Exception ex) {
                AcsMod.Warn($"static combat map apply '{baseId}'<-'{sourceId}': {ex.Message}");
            }
        }

        return applied;
    }

    /// <summary>
    /// ini 变了才重读。<paramref name="extraSkinDirs"/> = 当前皮肤表里出现过的目录
    /// （Package 的 <c>Skin\</c> 等），用来兜住不在 Custom / 包根下的皮肤。
    /// </summary>
    private static void RefreshStaticCombatMap(IEnumerable<string>? extraSkinDirs)
    {
        try {
            var paths = CollectStaticMapPaths(extraSkinDirs);
            if (paths.Count == 0) {
                if (StaticCombatByBase.Count > 0 || _staticCombatHadFile) {
                    StaticCombatByBase.Clear();
                    StaticCombatFiles.Clear();
                    _staticCombatHadFile = false;
                    AcsMod.Log($"static combat map cleared (no {StaticMapFileName})");
                }

                return;
            }

            if (!StaticCombatNeedsReload(paths)) {
                return;
            }

            StaticCombatByBase.Clear();
            StaticCombatFiles.Clear();
            int totalRows = 0;
            int skippedDup = 0;

            foreach (var path in paths) {
                var writeUtc = File.GetLastWriteTimeUtc(path);
                skippedDup += ParseStaticCombatFile(path, ref totalRows);
                StaticCombatFiles[path] = writeUtc;
            }

            _staticCombatHadFile = true;
            AcsMod.Log($"static combat map loaded: {totalRows} combat entrie(s) from {paths.Count} file(s)"
                + (skippedDup > 0 ? $", {skippedDup} duplicate(s) skipped" : string.Empty));
        }
        catch (Exception ex) {
            AcsMod.Warn($"static combat map refresh: {ex.Message}");
        }
    }

    private static bool StaticCombatNeedsReload(List<string> paths)
    {
        if (StaticCombatFiles.Count != paths.Count) {
            return true;
        }

        foreach (var path in paths) {
            if (!StaticCombatFiles.TryGetValue(path, out var prevUtc)) {
                return true;
            }

            if (File.GetLastWriteTimeUtc(path) != prevUtc) {
                return true;
            }
        }

        return false;
    }

    private static List<string> CollectStaticMapPaths(IEnumerable<string>? extraSkinDirs)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddDir(string? dir)
        {
            if (dir.IsEmpty()) {
                return;
            }

            string full;
            try {
                full = Path.GetFullPath(Path.Combine(dir, StaticMapFileName));
            }
            catch (Exception) {
                return;
            }

            if (!seen.Add(full)) {
                return;
            }

            if (File.Exists(full)) {
                paths.Add(full);
            }
        }

        // 1) Custom/Skin 先加载：同名 base 首个写入者胜，所以 Custom 排在包前面。
        try {
            string custom = CorePath.custom;
            if (!custom.IsEmpty()) {
                TryAddDir(Path.Combine(custom, "Skin"));
            }
        }
        catch (Exception) {
            // ignore
        }

        // 2) 已激活包的 Skin 目录（只有 ini 的兼容包在 dictSkins 里没有 png）。
        try {
            var mods = ModManager.Instance;
            var packages = mods?.packages;
            if (packages is not null) {
                foreach (var pkg in packages) {
                    if (pkg is null || !pkg.activated || pkg.dirInfo is null) {
                        continue;
                    }

                    TryAddDir(Path.Combine(pkg.dirInfo.FullName, "Skin"));
                }
            }
        }
        catch (Exception) {
            // ModManager 未就绪
        }

        // 3) 从当前皮肤表推出来的目录。
        if (extraSkinDirs is not null) {
            foreach (var dir in extraSkinDirs) {
                TryAddDir(dir);
            }
        }

        return paths;
    }

    /// <returns>本文件里被跳过的重复 base 行数。</returns>
    private static int ParseStaticCombatFile(string path, ref int totalRows)
    {
        string? section = null;
        int skippedDup = 0;
        int fileRows = 0;

        foreach (var raw in File.ReadAllLines(path)) {
            string line = raw.Trim();
            if (line.Length == 0) {
                continue;
            }

            if (line[0] == ';' || line[0] == '#' || line.StartsWith("//", StringComparison.Ordinal)) {
                continue;
            }

            if (line[0] == '[' && line.EndsWith("]", StringComparison.Ordinal)) {
                section = line.Substring(1, line.Length - 2).Trim();
                continue;
            }

            // v1 只吃 [combat]；snow/wet 等留给以后。
            if (!string.Equals(section, StaticMapSection, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0) {
                continue;
            }

            string baseId = NormalizeStaticMapId(line.Substring(0, eq));
            string sourceId = NormalizeStaticMapId(line.Substring(eq + 1));
            if (baseId.IsEmpty() || sourceId.IsEmpty()) {
                continue;
            }

            if (string.Equals(baseId, sourceId, StringComparison.OrdinalIgnoreCase)) {
                AcsMod.Warn($"static combat map skip self-map '{baseId}' in {path}");
                continue;
            }

            if (StaticCombatByBase.ContainsKey(baseId)) {
                skippedDup++;
                AcsMod.Warn($"static combat map duplicate base '{baseId}' -> keep '{StaticCombatByBase[baseId]}', skip '{sourceId}' ({path})");
                continue;
            }

            StaticCombatByBase[baseId] = sourceId;
            fileRows++;
            totalRows++;
        }

        if (fileRows > 0) {
            AcsMod.Log($"static combat map: {fileRows} from {path}");
        }

        return skippedDup;
    }

    /// <summary>
    /// ini 里手写的皮肤名：去引号/空白，再走 <see cref="SkinIndex.NormalizeId"/> 的<b>同一套</b>
    /// 归一（去目录 / 扩展名 / <c>#N</c> / <c>_acs_*</c> / <c>_bcs_combat</c>）。
    /// 以前这里另有一份弱化版归一（只去目录和扩展名），是 F6 的第二份实现。
    /// </summary>
    private static string NormalizeStaticMapId(string id)
    {
        if (id.IsEmpty()) {
            return string.Empty;
        }

        return SkinIndex.NormalizeId(id.Trim().Trim('"'));
    }

    /// <summary>从当前皮肤表推出所有皮肤 png 所在目录（去重）。</summary>
    private static List<string> CollectStaticSkinDirs(Dictionary<string, SpriteReplacer> dictSkins)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in dictSkins) {
            var skin = kv.Value;
            SpriteData? baseData = SkinIndex.BaseSheet(skin);
            string? path = baseData?.path ?? skin?.data?.path;
            if (path.IsEmpty()) {
                continue;
            }

            try {
                string? dir = Path.GetDirectoryName(path);
                if (dir.IsEmpty()) {
                    continue;
                }

                string full = Path.GetFullPath(dir);
                if (seen.Add(full)) {
                    dirs.Add(full);
                }
            }
            catch (Exception) {
                // 坏路径跳过
            }
        }

        return dirs;
    }

    private static bool HasStaticCombat(SpriteReplacer? skin)
    {
        if (skin?.suffixes is null) {
            return false;
        }

        return skin.suffixes.TryGetValue(AcsSuffixes.StaticCombat, out var data)
            && data is not null
            && !data.path.IsEmpty();
    }

    private static SpriteData? GetBaseSpriteData(SpriteReplacer skin)
    {
        if (skin.suffixes is not null
            && skin.suffixes.TryGetValue(AcsSuffixes.BaseKey, out var baseData)
            && baseData is not null
            && !baseData.path.IsEmpty()) {
            return baseData;
        }

        if (skin.data is not null && !skin.data.path.IsEmpty()) {
            return skin.data;
        }

        return null;
    }

    private static void WarnStaticCombatSourceMissingOnce(string sourceId, string firstBaseId)
    {
        if (StaticCombatWarned.ContainsKey(sourceId)) {
            return;
        }

        StaticCombatWarned[sourceId] = firstBaseId;
        AcsMod.Warn(
            $"static combat map source '{sourceId}' not found (first base '{firstBaseId}')"
            + " — 源皮肤名与 bcs_static_map.ini 不一致；请核对名字（含多余空格）"
            + " 或把该行从 ini 里去掉");
    }
}
