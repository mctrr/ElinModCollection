using ACS.API;
using ACS.Skin;
namespace ACS.Frame;

using System;
using System.Collections.Generic;
using UnityEngine;

public static class PlayState
{

    // ==================== 1. 基础状态入口（GetState 优先级） ====================

    /// <summary>
    /// 基础状态总入口。判定分支顺序即优先级（由高到低）：
    /// revive > die > sleep > emote(仅非移动时) > hurt > combat_begin(进入战斗起手，一次性)
    /// > magic > melee > range
    /// > cmove(combat 状态下移动) > combat > eat > move > greet(NPC)
    /// > wet > drunk > confused > blind > ai.&lt;动作&gt; > idle。
    /// 此注释须与下方 if 分支逐条一致；调整优先级时先改分支再同步此处。
    /// </summary>
    public static string GetState(Chara chara)
    {
        // 复活是一次性动作，优先于战斗/移动，播完一轮自动清除
        if (IsReviveActive(chara)) {
            return "revive";
        }

        // 死亡：_acs_die 一次性倒地动作。播完由 TryFinishOneShot 清标记 →
        // 落到 dead（_acs_dead，尸体姿态）；没有 _acs_dead 才回旧的 idle + 躺姿。
        UpdateDie(chara);
        if (IsDieActive(chara)) {
            return "die";
        }

        if (IsDeadState(chara)) {
            return "dead";
        }

        // 睡觉：ConSleep 生效期间不会走 combat / move，直接高于后面所有动作状态。
        // 缺 _acs_sleep 时由 FrameChoice 的「非 idle 缺片回 idle」兜底，素材后补即自动生效。
        if (IsSleeping(chara)) {
            return "sleep";
        }

        // 按钮触发的 emote 优先级高于 combat，保证按钮姿势可见。
        // 走动会打断它；战斗不会（战斗中点表情仍能播）。
        if (IsEmoteActive(chara)) {
            if (IsMoving(chara)) {
                StopEmote(chara);
            }
            else {
                return GetEmoteState(chara);
            }
        }

        if (IsHurtActive(chara)) {
            return "hurt";
        }

        // 进入战斗的一次性起手：优先于 magic / melee / range，让攻击动作给它让路。
        // 播完一轮由 TryFinishOneShot 清除，回落到当时的实际状态（通常是 combat）。
        UpdateCombatBegin(chara);
        if (IsCombatBeginActive(chara)) {
            return "combat_begin";
        }

        // 魔法 / 近战 / 远程窗口 > 战斗中移动 > 普通 combat
        if (IsMagicCombatActive(chara)) {
            return "magic";
        }

        if (IsMeleeActive(chara)) {
            return "melee";
        }

        if (IsRangedActive(chara)) {
            return "range";
        }

        if (IsCombatVisual(chara)) {
            if (IsMoving(chara)) {
                return "cmove";
            }

            return "combat";
        }

        // 进食先于移动：宠物坐下开吃后，NPC 的走路粘滞（NpcMoveHysteresis）还会残留几帧，
        // 排在 move 后面会让 eat 每次都被削掉开头，观感就是「根本没播」。
        // IsEatActive 读的是食物身上那条动画，吃完立刻变 false，不会长期压住 move。
        if (IsEatActive(chara)) {
            return "eat";
        }

        // 资源名 _acs_move；PC 用轴/寻路粘滞，NPC 只看格子插值 isMoving
        if (IsMoving(chara)) {
            return "move";
        }

        if (!chara.IsPC && IsGreetActive(chara)) {
            return GetGreetState(chara);
        }

        if (chara.isWet || chara.wasInWater) {
            return "wet";
        }

        if (chara.isDrunk) {
            return "drunk";
        }

        if (chara.isConfused) {
            return "confused";
        }

        if (chara.isBlind) {
            return "blind";
        }

        // 长动作（做饭 / 读书 / 祈祷 / 钓鱼 …）：_acs_ai.<动作>。
        // 刻意排在状态效果之后、idle 之前 —— 不改变任何既有优先级，只是把原先落到 idle 的
        // 这一类「站着做的动作」接出来。缺片时由 FrameChoice 统一回退 idle。
        string? activity = GetActivityState(chara);
        if (activity is not null) {
            return activity;
        }

        return "idle";
    }

    /// <summary>
    /// 是否睡着。只看 <c>Chara.conSleep</c>，<b>不要</b>用 IsDeadOrSleeping：
    /// 那个还把死亡 / 昏厥 / 悬浮一起算进来，死亡应该继续走 idle 兜底，
    /// 不该被报成 sleep（否则 _acs_sleep 素材上线后尸体会播睡觉动作）。
    /// </summary>
    public static bool IsSleeping(Chara chara)
        => chara is not null && chara.conSleep is not null;

    // ==================== 1.5 die（一次性倒地） ====================

    /// <summary>_acs_die 的播放标记（mapStr，值=触发时刻版本戳）。</summary>
    private const string DieFlagKey = "acs_die";

    /// <summary>这次死亡已经放过 die 片。只在 <c>isDead</c> 转回 false（复活）时清除。</summary>
    private const string DieSeenKey = "acs_die_seen";

    public static bool IsDieActive(Chara chara)
        => chara is not null && chara.mapStr.ContainsKey(DieFlagKey);

    /// <summary>结束倒地区间（播完 / 缺片）。之后进 dead 或旧的躺姿。</summary>
    public static void StopDie(Chara chara)
    {
        chara?.mapStr.Remove(DieFlagKey);
    }

    /// <summary>尸体姿态片 <c>_acs_dead</c> 的 suffixes 键。</summary>
    internal const string DeadKey = "_acs_dead";

    /// <summary>倒地动作片 <c>_acs_die</c> 的 suffixes 键。</summary>
    internal const string DieKey = "_acs_die";

    /// <summary>dead 片已经播到末帧、进入定格（mapStr 纯标记，复活时清）。</summary>
    private const string DeadHeldKey = "acs_dead_held";

    /// <summary>
    /// 这张皮的死亡表现：有 <c>_acs_dead</c>（玩家尸体，播完定格）或只有 <c>_acs_die</c>
    /// （倒下动作）都算由 ACS 接管；两个都没有则走旧行为（idle 图 + 自动躺姿）。
    ///
    /// 只认无前缀的两支：<see cref="GetState"/> 拿不到 snow 参数，没法在状态判定里精确复现
    /// 选片的前缀链，所以雪地 / 已婚的差分尸体片不在支持范围内。
    /// </summary>
    public static bool IsDeadState(Chara? chara)
    {
        if (chara is null) {
            return false;
        }

        try {
            if (!chara.isDead) {
                return false;
            }
        }
        catch (Exception) {
            return false;
        }

        // 只在尸体上走到这里，ResolveSuffixes 的开销可以忽略（活人第一行就返回了）。
        var suffixes = SkinIndex.ResolveSuffixes(chara);
        return suffixes is not null
            && (suffixes.ContainsKey(DeadKey) || suffixes.ContainsKey(DieKey));
    }

    /// <summary>dead 片是否已经定格（播到末帧之后）。</summary>
    public static bool IsDeadHeld(Chara? chara)
        => chara is not null && chara.mapStr.ContainsKey(DeadHeldKey);

    /// <summary>
    /// 尸体动画的定格判定：<c>_acs_dead</c> 和一次性动作一样**先播一遍**，播到末帧后停住
    /// （玩家死了尸体留在场上，不能让它循环倒地）。
    /// 返回 true = 本帧应该把帧序号钉在 <c>frame - 1</c>。
    ///
    /// 为什么要有 held 标记：定格时每帧都把 timer 写成 <c>-delta</c>，
    /// 下一帧 <c>timer + delta</c> 又回到 0，光看时间永远判不出「已经播完」。
    /// </summary>
    public static bool HoldDead(Chara chara, int frame, int index, float timer, float time)
    {
        if (chara is null || frame <= 1 || !IsDeadState(chara)) {
            return false;
        }

        if (chara.mapStr.ContainsKey(DeadHeldKey)) {
            return true;
        }

        if (index < frame - 1 || timer + Core.delta < time) {
            return false;
        }

        chara.mapStr.Set(DeadHeldKey, "1");
        return true;
    }

