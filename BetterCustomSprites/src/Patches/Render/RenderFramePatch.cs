using System;
using System.Collections.Generic;
using ACS.Frame;
using ACS.Skin;
using HarmonyLib;

namespace ACS.Patches;

/// <summary>
/// 23.359.0 起原版用 <c>Card.GetSpriteData</c> 统一回答「这张卡现在画哪份 SpriteData」：
/// <c>CardActor.OnRender</c> 自己负责比对引用、清零帧序号、调 ReloadSprite、推进多帧动画。
/// BCS 只改这个答案，不再接管帧推进、贴图应用与 _Rect 同步。
///
/// 作用域：只在 <c>CardActor.OnRender</c> 期间回答 ACS clip。UI（立绘 / 热键栏 / 换肤列表 /
/// 居民板）也走 <c>Chara.GetSprite</c> → <c>GetSpriteData</c>，而 <c>GetAcsClip</c> 有清除
/// 一次性标记的副作用，<c>ResolveSuffixes</c> 会回写 spriteReplacer，必须挡在作用域外。
/// </summary>
[HarmonyPatch]
internal class RenderFramePatch
{
    // ---- OnRender 作用域（Unity 主线程，单字段够用）----
    private static CardActor? _scopeActor;
    private static SpriteData? _scopeAnswer;
    private static bool _scopeResolved;

    // 一次性动作签名：actor.InstanceID → 上一帧的 sig。
    // 同一 clip 的新一轮动作（magic/melee 缺片回退共用 combat 图）也要从第 0 帧重播。
    private static readonly Dictionary<int, string?> LastSig = new();

    /// <summary>切图 / 新游戏时清 per-actor 状态，避免对象池复用带上旧签名。</summary>
    internal static void ClearRuntimeCaches()
    {
        LastSig.Clear();
        ClearScope();
    }

    private static void ClearScope()
    {
        _scopeActor = null;
        _scopeAnswer = null;
        _scopeResolved = false;
    }

    /// <summary>
    /// 前 3 次全报 + 每 30 秒复查一次（见 <see cref="AcsMod.WarnThrottled"/>）。
    /// 以前是「只报第一次」：首条之后的真实错误被永久静默，换皮肤出问题时日志里一无所获。
    /// </summary>
    private static void SafeWarn(string message)
        => AcsMod.WarnThrottled("[BCS] GetSpriteData postfix", message);

    [HarmonyPrefix]
    [HarmonyPatch(typeof(CardActor), nameof(CardActor.OnRender))]
    internal static void RenderScopePrefix(CardActor __instance)
    {
        _scopeActor = __instance;
        _scopeAnswer = null;
        _scopeResolved = false;
    }

    /// <summary>无论原版是否抛异常都要收作用域，否则下一次 UI 取图会被当成渲染调用。</summary>
    [HarmonyFinalizer]
    [HarmonyPatch(typeof(CardActor), nameof(CardActor.OnRender))]
    internal static Exception? RenderScopeFinalizer(Exception? __exception)
    {
        ClearScope();
        return __exception;
    }

