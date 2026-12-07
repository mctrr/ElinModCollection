using System;
using System.Collections.Generic;
using System.IO;
using ACS.API;
using ACS.Frame;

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

    /// <summary>
    /// v2 条件映射：角色行 id（如 objC_818）→ 来源指针（mod id + 文件夹 + 图 id）。
    /// 与 v1 的区别：v1 的 key 是皮肤 id、无条件写进 dictSkins；v2 的 key 是<b>角色 id</b>，
    /// 只在渲染时确认「当前生效的底图确实来自该 mod 包」才切战斗图 ——
    /// 否则一个 mod 的 Texture Replace 被加载更晚的美化覆盖后，战斗会突然变回另一套画风。
    /// </summary>
    private static readonly Dictionary<string, CombatPointer> ConditionalByChara =
        new(StringComparer.OrdinalIgnoreCase);

    internal readonly struct CombatPointer
    {
        public readonly string ModId;
        public readonly string Folder;
        public readonly string ImageId;
        public CombatPointer(string modId, string folder, string imageId)
        {
            ModId = modId;
            Folder = folder;
            ImageId = imageId;
        }
    }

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
        ConditionalByChara.Clear();
        ResolvedCache.Clear();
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
                if (StaticCombatByBase.Count > 0 || ConditionalByChara.Count > 0 || _staticCombatHadFile) {
                    StaticCombatByBase.Clear();
                    ConditionalByChara.Clear();
                    ResolvedCache.Clear();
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
            ConditionalByChara.Clear();
            ResolvedCache.Clear();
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
                    // v2 指针语法的 ini 放包根（它不是皮肤图，不属于 Skin 目录）。
                    TryAddDir(pkg.dirInfo.FullName);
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

            string left = line.Substring(0, eq).Trim();
            string right = line.Substring(eq + 1).Trim();

            // v2 条件指针：角色id = [mod id/文件夹] 图id
            // 左边是「角色行 id」（objC_818），不是皮肤 id；只有渲染时确认生效底图
            // 来自该 mod 包才切战斗图。旧格式（无 []）继续当作 v1 皮肤映射。
            if (TryParseCombatPointer(left, right, path, ref totalRows)) {
                continue;
            }

            string baseId = NormalizeStaticMapId(left);
            string sourceId = NormalizeStaticMapId(right);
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
    /// 解析 v2 条件指针行：<c>角色id = [mod id/文件夹] 图id</c>。
    /// mod id 来自包 package.xml 的 &lt;id&gt;，与工坊数字无关；文件夹名在 mod 包根下找
    /// （如 <c>[NJYM_ServantsofGods_Replace/Armed Option] objC_818</c>）。
    /// </summary>
    private static bool TryParseCombatPointer(string left, string right, string path, ref int totalRows)
    {
        if (right.Length == 0 || right[0] != '[') {
            return false;
        }

        int close = right.IndexOf(']');
        if (close < 0) {
            return false;
        }

        string charaId = left.Trim().Trim('"');
        string inside = right.Substring(1, close - 1).Trim();
        string imageId = right.Substring(close + 1).Trim().Trim('"');
        if (charaId.IsEmpty() || inside.IsEmpty() || imageId.IsEmpty()) {
            return false;
        }

        int slash = inside.IndexOf('/');
        string modId = slash > 0 ? inside.Substring(0, slash).Trim() : inside;
        string folder = slash > 0 ? inside.Substring(slash + 1).Trim() : string.Empty;
        if (modId.IsEmpty() || folder.IsEmpty()) {
            AcsMod.Warn($"static combat pointer '{charaId}' needs [modId/folder] in {path}");
            return true; // 形态是 v2，即便写错也不退回 v1 解析
        }

        // 用角色行 id 原样做 key（不剥 _acs_/_bcs_combat —— objC_818 本身就干净）。
        if (ConditionalByChara.ContainsKey(charaId)) {
            AcsMod.Warn($"static combat pointer duplicate chara '{charaId}' in {path}");
            return true;
        }

        ConditionalByChara[charaId] = new CombatPointer(modId, folder, imageId);
        totalRows++;
        return true;
    }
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

    // ---- v2 条件战斗图（按角色行 id + 生效底图来源）----

    private sealed class ResolvedPointer
    {
        public string ModRoot = string.Empty;
        public SpriteData? Data;
        public DateTime DataMtime;
    }

    private static readonly Dictionary<string, ResolvedPointer> ResolvedCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 渲染热路径：这个角色此刻有没有符合条件指针战斗图。
    ///
    /// 两个条件缺一不可：
    ///   ① 角色行 id（sourceCard.idSprite）命中 ini 左边；
    ///   ② 当前<b>真正生效</b>的 Texture Replace 底图（texMap[objC].dictReplace[818].file）
    ///      落在指针声明的 mod 包目录内 —— 若被加载更晚的美化覆盖，底图来自别的包，
    ///      战斗就不再切这张图，避免画风突变。
    /// </summary>
    internal static bool TryGetConditionalCombat(Chara? owner, out SpriteData? data)
    {
        data = null;
        if (owner is null || ConditionalByChara.Count == 0) {
            return false;
        }

        try {
            // 只在战斗视觉态切；否则平时站立也会顶着战斗差分。
            if (!PlayState.IsCombatVisual(owner)) {
                return false;
            }

            string rowRaw = owner.sourceCard?.idSprite ?? string.Empty;
            if (rowRaw.IsEmpty()) {
                return false;
            }

            string rowId = SkinIndex.NormalizeId(rowRaw);
            if (!ConditionalByChara.TryGetValue(rowId, out var pointer)) {
                return false;
            }

            // ② 生效底图来源判定。
            if (!ActiveReplaceIsFromMod(rowId, pointer.ModId, out string modRoot)) {
                return false;
            }

            // 图路径 = <mod 包根>/<文件夹>/<图id>.png（无扩展名存进 SpriteData.path）。
            string png = Path.Combine(modRoot, pointer.Folder, pointer.ImageId + ".png");
            if (!File.Exists(png)) {
                return false;
            }

            var mtime = File.GetLastWriteTimeUtc(png);
            if (!ResolvedCache.TryGetValue(rowId, out var resolved)) {
                resolved = new ResolvedPointer();
                ResolvedCache[rowId] = resolved;
            }

            if (resolved.Data is null || resolved.DataMtime != mtime
                || !string.Equals(resolved.Data.path, Path.ChangeExtension(png, null), StringComparison.OrdinalIgnoreCase)) {
                var fresh = new SpriteData { path = Path.ChangeExtension(png, null) };
                fresh.Init();
                resolved.Data = fresh;
                resolved.DataMtime = mtime;
                resolved.ModRoot = modRoot;
            }

            data = resolved.Data;
            return true;
        }
        catch (Exception ex) {
            AcsMod.WarnThrottled("[BCS] conditional combat", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 当前生效的 Texture Replace 底图是否来自 <paramref name="modId"/> 的包。
    /// objC_818 → key=objC / index=818（原版 TryAddReplace 按 '_' 拆两段）。
    /// 用包 id 而不是工坊数字：<c>pkg.id</c> 对应 package.xml 的 &lt;id&gt;，稳定可搬。
    /// </summary>
    private static bool ActiveReplaceIsFromMod(string rowId, string modId, out string modRoot)
    {
        modRoot = string.Empty;
        try {
            var mods = ModManager.Instance;
            var packages = mods?.packages;
            if (packages is null) {
                return false;
            }

            string? root = null;
            foreach (var pkg in packages) {
                if (pkg is null || !pkg.activated || pkg.dirInfo is null) {
                    continue;
                }

                if (string.Equals(pkg.id, modId, StringComparison.OrdinalIgnoreCase)) {
                    root = Path.GetFullPath(pkg.dirInfo.FullName);
                    break;
                }
            }

            if (root.IsEmpty()) {
                return false;
            }

            // 生效底图：rowId 拆 key/index，查 texMap[key].dictReplace[index].file。
            int under = rowId.IndexOf('_');
            if (under <= 0) {
                return false;
            }

            string key = rowId.Substring(0, under);
            if (!int.TryParse(rowId.Substring(under + 1), out int index)) {
                return false;
            }

            var textures = EClass.core.textures;
            var texMap = textures?.texMap;
            if (texMap is null || !texMap.TryGetValue(key, out var td) || td is null) {
                return false;
            }

            var replace = td.dictReplace.TryGetValue(index);
            string? activePath = replace?.file?.FullName;
            if (activePath.IsEmpty()) {
                return false;
            }

            string full = Path.GetFullPath(activePath!);
            modRoot = root!;
            return full.StartsWith(root!, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) {
            return false;
        }
    }
}