    /// <summary>
    /// 维护「死亡」上升沿：<c>isDead</c> 由 false 变 true 时放一次 <c>_acs_die</c>。
    ///
    /// 为什么用 seen 标记而不是每帧重设：mapStr 进存档，读档后 <c>isDead</c> 仍然为 true，
    /// 没有 seen 的话每次读档/切图都会把尸体再放倒一遍。seen 落在同一次死亡里，复活才清。
    /// 标记刻意<b>不进</b> <see cref="ClearHostileScanCache"/>：那是「切图时清战斗残留」，
    /// 而死亡状态本来就该跨场景保留。
    /// </summary>
    private static void UpdateDie(Chara chara)
    {
        if (chara is null) {
            return;
        }

        bool dead;
        try {
            dead = chara.isDead;
        }
        catch (Exception) {
            // 半初始化的 Chara（IsPC / hp 未就绪）读 isDead 可能抛，当作没死
            return;
        }

        if (dead) {
            if (chara.mapStr.ContainsKey(DieSeenKey)) {
                return;
            }

            chara.mapStr.Set(DieSeenKey, "1");
            chara.mapStr.Set(DieFlagKey, Time.realtimeSinceStartup.ToString("F3"));

            // 上一次死亡残留的定格标记：这次是新的一次死亡，dead 片要重新播一遍。
            if (chara.mapStr.ContainsKey(DeadHeldKey)) {
                chara.mapStr.Remove(DeadHeldKey);
            }

            return;
        }

        if (chara.mapStr.ContainsKey(DieSeenKey)) {
            chara.mapStr.Remove(DieSeenKey);
            chara.mapStr.Remove(DieFlagKey);
        }

        // 复活：清定格标记，下一次死亡才能重新播 dead 片。
        if (chara.mapStr.ContainsKey(DeadHeldKey)) {
            chara.mapStr.Remove(DeadHeldKey);
        }
    }

    // ==================== 2. combat：主动攻击窗口与敌对扫描 ====================

    /// <summary>
    /// 是否应播 combat ACS。
    /// <list type="bullet">
    /// <item>自动战斗：原版 <see cref="Chara.IsInCombat"/>（ai is GoalCombat）</item>
    /// <item>PC 主动窗口：攻击或换主手写入 combatCount=5 + 标记；到期后 Tick 用 CanSee/IsHostile 检测 1 次视野</item>
    /// <item>NPC：原版 combatCount（近战等会写 10）</item>
    /// </list>
    /// </summary>
    public static bool IsCombatVisual(Chara chara)
    {
        if (chara is null) {
            return false;
        }

        // 自动战斗（GoalCombat）
        if (chara.IsInCombat) {
            return true;
        }

        // PC：仅主动窗口（combatCount 由原版 Tick 递减）
        if (chara.IsPC) {
            return IsActiveCombatWindow(chara);
        }

        // NPC：跟原版武器显隐同一信号
        return chara.combatCount > 0;
    }

    /// <summary>
    /// PC 主动攻击后 combat ACS 保持回合数。
    /// 复用原版 <see cref="Chara.combatCount"/>（Chara.Tick 每回合 -1）。
    /// </summary>
    public const int CombatHoldTurns = 5;

    /// <summary>
    /// 标记本段 combatCount 来自 ACS 主动窗口（攻击或换主手），非被动挨打。
    /// 仅作开关，倒计时用 combatCount。
    /// </summary>
    public const string CombatFlagKey = "acs_combat";

    /// <summary>PC 主动攻击或换主手：写入 combatCount=5 并打标记。</summary>
    public static void MarkActiveCombat(Chara chara)
    {
        if (chara is null || !chara.IsPC) {
            return;
        }

        chara.combatCount = CombatHoldTurns;
        chara.mapStr.Set(CombatFlagKey, "1");
    }

    /// <summary>结束主动攻击 combat 窗口。</summary>
    public static void ClearCombat(Chara chara)
    {
        chara?.mapStr.Remove(CombatFlagKey);
    }

    /// <summary>
    /// Chara.Tick 已把 combatCount-- 之后调用：
    /// 主动攻击窗口到期时，用原版 CanSee + IsHostile 检测 1 次视野内敌对；
    /// 有则再续 5 回合，无则清标记。
    /// </summary>
    public static void OnPcTickCombatWindow(Chara pc)
    {
        if (pc is null || !pc.IsPC) {
            return;
        }

        if (!pc.mapStr.ContainsKey(CombatFlagKey)) {
            return;
        }

        // 窗口内：继续播 combat
        if (pc.combatCount > 0) {
            return;
        }

        // 刚好耗尽：检测 1 次视野
        if (HasHostileInFov(pc)) {
            pc.combatCount = CombatHoldTurns;
            ClearMelee(pc);
            ClearRanged(pc);
            return;
        }

        ClearCombat(pc);
        ClearMelee(pc);
    }

    private static bool IsActiveCombatWindow(Chara pc)
    {
        if (!pc.mapStr.ContainsKey(CombatFlagKey)) {
            return false;
        }

        return pc.combatCount > 0;
    }

    /// <summary>
    /// 视野内是否有敌对。原版接口：
    /// <see cref="Chara.CanSee"/>（PC 用 fov.lastPoints）、
    /// <see cref="Chara.IsHostile(Chara)"/>。
    /// </summary>
    private static bool HasHostileInFov(Chara pc)
    {
        try {
            var map = EClass._map;
            if (map?.charas is null) {
                return false;
            }

            foreach (Chara c in map.charas) {
                if (c is null || c == pc || c.isDead) {
                    continue;
                }

                if (!c.IsAliveInCurrentZone || !c.ExistsOnMap) {
                    continue;
                }

                if (!pc.CanSee(c)) {
                    continue;
                }

                if (pc.IsHostile(c) || c.IsHostile(pc)) {
                    return true;
                }
            }
        }
        catch {
            // 主菜单 / 地图未就绪
        }

        return false;
    }

    // ==================== 3. magic（魔法攻击窗口） ====================

    /// <summary>
    /// magic（魔法攻击）手动标记键（mapStr）。与 combat 窗口同机制：
    /// <see cref="MarkActiveMagicCombat"/> 写入 combatCount + 该标记，
    /// 倒计时复用原版 <see cref="Chara.combatCount"/>（Chara.Tick 每回合 -1），
    /// 耗尽即自动清标记（见 <see cref="IsMagicCombatActive"/>）。
    /// </summary>
    public const string MagicCombatFlagKey = "acs_magic";

    /// <summary>
    /// 是否处于魔法攻击（magic）窗口。**优先级高于普通 combat**：
    /// <see cref="GetState"/> 先判 magic 再判 combat。
    ///
    /// 触发：<see cref="MarkActiveMagicCombat"/>（原版施放敌对法术时，见
    /// StatePatches 的 Chara.UseAbility 补丁）。非施法状态 / 窗口耗尽自动退出，
    /// 回落到普通 combat 或 idle。
    /// </summary>
    public static bool IsMagicCombatActive(Chara chara)
    {
        // 纯 flag 判定：一次性施法动画只由渲染播完清理（TryFinishOneShot）。
        // 不再依赖 combatCount——它会被脱离战斗 / 受击等原版逻辑清零，
        // 动画播到一半被掐断（表现为只播 2~3 帧）。
        if (chara is null) {
            return false;
        }

        return chara.mapStr.ContainsKey(MagicCombatFlagKey);
    }