    /// <summary>
    /// 选片 postfix。顺序按 handover，不可重排：
    /// ① 作用域 / 早退 → ② GetAcsClip → ③ 一次性签名与末帧冻结 → ④ 静态战斗图
    /// → ⑤ 保留 __result → ⑥ 续期与切帧就绪。
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(Chara), nameof(Chara.GetSpriteData))]
    internal static void OnGetSpriteData(Chara __instance, bool snow, ref SpriteData __result)
    {
        CardActor? actor = _scopeActor;
        // 作用域外，或者作用域内查的是别的角色：完全不干预，也不消耗本帧缓存。
        if (actor is null || !ReferenceEquals(actor.owner, __instance)) {
            return;
        }

        // 作用域内只算一次。ReloadSprite 会嵌套调 Chara.GetSprite → GetSpriteData，
        // 直接返回缓存，保证 OnRender 按引用比较 sd != spriteData 时答案稳定
        // （snow 由调用方传入，OnRender 用 p.snow、GetSprite 用区域 IsSnowCovered）。
        if (_scopeResolved) {
            __result = _scopeAnswer!;
            return;
        }

        _scopeResolved = true;
        _scopeAnswer = __result;

        try {
            // ① 早退：PCC 由 PccRenderPatch 覆盖，原版对 PCC 恒返回 null，不要主动写值。
            //    坐骑被骑乘 / 部分变身时 actor 是 CharaActorPCC 而 Chara.IsPCC 为 false，
            //    所以以 actor.isPCC 为准；两个都判只是更保守。
            if (actor.isPCC || __instance.IsPCC) {
                return;
            }

            if (__instance.mimicry != null
                || PcSkinPatch.IsVanillaAtlasRender(__instance)) {
                return;
            }

            // 23.359.0 的 sprite_override 只在 Chara.GetSprite 里生效（整张 PNG），
            // GetSpriteData 完全不看它。BCS 不应把 clip / 皮肤 replacer 盖上去。
            if (!__instance.GetStr("sprite_override").IsEmpty()) {
                return;
            }

            SpriteData? answer = __result;

            // ② 当前状态的 ACS clip。ResolveSuffixes / GetAcsClip 有副作用，
            //    所以只允许在 OnRender 作用域内跑。
            var suffixes = SkinIndex.ResolveSuffixes(__instance);
            SpriteData? clip = suffixes is null
                ? null
                : __instance.GetAcsClip(snow, suffixes);
            if (clip is not null) {
                answer = clip;
            }

            // ③ 一次性动作签名 + 末帧冻结（必须在 ② 之后：缺片标记与 combat_begin 都在 ② 里写）。
            if (clip is not null) {
                int key = actor.GetInstanceID();
                string? sig = PlayState.GetOneShotSignature(__instance);
                LastSig.TryGetValue(key, out var last);
                LastSig[key] = sig;

                bool newAction = sig != null && sig != last;
                bool clipChanged = !ReferenceEquals(clip, actor.spriteData);

                // 同一 clip 的新一轮一次性动作：clip 引用没变，本体不会重播。
                // 令 spriteData = null 强制它 ReloadSprite + 清零帧序号。
                if (newAction && !clipChanged) {
                    actor.spriteData = null;
                }

                // 本帧会被重播时不要冻结（那时 actor 的帧序号还是上一帧的）。
                // 冻结后设 -delta：原版随后 += delta 仍 < time，本帧不 wrap，停在末帧。
                if (!newAction && !clipChanged && clip.frame > 1
                    && PlayState.FreezeOneShotBeforeWrap(
                        __instance, clip.frame, actor.spriteIndex, actor.spriteTimer, clip.time)) {
                    actor.spriteTimer = -Core.delta;
                    actor.spriteIndex = clip.frame - 1;
                }

                // dead 片和一次性动作一样先播一遍，播到末帧才定格（玩家死了尸体还留在场上，
                // 不能让它循环倒地）。只有 die 没有 dead 的皮肤：clip 没变、早已在末帧，
                // 这里第一帧就判定定格，等于继续停在 die 的末帧。
                if (!newAction && !clipChanged
                    && PlayState.HoldDead(
                        __instance, clip.frame, actor.spriteIndex, actor.spriteTimer, clip.time)) {
                    actor.spriteTimer = -Core.delta;
                    actor.spriteIndex = clip.frame - 1;
                }
            }

            // ④ 静态战斗图。两个来源，条件指针优先：
            //    ④a v2 条件指针（ini 的「角色id = [mod id/文件夹] 图id」）：只在确认当前生效
            //        底图来自该 mod 包时才切，避免别的美化后加载覆盖底图后画风突变。
            //    ④b v1 原生 _bcs_combat / 皮肤映射：2.5.0 NPC 路径的实际顺序就是它压过 clip。
            //    进出战斗都由本体 OnRender 触发 ReloadSprite，不再需要 _combatSpriteActors 记账。
            if (StaticCombatCatalog.TryGetConditionalCombat(__instance, out var conditionalCombat)
                && conditionalCombat is not null) {
                answer = conditionalCombat;
            }
            else {
                var replacer = __instance.spriteReplacer ?? __instance.sourceCard?.replacer;
                if (PcSkinPatch.TryGetStaticCombatData(__instance, replacer, out var combatData)
                    && combatData is not null) {
                    answer = combatData;
                }
            }

            // ⑤ 其余保留 __result：_snow / _dirN / 皮肤底图 / 别人 mod 的 states 继续生效。
            _scopeAnswer = answer;
            __result = answer!;

            // ⑥ 底图与状态片都要续期；_acs_ 片还要保证 frame/sprites 已切好。
            if (answer is not null) {
                SpriteCacheEvict.Touch(answer);
                if (!answer.path.IsEmpty()
                    && answer.path.IndexOf("_acs_", StringComparison.Ordinal) >= 0) {
                    SkinListPatch.EnsureAcsSprites(answer!);
                }
            }
        }
        catch (Exception ex) {
            // 本体不兜 mod 补丁的异常，抛出去会打断整张地图的绘制。
            __result = _scopeAnswer!;
            SafeWarn("[BCS] GetSpriteData postfix failed: " + ex);
        }
    }

    /// <summary>
    /// 原版只对 frame &gt; 1 推进帧，单帧 clip 的一次性动作要在这里收尾；
    /// 睡觉 / 死亡的横躺姿态也仍由 BCS 摆（原版会把换皮角色 SubPass 重置成 Default）。
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(CardActor), nameof(CardActor.OnRender))]
    internal static void OnRenderPostfix(CardActor __instance, RenderParam p)
    {
        if (__instance is CharaActorPCC) {
            return;
        }

        if (__instance.owner is not Chara chara) {
            return;
        }

        try {
            var data = __instance.spriteData;

            // 分片 .pref 的 x/y/z 偏移：必须在原版按 RenderParam 摆好位置之后叠加，
            // flip 口径与 vanilla pref.x 一致（按 owner.flipX 镜像）。
            // 不能塞进 c_idSpriteReplacer 门禁里：原生自定义角色（角色 id 即皮肤 id，
            // 走 sourceCard/renderRow 的 replacer）c_idSpriteReplacer 为空，但一样会拿到
            // _acs_ 片 —— 门禁会把它们的偏移整段吞掉（改 pref 完全没反应）。
            // ApplyClipPrefOffset 自带 _acs_ 路径与空值判断，对所有角色调用都安全。
            AcsSpritePresenter.ApplyClipPrefOffset(__instance, data, chara.flipX);

            if (!chara.c_idSpriteReplacer.IsEmpty()) {
                // 必须放在 postfix：prefix 里 spriteData 还是上一帧的，
                // 会拿上一帧的单帧 idle 判断，把刚激活的 greet 直接结束掉。
                if (data is not null && data.frame <= 1) {
                    PlayState.StopOneShotIfLastFrame(chara, data.frame, __instance.spriteIndex);
                }

                AcsSpritePresenter.ApplyDeadOrSleepPose(chara, __instance);
                AcsSpritePresenter.ProbePose("NPC", chara, __instance, p.y);
            }
        }
        catch (Exception ex) {
            SafeWarn("[BCS] OnRender postfix failed: " + ex);
        }
    }
}
