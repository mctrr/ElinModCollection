using System;
using HarmonyLib;

namespace ACS.Patches;

/// <summary>
/// 皮肤热加载：完全复用原版的两个轮子 ——
///   ① 触发时机 = <c>Core.OnApplicationFocus(true)</c>（切回游戏窗口时，原版自己也在这一刻刷贴图）；
///   ② 脏检测 = <c>SpriteData.Validate()</c>（自带 png / ini / pref 的 mtime 比较，脏了调 <c>Load()</c>）。
/// BCS 的 <see cref="SpriteDataLoadSpritesPatch"/> 挂在原版 <c>LoadSprites</c> 上，所以 <c>Load()</c>
/// 会自己走密度注入 / 分片重建，这里不需要手工作废贴图。
///
/// 只在切窗口时刷：没有 FileSystemWatcher、没有防抖、没有后台线程，空闲零开销。
/// 代价是游戏内改文件要切出再切回才生效 —— 和原版自定义贴图的行为一致。
///
/// <b>边界</b>：Validate 的路径来自 <c>dictSkins</c>，新增 / 删除 / 改名要敲一次 <c>ACS.ReloadAcs</c>。
/// </summary>
[HarmonyPatch(typeof(Core), nameof(Core.OnApplicationFocus))]
internal static class SkinHotReload
{
    /// <summary>总开关，默认关（设置项 / <c>ACS.HotReload</c> 命令驱动）。</summary>
    internal static bool Enabled;

    private const string Usage = " Usage: ACS.HotReload on|off";

    private static int _scanCount;

    /// <summary>原版切回窗口时刷一次。postfix 必须带外层 try —— 无 activeZone 时全局对象本身会抛。</summary>
    [HarmonyPostfix]
    private static void OnApplicationFocusPostfix(bool focus)
    {
        if (!focus || !Enabled) {
            return;
        }

        Scan();
    }

    /// <summary>
    /// 扫一遍 <c>dictSkins</c>，让原版 <see cref="SpriteData.Validate"/> 按 mtime 决定要不要
    /// <c>Load()</c>。命令 / 手动入口也走这里。
    /// </summary>
    internal static void Scan()
    {
        try {
            var dict = SpriteReplacer.dictSkins;
            if (dict is null || dict.Count == 0) {
                return;
            }

            // pref 派生缓存必须在 Validate → Load → InjectDensity 之前清，
            // 否则 ResolveDensityPpu / ResolveClipPrefOffset 读到的还是旧值。
            SkinListPatch.ClearPrefCaches();

            // 之前加载失败过的允许重试；列表图标跟着重画。
            SpriteDataLoadSpritesPatch.ClearFailureCaches();
            SkinEditUiPatch.ClearThumbs();

            int reloaded = 0;
            foreach (var kv in dict)
            {
                var skin = kv.Value;
                if (skin is null) {
                    continue;
                }

                if (Validate(skin.data)) {
                    reloaded++;
                }

                var subs = skin.suffixes;
                if (subs is null) {
                    continue;
                }

                foreach (var sub in subs.Values) {
                    if (Validate(sub)) {
                        reloaded++;
                    }
                }
            }

            // 贴图重建后令在场 actor 重新问 GetSpriteData（单帧 clip / 静态战斗图尤其需要）。
            if (reloaded > 0) {
                SpriteDataInvalidation.InvalidateOnScreenActors();
            }

            _scanCount++;
            AcsMod.Log("[BCS] 热加载：切窗口扫描 " + _scanCount + " 次，本次重建 " + reloaded + " 张"
                + (reloaded > 0 ? "（角色下一帧生效）" : "（无变更）") + "。");
        }
        catch (Exception ex) {
            AcsMod.Warn("[BCS] 热加载扫描失败: " + ex.Message);
        }
    }

    /// <summary>交给原版按 mtime 决定是否 <c>Load()</c>；返回这次是否真的重建了。</summary>
    private static bool Validate(SpriteData? data)
    {
        if (data is null) {
            return false;
        }

        var oldSprites = data.sprites;
        var oldTex = data.tex;
        data.Validate();
        return !ReferenceEquals(oldSprites, data.sprites) || !ReferenceEquals(oldTex, data.tex);
    }

    internal static string Status()
    {
        return "热加载 = " + (Enabled ? "ON" : "OFF")
            + "（切窗口扫描；已扫描 " + _scanCount + " 次）"
            + (Enabled ? string.Empty : Usage);
    }
}