    /// <summary>
    /// 开 magic 窗口：写入 combatCount=5 + 标记（PC / NPC 通用）。
    /// 持续施法会不断续期；停止施法 5 回合后自动结束。
    /// </summary>
    public static void MarkActiveMagicCombat(Chara chara)
    {
        if (chara is null || chara.isDead) {
            return;
        }

        chara.combatCount = CombatHoldTurns;
        // 值存触发时刻（版本戳）：渲染端据此识别“新的一次施法”，即使 clip 与上次同一
        // 对象（combat 回退共用图）也从第 0 帧重播，不会续旧帧序号造成秒播完/加速。
        chara.mapStr.Set(MagicCombatFlagKey, Time.realtimeSinceStartup.ToString("F3"));
        ClearMelee(chara);
        ClearRanged(chara);
    }

    /// <summary>立即结束 magic 窗口（测试 / 外部调用）。</summary>
    public static void ClearMagicCombat(Chara chara)
    {
        chara?.mapStr.Remove(MagicCombatFlagKey);
        ClearMagicFace(chara);
    }

    // ==================== 4. melee（近战窗口） ====================

    /// <summary>
    /// melee（近战攻击）手动标记键（mapStr）。与 combat 窗口同机制：
    /// <see cref="MarkActiveMelee"/> 写入 combatCount + 该标记，
    /// 倒计时复用原版 <see cref="Chara.combatCount"/>（Chara.Tick 每回合 -1），
    /// 耗尽即自动清标记（见 <see cref="IsMeleeActive"/>）。
    /// </summary>
    public const string MeleeFlagKey = "acs_melee";

    /// <summary>
    /// 是否处于近战（melee）攻击窗口。优先级低于 magic、高于 combat：
    /// <see cref="GetState"/> 先判 magic 再判 melee 再判 combat。
    ///
    /// 触发：<see cref="MarkActiveMelee"/>（原版 ActMelee.Attack，PC / NPC 通用）。
    /// 窗口耗尽后回落到普通 combat 或 idle。
    /// </summary>
    public static bool IsMeleeActive(Chara chara)
    {
        // 纯 flag 判定：一次性近战动画只由渲染播完清理（TryFinishOneShot）。
        // 不再依赖 combatCount——它会被脱离战斗 / 受击等原版逻辑清零，
        // 动画播到一半被掐断（表现为只播 2~3 帧）。
        if (chara is null) {
            return false;
        }

        return chara.mapStr.ContainsKey(MeleeFlagKey);
    }

    /// <summary>
    /// 开 melee 窗口：写入 combatCount=5 + 标记（PC / NPC 通用）。
    /// 连续攻击会不断续期；停止攻击 5 回合后自动结束。
    /// </summary>
    public static void MarkActiveMelee(Chara chara)
    {
        if (chara is null || chara.isDead) {
            return;
        }

        chara.combatCount = CombatHoldTurns;
        // 值存触发时刻（版本戳）：渲染端据此识别“新的一次攻击”，即使 clip 与上次同一
        // 对象（combat 回退共用图）也从第 0 帧重播，不会续旧帧序号造成秒播完/加速。
        chara.mapStr.Set(MeleeFlagKey, Time.realtimeSinceStartup.ToString("F3"));
        ClearMagicCombat(chara);
        ClearRanged(chara);
        if (chara.IsPC) {
            MarkActiveCombat(chara);
        }
    }

    /// <summary>立即结束 melee 窗口（测试 / 外部调用）。</summary>
    public static void ClearMelee(Chara chara)
    {
        chara?.mapStr.Remove(MeleeFlagKey);
        ClearMeleeFace(chara);
    }

    // ==================== 5. ranged（远程窗口） ====================

    public const string RangedFlagKey = "acs_ranged";

    public static bool IsRangedActive(Chara chara)
    {
        if (chara is null) {
            return false;
        }

        if (!chara.mapStr.ContainsKey(RangedFlagKey)) {
            return false;
        }

        if (chara.combatCount <= 0) {
            chara.mapStr.Remove(RangedFlagKey);
            ClearRangedFace(chara);
            return false;
        }

        return true;
    }

    public static void MarkActiveRanged(Chara chara)
    {
        if (chara is null || chara.isDead) {
            return;
        }

        chara.combatCount = CombatHoldTurns;
        // 与 melee / magic 一致存触发时刻（版本戳）：渲染端据此识别「新的一次射击」，
        // 即使 clip 与上次同一个 SpriteData 也从第 0 帧重播。只存 "1" 时第二次射击不重播。
        chara.mapStr.Set(RangedFlagKey, Time.realtimeSinceStartup.ToString("F3"));
        ClearMelee(chara);
        ClearMagicCombat(chara);
        if (chara.IsPC) {
            MarkActiveCombat(chara);
        }
    }

    public static void ClearRanged(Chara chara)
    {
        chara?.mapStr.Remove(RangedFlagKey);
        ClearRangedFace(chara);
    }

    // ==================== 6. combat_begin（进入战斗起手） ====================

    /// <summary>
    /// 进入战斗起手的播放标记（mapStr，值=触发时刻版本戳）。
    /// 由 <see cref="UpdateCombatBegin"/> 写入、<see cref="TryFinishOneShot"/> 播完清除。
    /// </summary>
    private const string CombatBeginFlagKey = "acs_combat_begin";

    /// <summary>
    /// 本次战斗中已经触发过起手。只在脱离战斗时清除，保证一段战斗里只播一轮。
    /// </summary>
    private const string CombatBeginSeenKey = "acs_combat_begin_seen";

    /// <summary>是否正在播放 combat_begin。</summary>
    public static bool IsCombatBeginActive(Chara chara)
        => chara is not null && chara.mapStr.ContainsKey(CombatBeginFlagKey);

    /// <summary>
    /// 维护「进入战斗」上升沿：<see cref="IsCombatVisual"/> 由 false 变 true 时触发一次起手；
    /// 转 false 时清掉记录，下次再进入战斗才会重播。
    /// 只认 <see cref="IsCombatVisual"/> 的当前值（不额外加宽限窗口）；战斗中
    /// combatCount 抖动可能让它短暂转 false，实测若因此反复重播再补宽限。
    /// 每帧被多条渲染路径调用也安全（<see cref="CombatBeginSeenKey"/> 保证幂等）。
    /// </summary>
    public static void UpdateCombatBegin(Chara chara)
    {
        if (chara is null || chara.mapStr is null) {
            return;
        }

        if (!IsCombatVisual(chara)) {
            StopCombatBegin(chara);
            chara.mapStr.Remove(CombatBeginSeenKey);
            return;
        }

        if (chara.mapStr.ContainsKey(CombatBeginSeenKey)) {
            return;
        }

        chara.mapStr.Set(CombatBeginSeenKey, "1");
        // 值存触发时刻（版本戳）：渲染端据此识别「新一轮起手」，
        // 即使命中同一个 clip 对象也从第 0 帧重播。
        chara.mapStr.Set(CombatBeginFlagKey, Time.realtimeSinceStartup.ToString("F3"));
    }

    /// <summary>
    /// 结束 combat_begin 播放。保留 <see cref="CombatBeginSeenKey"/>：本次战斗不再重播，
    /// 直到脱离战斗由 <see cref="UpdateCombatBegin"/> 清除。
    /// </summary>
    public static void StopCombatBegin(Chara chara)
    {
        chara?.mapStr.Remove(CombatBeginFlagKey);
    }

    /// <summary>清掉整段战斗的起手记录（切图 / 重载 / 测试用）。</summary>
    public static void ClearCombatBegin(Chara chara)
    {
        if (chara is null) {
            return;
        }

        chara.mapStr.Remove(CombatBeginFlagKey);
        chara.mapStr.Remove(CombatBeginSeenKey);
    }

    // ==================== 7. hurt（受击一次性动作） ====================

    /// <summary>hurt 一次性动作标记（mapStr 时间戳），与 revive 同机制。</summary>
    private const string HurtFlagKey = "acs_hurt";

    public static bool IsHurtActive(Chara chara)
    {
        if (chara is null || !chara.mapStr.TryGetValue(HurtFlagKey, out string value)) {
            return false;
        }

        if (!float.TryParse(value, out float activateAt)) {
            return false;
        }

        return Time.realtimeSinceStartup >= activateAt;
    }

    public static void StartHurt(Chara chara)
    {
        if (chara is null || chara.isDead) {
            return;
        }

        // 受击打断当前攻击/施法动作：hurt 优先级最高，冲突时只播 hurt。
        // 若不清 melee/magic，hurt 播完 TryFinishOneShot 后会续播攻击（“先攻击又立刻受伤”）。
        ClearMagicCombat(chara);
        ClearMelee(chara);
        ClearRanged(chara);

        // 起手同理，且更明显：combat_begin 的播放标记不清，hurt 播完会回落给它，
        // 渲染端见签名由 hurt:* 变回 cbg:* → 判「新一轮动作」→ 从第 0 帧重播。
        // 挨打就是这次起手作废；只清播放标记、保留 seen（本段战斗不再重播起手）。
        StopCombatBegin(chara);

        chara.mapStr.Set(HurtFlagKey, Time.realtimeSinceStartup.ToString());
    }

    public static void StopHurt(Chara chara)
    {
        chara?.mapStr.Remove(HurtFlagKey);
    }

    // ==================== 8. revive（复活一次性动作） ====================

    /// <summary>revive 一次性动作标记（mapStr 时间戳）。</summary>
    private const string ReviveFlagKey = "acs_revive";

    /// <summary>acs_revive 存激活时间戳；当前时间 >= 该值才算激活。</summary>
    public static bool IsReviveActive(Chara chara)
    {
        if (chara is null || !chara.mapStr.TryGetValue(ReviveFlagKey, out string value)) {
            return false;
        }

        if (!float.TryParse(value, out float activateAt)) {
            return false;
        }

        return Time.realtimeSinceStartup >= activateAt;
    }

    /// <summary>开始复活动作（立即激活，播完一轮自动清除）。</summary>
    public static void StartRevive(Chara chara)
    {
        if (chara is null) {
            return;
        }

        // 清掉可能残留的 emote/受击/攻击/施法标记：死亡后 mapStr 不清空，
        // 若残留会在 revive 播完后立刻补播一次攻击/受击动作。
        StopEmote(chara);
        StopHurt(chara);
        ClearMagicCombat(chara);
        ClearMelee(chara);
        ClearRanged(chara);
        StopGreet(chara);
        chara.mapStr.Set(ReviveFlagKey, Time.realtimeSinceStartup.ToString());
    }

    public static void StopRevive(Chara chara)
    {
        chara?.mapStr.Remove(ReviveFlagKey);
    }

    // ==================== 9. one-shot 动作播放生命周期（渲染端共用） ====================

    public static bool IsOneShotActive(Chara chara)
        => IsReviveActive(chara) || IsDieActive(chara) || IsEmoteActive(chara)
           || IsHurtActive(chara) || IsCombatBeginActive(chara)
           || IsMagicCombatActive(chara) || IsMeleeActive(chara)
           || IsGreetActive(chara);

    /// <summary>
    /// 当前激活的一次性动作“版本签名”（按 GetState 优先级取最高一个）。
    /// 渲染端用它判断是否“新一轮动作”：即使命中同一个 SpriteData（如 magic/melee
    /// 回退共用 combat 图），只要签名变化就从第 0 帧重播；否则续旧帧序号会瞬间播完。
    /// </summary>
    public static string? GetOneShotSignature(Chara? chara)
    {
        if (chara is null || chara.mapStr is null) {
            return null;
        }

        string? v;
        if (chara.mapStr.TryGetValue(ReviveFlagKey, out v) && !v.IsEmpty()) {
            return "rev:" + v;
        }

        if (chara.mapStr.TryGetValue(DieFlagKey, out v) && !v.IsEmpty()) {
            return "die:" + v;
        }

        // 顺序与 GetState 一致：emote(按钮) 高于 hurt/combat_begin/magic/melee
        if (chara.mapStr.TryGetValue(EmoteFlagKey, out v) && !v.IsEmpty()) {
            return "emo:" + v;
        }

        if (chara.mapStr.TryGetValue(HurtFlagKey, out v) && !v.IsEmpty()) {
            return "hurt:" + v;
        }

        if (chara.mapStr.TryGetValue(CombatBeginFlagKey, out v) && !v.IsEmpty()) {
            return "cbg:" + v;
        }

        if (chara.mapStr.TryGetValue(MagicCombatFlagKey, out v) && !v.IsEmpty()) {
            return "mag:" + v;
        }

        if (chara.mapStr.TryGetValue(MeleeFlagKey, out v) && !v.IsEmpty()) {
            return "mel:" + v;
        }

        // range 与 magic / melee 同序（见 GetState）：新的一次远程攻击也从第 0 帧重播。
        // 它不进 IsOneShotActive —— range 是「窗口内持续」的状态，不该播完一轮就被清掉。
        if (chara.mapStr.TryGetValue(RangedFlagKey, out v) && !v.IsEmpty()) {
            return "rng:" + v;
        }

        // greet 只在 NPC 上可能被 GetState 选中（PC 永远不会走 greet 分支）。
        // 不判这一条的话，PC 身上一个陈旧 / 别人写进去的 greet 标记会让每段动作
        // 都多判一次「新一轮动作」，白重置一次帧序号。
        if (!chara.IsPC
            && chara.mapStr.TryGetValue(GreetVariantKey, out v)
            && !v.IsEmpty()) {
            return "greet:" + v;
        }

        return null;
    }

    public static bool TryFinishOneShot(Chara chara)
    {
        if (chara is null) {
            return false;
        }

        if (IsReviveActive(chara)) {
            StopRevive(chara);
            return true;
        }

        // die：倒地动作播完一轮即清标记，尸体回 idle + 躺姿。
        if (IsDieActive(chara)) {
            StopDie(chara);
            return true;
        }

        // emote(按钮) 与 GetState 同序：先清自己，避免把并发的 hurt/magic/melee 误清。
        if (IsEmoteActive(chara)) {
            StopEmote(chara);
            return true;
        }

        if (IsHurtActive(chara)) {
            StopHurt(chara);
            return true;
        }

        // combat_begin（进入战斗起手）：播完一轮即停、不循环；随后回落 combat / 攻击 / idle。
        if (chara.mapStr.ContainsKey(CombatBeginFlagKey)) {
            StopCombatBegin(chara);
            return true;
        }

        // magic（施法起手）：播完一轮即停、不循环；随后回 combat / idle。
        // 直接查 flag（纯标记，值=触发时刻版本戳）。
        if (chara.mapStr.ContainsKey(MagicCombatFlagKey)) {
            ClearMagicCombat(chara);
            return true;
        }

        // melee（近战 atk）：播完一轮即停、不循环；随后回 combat / idle。
        // 直接查 flag（纯标记，值=触发时刻版本戳）。
        if (chara.mapStr.ContainsKey(MeleeFlagKey)) {
            ClearMelee(chara);
            return true;
        }

        if (IsGreetActive(chara)) {
            StopGreet(chara);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 帧推进。revive / emote / greet 播到末帧时停在末帧并清除，不要绕回第 0 帧
    /// （否则会再闪开头几帧）。
    /// </summary>
    public static int AdvanceClipIndex(Chara chara, int frame, int index)
    {
        index++;
        if (frame <= 0) {
            return 0;
        }

        if (index < frame) {
            return index;
        }

        if (TryFinishOneShot(chara)) {
            return frame - 1;
        }

        return 0;
    }

    /// <summary>
    /// 原版 CardActor 在拿到 clip 后还会 spriteIndex++ / wrap。
    /// 若本帧会从末帧绕回 0，先结束一次性动作并冻在末帧。
    /// </summary>
    public static bool FreezeOneShotBeforeWrap(Chara chara, int frame, int index, float timer, float time)
    {
        if (chara is null || frame <= 1 || time <= 0f || !IsOneShotActive(chara)) {
            return false;
        }

        if (index < frame - 1 || timer + Core.delta < time) {
            return false;
        }

        TryFinishOneShot(chara);
        return true;
    }

    /// <summary>单帧 clip：立刻结束一次性动作。</summary>
    public static void StopOneShotIfLastFrame(Chara chara, int frame, int index)
    {
        if (chara is null || frame <= 0) {
            return;
        }

        if (frame <= 1 || index >= frame - 1) {
            TryFinishOneShot(chara);
        }
    }

    // ==================== 10. emote（表情一次性动作） ====================

    /// <summary>emote 一次性动作标记（mapStr 时间戳）。</summary>
    private const string EmoteFlagKey = "acs_emote";

    /// <summary>本次 emote 锁定的 clip 状态名：emote / emote.wave / ...</summary>
    private const string EmoteVariantKey = "acs_emote_n";

    public static bool IsEmoteState(string? state)
        => state == "emote" || (state is not null && state.StartsWith("emote."));

    public static bool IsGreetClipState(string? state)
        => state == "greet"
            || state == "greet1"
            || state == "greet2"
            || state == "greet3"
            || state == "greet4";

    public static bool IsEmoteClipState(string? state)
        => IsEmoteState(state) || IsGreetClipState(state);

    public static bool IsEmoteActive(Chara chara)
    {
        if (chara is null || !chara.mapStr.TryGetValue(EmoteFlagKey, out string value)) {
            return false;
        }

        if (!float.TryParse(value, out float activateAt)) {
            return false;
        }

        return Time.realtimeSinceStartup >= activateAt;
    }

    public static string GetEmoteState(Chara chara)
    {
        if (chara.mapStr.TryGetValue(EmoteVariantKey, out string variant)
            && !variant.IsEmpty()
            && IsEmoteState(variant)) {
            return variant;
        }

        return "emote";
    }

    /// <summary>
    /// 播放一次性 emote。state 为空时自动选唯一存在的片；
    /// 传 clip 名（emote / emote.wave / greet）则指定播放该片。
    /// </summary>
    public static bool StartEmote(Chara chara, string? state = null)
    {
        if (chara is null) {
            return false;
        }

        var states = ListEmoteStates(chara);
        if (states.Count == 0) {
            return false;
        }

        if (state.IsEmpty()) {
            if (states.Count != 1) {
                return false;
            }

            state = states[0];
        }
        else if (!states.Contains(state)) {
            return false;
        }

        chara.mapStr.Set(EmoteFlagKey, Time.realtimeSinceStartup.ToString());
        chara.mapStr.Set(EmoteVariantKey, state);
        return true;
    }

    public static void StopEmote(Chara chara)
    {
        if (chara is null) {
            return;
        }

        chara.mapStr.Remove(EmoteFlagKey);
        chara.mapStr.Remove(EmoteVariantKey);
    }

    public static bool HasEmoteClip(Chara? chara)
        => ListEmoteStates(chara, stopAtFirst: true).Count > 0;

    public static List<string> ListEmoteStates(Chara? chara, bool stopAtFirst = false)
    {
        var suffixes = SkinIndex.ResolveSuffixes(chara);
        if (suffixes is null || suffixes.Count == 0) {
            return new List<string>();
        }

        return CollectEmoteStates(suffixes, CurrentPrefix(chara), stopAtFirst);
    }

    private static string? CurrentPrefix(Chara? chara)
    {
        if (chara is null) {
            return null;
        }

        bool snow = EClass.core is not null
            && EClass.core.IsGameStarted
            && EClass._zone is not null
            && EClass._zone.IsSnowCovered;
        return GetPrefix(chara, snow);
    }

    /// <summary>
    /// 该皮肤上互不重复的 emote 状态名。若当前前缀存在任一 emote* 片，
    /// 无前缀片会被忽略（与其它 ACS 前缀查找规则一致）。
    /// </summary>
    private static List<string> CollectEmoteStates(
        Dictionary<string, SpriteData> suffixes,
        string? prefix,
        bool stopAtFirst)
    {
        var prefixed = new List<string>();
        var unprefixed = new List<string>();
        string prefixHead = prefix is null ? "" : "_acs_" + prefix + ".";

        foreach (var kv in suffixes) {
            if (kv.Key is null || kv.Value is null || !kv.Key.StartsWith("_acs_")) {
                continue;
            }

            string name = kv.Key.Substring("_acs_".Length);
            if (prefix is not null && kv.Key.StartsWith(prefixHead)) {
                string rest = kv.Key.Substring(prefixHead.Length);
                if (IsEmoteState(rest) && !prefixed.Contains(rest)) {
                    prefixed.Add(rest);
                    if (stopAtFirst) {
                        return prefixed;
                    }
                }

                continue;
            }

            if (!IsEmoteState(name)) {
                continue;
            }

            if (!unprefixed.Contains(name)) {
                unprefixed.Add(name);
                if (stopAtFirst && prefix is null) {
                    return unprefixed;
                }
            }
        }

        var result = prefixed.Count > 0 ? prefixed : unprefixed;
        result.Sort(System.StringComparer.Ordinal);
        return result;
    }

    // ==================== 11. greet（问候） ====================

    // greet 触发后延迟再激活，避免气泡一出就切动画
    private const float GreetDelay = 0.2f;

    /// <summary>本次 greet 锁定的状态名：greet / greet1 / greet2 / greet3 / greet4。</summary>
    private const string GreetVariantKey = "acs_greet_n";

    /// <summary>
    /// acs_greet 存激活时间戳；当前时间 >= 该值才算激活（实现 GreetDelay 延迟）。
    /// </summary>
    public static bool IsGreetActive(Chara chara)
    {
        if (!chara.mapStr.TryGetValue("acs_greet", out string value)) {
            return false;
        }

        if (!float.TryParse(value, out float activateAt)) {
            return false;
        }

        return Time.realtimeSinceStartup >= activateAt;
    }

    /// <summary>已写入 greet 标记（含 0.2s 延迟尚未激活）。</summary>
    public static bool HasGreetFlag(Chara chara)
        => chara is not null && chara.mapStr.ContainsKey("acs_greet");

    /// <summary>本次问候锁定的 clip 状态名。</summary>
    public static string GetGreetState(Chara chara)
    {
        if (chara.mapStr.TryGetValue(GreetVariantKey, out string variant)
            && !variant.IsEmpty()) {
            return variant;
        }

        return "greet";
    }

    /// <summary>触发问候（延迟 <see cref="GreetDelay"/> 秒后激活）。随机锁定 greet1-4 中实际存在的片。</summary>
    public static void StartGreet(Chara chara)
    {
        chara.mapStr.Set("acs_greet",
            (Time.realtimeSinceStartup + GreetDelay)
            .ToString());
        chara.mapStr.Set(GreetVariantKey, PickGreetState(chara));
    }

    public static void StopGreet(Chara chara)
    {
        chara.mapStr.Remove("acs_greet");
        chara.mapStr.Remove(GreetVariantKey);
    }

    /// <summary>
    /// 在 greet / greet1-4 里随机挑一个当前 suffixes 里存在的片。
    /// 无编号 greet 与 greetN 同等参与抽取，避免只有 greet2 时永远播不到 greet。
    /// </summary>
    private static string PickGreetState(Chara chara)
    {
        var suffixes = SkinIndex.ResolveSuffixes(chara);
        if (suffixes is null || suffixes.Count == 0) {
            return "greet";
        }

        bool snow = EClass.core is not null
            && EClass.core.IsGameStarted
            && EClass._zone is not null
            && EClass._zone.IsSnowCovered;
        string? prefix = GetPrefix(chara, snow);

        // bit0 = greet, bit1-4 = greet1-4
        int mask = 0;
        int count = 0;
        for (int n = 0; n <= 4; n++) {
            string state = n == 0 ? "greet" : "greet" + n;
            if (!HasGreetClip(suffixes, prefix, state)) {
                continue;
            }

            mask |= 1 << n;
            count++;
        }

        if (count == 0) {
            return "greet";
        }

        int pick = EClass.rnd(count);
        for (int n = 0; n <= 4; n++) {
            if ((mask & (1 << n)) == 0) {
                continue;
            }

            if (pick == 0) {
                return n == 0 ? "greet" : "greet" + n;
            }

            pick--;
        }

        return "greet";
    }

    private static bool HasGreetClip(Dictionary<string, SpriteData> suffixes, string? prefix, string state)
    {
        if (prefix != null
            && suffixes.TryGetValue("_acs_" + prefix + "." + state, out var prefixed)
            && prefixed is not null) {
            return true;
        }

        return suffixes.TryGetValue("_acs_" + state, out var data) && data is not null;
    }

    // ==================== 12. eat（进食） ====================

    /// <summary>
    /// eat 手动标记键（mapStr）。值为激活时间戳（realtimeSinceStartup）。
    /// 仅供 StartEat / StopEat 手动 override；主判定见 <see cref="IsEatActive"/>。
    /// </summary>
    private const string EatFlagKey = "acs_eat";

    /// <summary>AnimeID.Eat 对应的 TransAnimeData（懒加载，只用于实例比对）。</summary>
    private static TransAnimeData? EatAnimeData;

    /// <summary>
    /// 是否正在播放 eat 动画。
    ///
    /// 主判定（无状态、无需外部调用）：原版 AI_Eat 正跑在“进食”进度子行为上——
    /// ai is AI_Eat 且当前子行为是 AIProgress 且手中持有卡片。
    ///
    /// 为什么精确：AI_Eat.Run 内部，手里持卡时唯一会跑的进度子行为就是进食进度本身
    /// （canProgress 要求 owner.held == target）。AI_Cook 进度期间食物在灶上
    /// （held == null），走去餐桌是 AI_Goto（不是 AIProgress），两者都不会误触 eat。
    ///
    /// 进食结束（进度播完或被取消：移动 / 受伤 / 吃饱 / 食物没了）后进度子行为结束，
    /// Current 不再是 AIProgress，下一帧自动回 idle——无需调用 StopEat。
    ///
    /// 兜底：<see cref="StartEat"/> / <see cref="StopEat"/> 手动标记
    /// （测试 / 外部 override）。
    /// </summary>
    public static bool IsEatActive(Chara chara)
    {
        if (chara is null) {
            return false;
        }

        if (chara.ai is AI_Eat eatAi
            && eatAi.Current is AIProgress
            && chara.held != null) {
            return true;
        }

        // 兜底：原版 AI_Eat 只对「食物」播 AnimeID.Eat，对角色本身不留任何痕迹；
        // 而且进食窗口会被 IsMoving 挡在前面（见 GetState）。这里直接读食物身上那条
        // 正在播放的进食动画，PC / NPC / 宠物共用同一判据。
        if (IsFoodEatAnimePlaying(chara)) {
            return true;
        }

        return IsEatFlagActive(chara);
    }

    /// <summary>
    /// 角色手上的食物正在播「吃」动画。
    ///
    /// 为什么需要：原版 <c>AI_Eat</c> 的 Progress_Custom 在 onProgress 里调的是
    /// <c>target.PlayAnime(AnimeID.Eat)</c>（<b>食物</b>身上挂动画），角色自己没有任何标记；
    /// 而宠物的进食窗口常常还叠着走路粘滞（IsMoving 排在 eat 前面），只靠 ai 类型判断会漏。
    /// <c>TransAnime.Update</c> 播完非 loop 动画时会把 <c>renderer.anime</c> 置空，
    /// 所以「吃完/被打断」后这里会立刻变 false，不需要自己收尾。
    /// </summary>
    private static bool IsFoodEatAnimePlaying(Chara chara)
    {
        Card? held = chara.held;
        if (held is null || held.renderer is null) {
            return false;
        }

        TransAnime? anime = held.renderer.anime;
        if (anime?.data is null) {
            return false;
        }

        // TransAnimeData 没有 id 字段（只有曲线/帧数），只能比资源实例：
        // PlayAnime 每次都走 ResourceCache.Load，同一个 id 拿到的是同一个 ScriptableObject。
        if (EatAnimeData is null) {
            EatAnimeData = ResourceCache.Load<TransAnimeData>("Scene/Render/Anime/" + AnimeID.Eat);
        }

        return EatAnimeData is not null && ReferenceEquals(anime.data, EatAnimeData);
    }

    /// <summary>eat 手动标记（mapStr 时间戳，与 greet 同机制）。</summary>
    public static bool IsEatFlagActive(Chara chara)
    {
        if (!chara.mapStr.TryGetValue(EatFlagKey, out string value)) {
            return false;
        }

        return float.TryParse(value, out float activateAt)
            && Time.realtimeSinceStartup >= activateAt;
    }

    /// <summary>
    /// 手动开始 eat 动画（循环播放直至 <see cref="StopEat"/> 或游戏状态结束）。
    /// 通常无需调用：<see cref="IsEatActive"/> 会自动检测。
    /// </summary>
    public static void StartEat(Chara chara)
    {
        chara.mapStr.Set(EatFlagKey, Time.realtimeSinceStartup.ToString());
    }

    /// <summary>手动结束 eat 动画。</summary>
    public static void StopEat(Chara chara)
    {
        chara.mapStr.Remove(EatFlagKey);
    }

    // ==================== 13. 朝向锁定缓存（magic / melee / ranged） ====================

    // PC 施法朝向缓存：true = 屏幕右侧（flip），false = 屏幕左侧
    private static readonly Dictionary<int, bool> MagicFaceRightByUid = new();

    // PC 近战朝向缓存：true = 屏幕右侧（flip），false = 屏幕左侧
    private static readonly Dictionary<int, bool> MeleeFaceRightByUid = new();

    // PC 远程朝向缓存：true = 屏幕右侧（flip），false = 屏幕左侧
    private static readonly Dictionary<int, bool> RangedFaceRightByUid = new();

    /// <summary>
    /// PC 施放敌对法术时，按目标相对位置锁左右朝向（等距 screenX ∝ mapX+mapZ）。
    /// 纯屏竖方向不改朝向。窗口结束自动清除。
    /// </summary>
    public static void SetMagicFaceFromTarget(Chara chara, Card? tc, Point? pos)
    {
        if (chara is null || chara.pos is null) {
            return;
        }

        Point? target = ResolveMagicTargetPoint(chara, tc, pos);
        if (target is null) {
            return;
        }

        float screenH = (target.x - chara.pos.x) + (target.z - chara.pos.z);
        if (Mathf.Abs(screenH) <= 0.01f) {
            return;
        }

        MagicFaceRightByUid[chara.uid] = screenH > 0f;
    }

    public static bool TryGetMagicFaceRight(Chara chara, out bool faceRight)
    {
        faceRight = false;
        if (chara is null || !IsMagicCombatActive(chara)) {
            if (chara is not null) {
                ClearMagicFace(chara);
            }

            return false;
        }

        return MagicFaceRightByUid.TryGetValue(chara.uid, out faceRight);
    }

    public static void ClearMagicFace(Chara? chara)
    {
        if (chara is null) {
            return;
        }

        MagicFaceRightByUid.Remove(chara.uid);
    }

    /// <summary>
    /// PC 近战攻击时，按目标相对位置锁左右朝向（等距 screenX ∝ mapX+mapZ）。
    /// 纯屏竖方向不改朝向。窗口结束自动清除。
    /// </summary>
    public static void SetMeleeFaceFromTarget(Chara chara, Card? tc, Point? pos)
    {
        if (chara is null || chara.pos is null) {
            return;
        }

        Point? target = ResolveMagicTargetPoint(chara, tc, pos);
        if (target is null) {
            return;
        }

        float screenH = (target.x - chara.pos.x) + (target.z - chara.pos.z);
        if (Mathf.Abs(screenH) <= 0.01f) {
            return;
        }

        MeleeFaceRightByUid[chara.uid] = screenH > 0f;
    }

    public static bool TryGetMeleeFaceRight(Chara chara, out bool faceRight)
    {
        faceRight = false;
        if (chara is null || !IsMeleeActive(chara)) {
            if (chara is not null) {
                ClearMeleeFace(chara);
            }

            return false;
        }

        return MeleeFaceRightByUid.TryGetValue(chara.uid, out faceRight);
    }

    public static void ClearMeleeFace(Chara? chara)
    {
        if (chara is null) {
            return;
        }

        MeleeFaceRightByUid.Remove(chara.uid);
    }

    public static void SetRangedFaceFromTarget(Chara chara, Card? tc, Point? pos)
    {
        if (chara is null || chara.pos is null) {
            return;
        }

        Point? target = ResolveMagicTargetPoint(chara, tc, pos);
        if (target is null) {
            return;
        }

        float screenH = (target.x - chara.pos.x) + (target.z - chara.pos.z);
        if (Mathf.Abs(screenH) <= 0.01f) {
            return;
        }

        RangedFaceRightByUid[chara.uid] = screenH > 0f;
    }

    public static bool TryGetRangedFaceRight(Chara chara, out bool faceRight)
    {
        faceRight = false;
        if (chara is null || !IsRangedActive(chara)) {
            if (chara is not null) {
                ClearRangedFace(chara);
            }

            return false;
        }

        return RangedFaceRightByUid.TryGetValue(chara.uid, out faceRight);
    }

    public static void ClearRangedFace(Chara? chara)
    {
        if (chara is null) {
            return;
        }

        RangedFaceRightByUid.Remove(chara.uid);
    }

    private static Point? ResolveMagicTargetPoint(Chara chara, Card? tc, Point? pos)
    {
        if (tc is not null && tc.pos is not null && !ReferenceEquals(tc, chara)) {
            return tc.pos;
        }

        if (IsUsablePoint(pos, chara)) {
            return pos;
        }

        try {
            Card actTc = Act.TC;
            if (actTc is not null && actTc.pos is not null && !ReferenceEquals(actTc, chara)) {
                return actTc.pos;
            }
        }
        catch {
        }

        try {
            Point actTp = Act.TP;
            if (IsUsablePoint(actTp, chara)) {
                return actTp;
            }
        }
        catch {
        }

        return null;
    }

    private static bool IsUsablePoint(Point? p, Chara chara)
    {
        if (p is null || chara.pos is null) {
            return false;
        }

        try {
            if (!p.IsValid) {
                return false;
            }
        }
        catch {
        }

        return p.x != chara.pos.x || p.z != chara.pos.z;
    }

    // ==================== 14. 主手武器键缓存（含缓存清理） ====================

    // 原版 SKILL.weapon*（与 SourceCategory.Row.skill 对齐）
    private const int SkillSword = 101;

    private const int SkillStaff = 103;

    private const int SkillGun = 105;

    private const int SkillPolearm = 106;

    // combat 主手武器键缓存：Equip/Unequip 时刷新，避免每帧读 body/category
    private static readonly Dictionary<int, string?> MainHandCombatWeaponKeyByUid = new();

    /// <summary>
    /// combat 状态按主手武器拆键：
    /// 持 <c>sword</c> / <c>polearm</c> / <c>staff</c> 时取对应后缀键；
    /// 空手/其它武器为 null，回退无武器的 _acs_combat。按 chara.uid 缓存，Equip/Unequip 时失效。
    /// </summary>
    public static string? GetMainHandCombatWeaponKey(Chara chara)
    {
        if (chara is null) {
            return null;
        }

        int uid = chara.uid;
        if (MainHandCombatWeaponKeyByUid.TryGetValue(uid, out string? cached)) {
            return cached;
        }

        string? key = ComputeMainHandCombatWeaponKey(chara);
        MainHandCombatWeaponKeyByUid[uid] = key;
        return key;
    }

    /// <summary>重新计算并缓存主手武器键（换主手/Equip 后调用）。</summary>
    public static void RefreshMainHandCombatWeaponKey(Chara chara)
    {
        if (chara is null) {
            return;
        }

        MainHandCombatWeaponKeyByUid[chara.uid] = ComputeMainHandCombatWeaponKey(chara);
    }

    /// <summary>使主手武器键缓存失效（卸下/Unequip 后调用）。</summary>
    public static void InvalidateMainHandCombatWeaponKey(Chara chara)
    {
        if (chara is null) {
            return;
        }

        MainHandCombatWeaponKeyByUid.Remove(chara.uid);
    }

    /// <summary>清空全部武器键缓存（ReloadAcs 等用）。</summary>
    public static void ClearMainHandCombatWeaponKeyCache()
    {
        MainHandCombatWeaponKeyByUid.Clear();
    }

    private static string? ComputeMainHandCombatWeaponKey(Chara chara)
    {
        try {
            Thing? w = chara.body?.slotMainHand?.thing;
            if (w is null) {
                return null;
            }

            SourceCategory.Row? cat = w.category;
            if (cat is null) {
                return null;
            }

            // 按技能类型映射武器键
            switch (cat.skill) {
                case SkillSword:
                    return "sword";
                case SkillPolearm:
                    return "polearm";
                case SkillStaff:
                    return "staff";
                // 枪：原版 SKILL.weaponGun(105)。让 _acs_combat.gun 有片可命中；
                // 只影响 combat 的武器细分，range 状态优先于 combat，互不干扰。
                case SkillGun:
                    return "gun";
            }

            // 子技能树节点也归到主武器键（如剑专精下的变体）
            if (cat.IsChildOf("sword")) {
                return "sword";
            }

            if (cat.IsChildOf("polearm")) {
                return "polearm";
            }

            if (cat.IsChildOf("staff")) {
                return "staff";
            }

            if (cat.IsChildOf("gun")) {
                return "gun";
            }
        }
        catch {
            // body / slotMainHand / 分类读取异常时安全回退
        }

        return null;
    }

    /// <summary>清空主手武器键 / 魔法·近战·远程朝向缓存，并把 PC 残留的一次性动作窗口一并清掉（切图 / Reload 用）。</summary>
    public static void ClearHostileScanCache()
    {
        ClearMainHandCombatWeaponKeyCache();
        MagicFaceRightByUid.Clear();
        MeleeFaceRightByUid.Clear();
        RangedFaceRightByUid.Clear();
        LastNpcMoveTime.Clear();

        try {
            var pc = EClass.pc;
            if (pc != null) {
                ClearCombat(pc);
                ClearMelee(pc);
                ClearRanged(pc);
                StopHurt(pc);
                ClearCombatBegin(pc);
            }
        }
        catch {
            // 主菜单
        }
    }

    // ==================== 15. PC 移动判定 ====================

    /// <summary>
    /// 默认粘滞窗口（秒）。0.16 为实测甜点：直线跟队平滑且停步残留最短；
    /// 更大窗口会在真停时“原地空走”（窗口内动画继续播），更小则回退短停抖动。
    /// </summary>
    public const float DefaultNpcMoveHysteresis = 0.16f;

    /// <summary>
    /// NPC 移动粘滞窗口（秒，运行时可用控制台命令 <c>ACS.MoveHysteresis &lt;sec&gt;</c> 调整）。
    /// 快队友跟队时是“冲一小段→停→再冲”的橡皮筋节拍，isMoving 在每次短停时闪 false，
    /// 切 idle 再切回 move 会从第 0 帧重播，短冲每次只见开头 1-2 帧（表现为走走停停/卡顿）。
    /// 这里给 NPC 端补上 PC 端已有的同类粘滞：isMoving 刚变 false 的
    /// <see cref="NpcMoveHysteresis"/> 秒内仍按“移动中”处理，短停被平滑掉；
    /// 真正停稳（超过窗口）才落 idle。纯视觉：不改位移/AI/速度，不影响任何游戏性判定。
    /// </summary>
    public static float NpcMoveHysteresis = DefaultNpcMoveHysteresis;

    /// <summary>NPC 最近一次 isMoving 为 true 的时刻（realtimeSinceStartup，按 uid）。</summary>
    private static readonly Dictionary<int, float> LastNpcMoveTime = new();

    /// <summary>
    /// 是否应播 move ACS。PC 走轴/寻路粘滞；NPC 用 isMoving + 短停粘滞。
    /// </summary>
    public static bool IsMoving(Chara chara)
    {
        if (chara is null) {
            return false;
        }

        if (chara.IsPC) {
            return IsPcMoving(chara);
        }

        if (chara.renderer is CharaRenderer { IsMoving: true }) {
            LastNpcMoveTime[chara.uid] = Time.realtimeSinceStartup;
            return true;
        }

        // 短停粘滞：isMoving 刚变 false 不久（跟队冲-停节拍 / 格子衔接抖动）
        // 仍保持 move，避免每段冲刺都从第 0 帧重播（视觉上“只走 1-2 帧就站住”）。
        if (LastNpcMoveTime.TryGetValue(chara.uid, out float lastMove)
            && Time.realtimeSinceStartup - lastMove <= NpcMoveHysteresis) {
            return true;
        }

        return false;
    }

    /// <summary>
    /// PC 是否应播 move ACS。
    /// 仅看 CharaRenderer.isMoving 会在格子衔接瞬间变 false，长按 WASD 会闪 idle。
    /// 近点/按住：GoalManualMove；键位：EInput.axis（勿 ConvertAxis）。
    /// 远点 AI_Goto：目标未到达就保持 move（跨格 repath 时 path.HasPath 会空一拍，
    /// 不能只靠 HasPath；也绝不能 ai is AI_Goto 一律 true——到站后 AI 换掉前会粘 move）。
    /// 不要用 idleTimer / 裸 nextMove / 裸 path：停步后残留会一直播 move。
    /// </summary>
    public static bool IsPcMoving(Chara chara)
    {
        if (chara.renderer is CharaRenderer cr && cr.IsMoving) {
            return true;
        }

        if (chara.ai is GoalManualMove) {
            return true;
        }

        // 格子衔接时 isMoving/AI 可能瞬时 false，轴仍非零则保持 move
        if (EInput.axis != Vector2.zero) {
            return true;
        }

        // 远点：AI_Goto 且尚未到站 = 寻路/迈步/repath 全过程。
        // 到站后 IsDestinationReached 为 true，即使 ai 尚未换掉也不再播 move。
        if (chara.ai is AI_Goto gotoAi) {
            try {
                if (!gotoAi.IsDestinationReached()) {
                    return true;
                }
            }
            catch {
                // 主菜单 / dest 未就绪
            }

            // 极少：到站判定异常时仍用有效 path 兜底（仍限制在 AI_Goto 内，避免残留 path 粘死）
            try {
                PathProgress path = chara.path;
                if (path is not null
                    && path.HasPath
                    && path.nodes is not null
                    && path.nodeIndex >= 0
                    && path.nodeIndex < path.nodes.Count
                    && !path.IsDestinationReached(chara.pos)) {
                    return true;
                }
            }
            catch {
                // 主菜单 / 地图未就绪
            }
        }

        return false;
    }

    // ==================== 16. 工具函数：特殊前缀（override / snow / married） ====================

    /// <summary>
    /// 特殊状态前缀优先级：手动 override > 雪地 > 已婚
    /// </summary>
    public static string? GetPrefix(Chara chara, bool snow = false)
    {
        if (chara.mapStr.TryGetValue("acs_override", out string overrideClip)) {
            return overrideClip;
        }

        if (snow) {
            return "snow";
        }

        if (chara.IsMarried) {
            return "married";
        }

        return null;
    }

    // ==================== 17. 活动：AI 意图 → _acs_ai.<动作> ====================

    /// <summary>
    /// 有独立动画的长动作：AI 类名去掉 <c>AI_</c>、小写之后就是后缀段
    /// （<c>AI_Cook</c> → <c>_acs_ai.cook</c>）。
    ///
    /// <b>为什么不收全部 53 个 AI</b>：多数是移动 / 战斗 / 目标选择这类短指令
    /// （<c>AI_Goto</c>、<c>AI_TargetCard</c>、<c>AI_TargetThing</c>…），它们要么已被
    /// move / combat 覆盖，要么看着跟 idle 没区别。这里只挑「站着做、看得出来」的动作。
    /// 要加新动作：素材名对应上就往这个表里加一个词，只改这一处。
    /// </summary>
    private static readonly HashSet<string> ActivityNames = new(StringComparer.Ordinal) {
        "cook", "read", "pray", "fish", "farm", "clean", "drink", "craft",
        "deconstruct", "meditate", "dance", "playmusic", "paint", "practice",
        "massage", "shear", "tendanimal", "water", "pryopen", "openlock",
        "mofu", "shopping",
    };

    /// <summary>
    /// AI 类型 → 状态名（<c>ai.cook</c>）；null = 不算活动。
    /// Type 是常驻对象，缓存之后这条路径<b>每帧零分配</b>（不能每帧 ToString/ToLower）。
    /// </summary>
    private static readonly Dictionary<Type, string?> ActivityByAiType = new();

    /// <summary>
    /// 当前 AI 对应的状态名（<c>ai.xxx</c>），不是活动返回 null。
    /// 每帧每角色都会调用，所以：类型缓存 + 预拼好的状态串，不做字符串拼接。
    /// </summary>
    public static string? GetActivityState(Chara chara)
    {
        if (chara is null) {
            return null;
        }

        try {
            var ai = chara.ai;
            if (ai is null) {
                return null;
            }

            Type type = ai.GetType();
            if (ActivityByAiType.TryGetValue(type, out string? cached)) {
                return cached;
            }

            string? state = ResolveActivityState(type);
            ActivityByAiType[type] = state;
            return state;
        }
        catch (Exception) {
            // 半初始化 / AI 切换窗口：当作没有活动，本帧落 idle
            return null;
        }
    }

    private static string? ResolveActivityState(Type type)
    {
        const string AiPrefix = "AI_";
        string name = type.Name;
        if (name.Length <= AiPrefix.Length
            || !name.StartsWith(AiPrefix, StringComparison.Ordinal)) {
            return null;
        }

        string shortName = name.Substring(AiPrefix.Length).ToLowerInvariant();
        return ActivityNames.Contains(shortName) ? "ai." + shortName : null;
    }
}
