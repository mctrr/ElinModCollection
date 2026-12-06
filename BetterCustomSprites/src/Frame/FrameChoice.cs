using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ACS.API;
using ACS.Skin;

namespace ACS.Frame;

/// <summary>
/// 解析 ACS 文件名格式：_acs_{name}#{interval}_{begin}-{end}[@{scaleTex}]
/// 例：_acs_idle#66_0-3 → name=idle, 帧间隔 66ms, 帧 0..3
///      _acs_idle#41_0-31@400 → 同上，但渲染 PPU=400（图放大 4 倍，世界尺寸不变）
///
/// @N 是「贴图密度」标注：贴图放大了几倍就写几倍 PPU（100=1x，400=4x），
/// 让高分辨率图在游戏里占据与 1x 完全相同的世界尺寸（对齐 nightly 的 scaleTex 语义）。
/// 这是「文件名 → 结构化数据」的工具类；真正选哪一段播放见 <see cref="FrameChoice"/>。
/// </summary>
public class AcsClip(string name, int interval, int begin, int end, int scaleTex = 100)
{
    /// <summary>
    /// Compiled 正则：只编译一次，多次 Match 更快。
    /// (?&lt;name&gt;...) 是命名捕获组，后面用 Groups["name"] 取。
    /// </summary>
    private static readonly Regex _acsFormat = new(
        @"^_acs_(?<name>[^#]+)#(?<interval>\d+)_(?<begin>\d+)-(?<end>\d+)(?:@(?<scaleTex>\d+))?$",
        RegexOptions.Compiled);

    public readonly int Begin = begin;
    public readonly int End = end;
    public readonly int Interval = interval;
    public readonly string Name = name;

    /// <summary>渲染 PPU（像素/世界单位）；文件名 @N 标注，缺省 100（=1x）。</summary>
    public readonly int ScaleTex = scaleTex > 0 ? scaleTex : 100;

    /// <summary>包含两端的帧数，例如 0-3 → 4 帧。</summary>
    public int Length => End - Begin + 1;

    /// <summary>解析失败返回 null（格式不符）。</summary>
    public static AcsClip? CreateFromFormat(string format)
    {
        var match = _acsFormat.Match(format);
        if (!match.Success) {
            return null;
        }

        // TryParse 失败时给合理默认，避免坏文件名直接崩
        if (!int.TryParse(match.Groups["interval"].Value, out var interval)) {
            interval = 66;
        }

        if (!int.TryParse(match.Groups["begin"].Value, out var begin)) {
            begin = 0;
        }

        if (!int.TryParse(match.Groups["end"].Value, out var end)) {
            end = begin;
        }

        int scaleTex = 100;
        var scaleGroup = match.Groups["scaleTex"];
        if (scaleGroup.Success
            && int.TryParse(scaleGroup.Value, out var parsed)
            && parsed > 0) {
            scaleTex = parsed;
        }

        return new(match.Groups["name"].Value, interval, begin, end, scaleTex);
    }
}

/// <summary>
/// 从角色的 suffixes 字典里，选出当前应播放的 ACS <see cref="SpriteData"/>。
///
/// 热路径优化：常用键（idle/move/combat/… 以及 snow.* / married.*）全部是 const 字符串，
/// 避免 $"_acs_{state}" 这类每帧插值分配。
/// 自定义 override 前缀仍会拼接一次（少见路径）。
/// </summary>
public static class FrameChoice
{
    /// <summary>
    /// 内部占位后缀：用来标记「这个 replacer 已走 ACS 规范化」，
    /// 本身不是可播放 clip（Value 常为 null）。查询真实 clip 时要忽略它。
    /// </summary>
    public const string ReservedSuffix = "__acs_internal_reserved__";

    // ----- 基础状态键（无前缀）-----
    private const string KeyIdle = "_acs_idle";
    private const string KeySleep = "_acs_sleep";
    private const string KeyMove = "_acs_move";
    private const string KeyCombat = "_acs_combat";
    private const string KeyCombatBegin = "_acs_combat_begin";
    private const string KeyCombatSword = "_acs_combat.sword";
    private const string KeyCombatPolearm = "_acs_combat.polearm";
    private const string KeyCombatStaff = "_acs_combat.staff";
    private const string KeyCombatGun = "_acs_combat.gun";
    private const string KeyWet = "_acs_wet";
    private const string KeyDrunk = "_acs_drunk";
    private const string KeyConfused = "_acs_confused";
    private const string KeyBlind = "_acs_blind";
    private const string KeyGreet = "_acs_greet";
    private const string KeyGreet1 = "_acs_greet1";
    private const string KeyGreet2 = "_acs_greet2";
    private const string KeyGreet3 = "_acs_greet3";
    private const string KeyGreet4 = "_acs_greet4";
    private const string KeyEat = "_acs_eat";
    private const string KeyMagic = "_acs_magic";
    private const string KeyMelee = "_acs_melee";
    private const string KeyRanged = "_acs_range";
    private const string KeyAtk = "_acs_atk";
    // atk 也吃主手武器细分：_acs_atk.gun = 「枪的通用攻击片」。
    // 作者不用写 combat.gun.atk.gun 这种嵌套 —— 武器是修饰维度，由主手自动带出。
    private const string KeyAtkSword = "_acs_atk.sword";
    private const string KeyAtkPolearm = "_acs_atk.polearm";
    private const string KeyAtkStaff = "_acs_atk.staff";
    private const string KeyAtkGun = "_acs_atk.gun";
    private const string KeyCmove = "_acs_cmove";
    private const string KeyHurt = "_acs_hurt";
    private const string KeyRevive = "_acs_revive";
    private const string KeyEmote = "_acs_emote";

    // ----- snow 前缀 -----
    private const string KeySnow = "_acs_snow";
    private const string KeySnowIdle = "_acs_snow.idle";
    private const string KeySnowMove = "_acs_snow.move";
    private const string KeySnowCombat = "_acs_snow.combat";
    private const string KeySnowCombatSword = "_acs_snow.combat.sword";
    private const string KeySnowCombatPolearm = "_acs_snow.combat.polearm";
    private const string KeySnowCombatStaff = "_acs_snow.combat.staff";
    private const string KeySnowCombatGun = "_acs_snow.combat.gun";
    private const string KeySnowWet = "_acs_snow.wet";
    private const string KeySnowDrunk = "_acs_snow.drunk";
    private const string KeySnowConfused = "_acs_snow.confused";
    private const string KeySnowBlind = "_acs_snow.blind";
    private const string KeySnowGreet = "_acs_snow.greet";
    private const string KeySnowGreet1 = "_acs_snow.greet1";
    private const string KeySnowGreet2 = "_acs_snow.greet2";
    private const string KeySnowGreet3 = "_acs_snow.greet3";
    private const string KeySnowGreet4 = "_acs_snow.greet4";
    private const string KeySnowEat = "_acs_snow.eat";
    private const string KeySnowMagic = "_acs_snow.magic";
    private const string KeySnowMelee = "_acs_snow.melee";
    private const string KeySnowRanged = "_acs_snow.range";
    private const string KeySnowAtkSword = "_acs_snow.atk.sword";
    private const string KeySnowAtkPolearm = "_acs_snow.atk.polearm";
    private const string KeySnowAtkStaff = "_acs_snow.atk.staff";
    private const string KeySnowAtkGun = "_acs_snow.atk.gun";
    private const string KeySnowCmove = "_acs_snow.cmove";
    private const string KeySnowHurt = "_acs_snow.hurt";
    private const string KeySnowRevive = "_acs_snow.revive";
    private const string KeySnowEmote = "_acs_snow.emote";

    // ----- married 前缀 -----
    private const string KeyMarried = "_acs_married";
    private const string KeyMarriedIdle = "_acs_married.idle";
    private const string KeyMarriedMove = "_acs_married.move";
    private const string KeyMarriedCombat = "_acs_married.combat";
    private const string KeyMarriedCombatSword = "_acs_married.combat.sword";
    private const string KeyMarriedCombatPolearm = "_acs_married.combat.polearm";
    private const string KeyMarriedCombatStaff = "_acs_married.combat.staff";
    private const string KeyMarriedCombatGun = "_acs_married.combat.gun";
    private const string KeyMarriedWet = "_acs_married.wet";
    private const string KeyMarriedDrunk = "_acs_married.drunk";
    private const string KeyMarriedConfused = "_acs_married.confused";
    private const string KeyMarriedBlind = "_acs_married.blind";
    private const string KeyMarriedGreet = "_acs_married.greet";
    private const string KeyMarriedGreet1 = "_acs_married.greet1";
    private const string KeyMarriedGreet2 = "_acs_married.greet2";
    private const string KeyMarriedGreet3 = "_acs_married.greet3";
    private const string KeyMarriedGreet4 = "_acs_married.greet4";
    private const string KeyMarriedEat = "_acs_married.eat";
    private const string KeyMarriedMagic = "_acs_married.magic";
    private const string KeyMarriedMelee = "_acs_married.melee";
    private const string KeyMarriedRanged = "_acs_married.range";
    private const string KeyMarriedAtkSword = "_acs_married.atk.sword";
    private const string KeyMarriedAtkPolearm = "_acs_married.atk.polearm";
    private const string KeyMarriedAtkStaff = "_acs_married.atk.staff";
    private const string KeyMarriedAtkGun = "_acs_married.atk.gun";
    private const string KeyMarriedCmove = "_acs_married.cmove";
    private const string KeyMarriedHurt = "_acs_married.hurt";
    private const string KeyMarriedRevive = "_acs_married.revive";
    private const string KeyMarriedEmote = "_acs_married.emote";

    /// <summary>便捷重载：从角色当前皮肤的 suffixes 取片。</summary>
    public static SpriteData? GetAcsClip(this Chara chara, bool snow = false)
    {
        var suffixes = SkinIndex.ResolveSuffixes(chara);
        if (suffixes is null) {
            return null;
        }

        return GetAcsClip(chara, snow, suffixes);
    }

    /// <summary>
    /// 从指定 suffixes 查找 ACS 片段（PC 的 Package Skin 与种族字典可能不同）。
    ///
    /// 查找顺序（简化）：
    /// 1) combat：_acs_{prefix}.combat.{weapon} → _acs_{prefix}.combat → 无前缀同序
    ///    weapon 仅 sword/polearm/staff/gun（主手）；单套战斗动画只用 _acs_combat
    /// 1a) combat_begin：进入战斗的一次性起手，先于 magic/melee/range/combat；
    ///    缺片时清标记直接落 combat（不回 idle）
    /// 1b) magic：施法窗口（优先级高于 combat）先取 _acs_{prefix}.magic，
    ///    缺片时按 combat 选片回退
    /// 1c) melee：近战窗口（低于 magic、高于 combat）先取 _acs_{prefix}.melee，
    ///    缺片时按 combat 选片回退
    /// 1d) range：远程窗口先取 _acs_{prefix}.range，缺片回退通用 atk，再落 combat
    /// 1f) atk 回退（magic/melee/range 共用）：按主手武器先取 _acs_{prefix}.atk.{weapon}，
    ///     缺片回退 _acs_{prefix}.atk → 无前缀同序；武器是修饰维度，扁平命名（_acs_atk.gun）
    /// 1e) cmove：战斗中移动先取 _acs_{prefix}.cmove，缺片依次回退 move → combat
    /// 2) 其它状态：_acs_{prefix}.{state}
    /// 3) 仅当 state==idle 时，才允许旧式通用片 _acs_{prefix}
    /// 4) 再找无前缀 _acs_{state}（acs_override 前缀不走这一步，避免缺 move 时播原皮行走）
    /// 5) greet / greetN / revive / emote 找不到 → 清一次性标记并重新解析
    /// 6) 其它非 idle 找不到 → 回退 idle（当前皮），绝不回落原皮
    /// </summary>
    public static SpriteData? GetAcsClip(this Chara chara, bool snow, Dictionary<string, SpriteData> suffixes)
    {
        string state = PlayState.GetState(chara);
        string? prefix = PlayState.GetPrefix(chara, snow);
        // snow/married 是状态修饰；acs_override 是整套换肤，缺片只能回当前前缀 idle
        bool lockToPrefix = prefix != null && prefix != "snow" && prefix != "married";

        // 主手武器键：combat 选片与 magic/melee/range → atk 回退共用（按 uid 缓存，空手为 null）。
        // 放在这里算一次，避免三个攻击分支各算一遍。
        string? weaponKey = PlayState.GetMainHandCombatWeaponKey(chara);

        // dead 只认无前缀的 _acs_dead / _acs_die（与 PlayState.IsDeadState 同一判据）。
        // 尸体姿态不该跟着 snow / married / override 差分走 —— 那套是给活人动作准备的，
        // 跟着走会出现「状态判成 dead、却选不到片 → 每帧回退 idle」的抖动。
        // 有 dead 片就用它（播一遍 → 定格末帧，玩家尸体）；只有 die 片则继续用 die，
        // 此时 clip 没变、早已在末帧，渲染端第一帧就判定格（停在倒地动作的最后一帧）。
        if (state == "dead") {
            if (suffixes.TryGetValue(PlayState.DeadKey, out var deadClip) && deadClip is not null) {
                return deadClip;
            }

            if (suffixes.TryGetValue(PlayState.DieKey, out var dieClip) && dieClip is not null) {
                return dieClip;
            }

            state = "idle";
        }

        // magic 低于 revive/emote/hurt，高于 melee/combat；缺专属片时回退通用 atk，再按 combat 选片回退
        if (state == "magic") {
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "magic", out var prefixedMagic)) {
                return prefixedMagic;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyMagic, out var baseMagic)) {
                return baseMagic;
            }

            // 缺 magic 专属片：先试通用攻击片 atk（魔法也是攻击），再落 combat
            if (TryGetAtk(suffixes, prefix, lockToPrefix, weaponKey, out var magicAtk)) {
                return magicAtk;
            }

            state = "combat";
        }

        // melee 低于 magic、高于 combat；缺专属片时回退通用 atk，再按 combat 选片回退
        if (state == "melee") {
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "melee", out var prefixedMelee)) {
                return prefixedMelee;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyMelee, out var baseMelee)) {
                return baseMelee;
            }

            // 缺 melee 专属片：先试通用攻击片 atk（挥砍也是攻击），再落 combat
            if (TryGetAtk(suffixes, prefix, lockToPrefix, weaponKey, out var meleeAtk)) {
                return meleeAtk;
            }

            state = "combat";
        }

        if (state == "range") {
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "range", out var prefixedRanged)) {
                return prefixedRanged;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyRanged, out var baseRanged)) {
                return baseRanged;
            }

            // 缺 range 专属片：先试通用攻击片 atk（远程射击也是攻击），再落 combat。
            // 与 magic / melee 的回退顺序保持一致 —— 之前 range 漏了这一层，
            // 导致只做了 _acs_atk 的皮肤用枪时完全没有攻击动作。
            if (TryGetAtk(suffixes, prefix, lockToPrefix, weaponKey, out var rangedAtk)) {
                return rangedAtk;
            }

            state = "combat";
        }

        if (state == "cmove") {
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "cmove", out var prefixedCmove)) {
                return prefixedCmove;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyCmove, out var baseCmove)) {
                return baseCmove;
            }

            // 缺 cmove 片：优先用 move 替代（战斗中移动仍是移动，步态比静止 combat 合理）。
            // 与 cmove 同规则：先试前缀专属片，再试无前缀通用片。
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "move", out var prefixedMove)) {
                return prefixedMove;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyMove, out var baseMove)) {
                return baseMove;
            }

            // move 也没有 → 落 combat（持械姿态兜底，保证战斗中不空片）
            state = "combat";
        }

        // combat_begin：进入战斗的一次性起手，播完一轮由 TryFinishOneShot 清除。
        // 缺片时清标记直接落 combat —— 不能走通用的「非 idle 缺片回 idle」兜底，
        // 否则没做起手的皮肤会在进战斗瞬间掉回待机。
        if (state == "combat_begin") {
            if (prefix != null
                && TryGetPrefixed(suffixes, prefix, "combat_begin", out var prefixedBegin)) {
                return prefixedBegin;
            }

            if (!lockToPrefix && suffixes.TryGetValue(KeyCombatBegin, out var baseBegin)) {
                return baseBegin;
            }

            // 只清播放标记、保留 seen：本次战斗不再重播，也不会每帧重跑这段选片
            PlayState.StopCombatBegin(chara);
            state = "combat";
        }

        if (prefix != null) {
            if (state == "combat") {
                if (TryGetCombat(suffixes, prefix, weaponKey, out var prefixedCombat)) {
                    return prefixedCombat;
                }
            }
            else if (TryGetPrefixed(suffixes, prefix, state, out var prefixedState)) {
                return prefixedState;
            }

            // 旧资源只有 _acs_snow 没有 _acs_snow.idle 时，仅 idle 可回退到通用前缀片
            if (state == "idle" && TryGetPrefixGeneric(suffixes, prefix, out var prefixGeneric)) {
                return prefixGeneric;
            }
        }

        // override 前缀缺片：不要拿无前缀 _acs_move/_acs_combat（那是原皮）
        if (!lockToPrefix) {
            if (state == "combat") {
                if (TryGetCombat(suffixes, prefix: null, weaponKey, out var baseCombat)) {
                    return baseCombat;
                }
            }
            else if (suffixes.TryGetValue(StateKey(state), out var baseState)) {
                return baseState;
            }
        }

        // greet / greetN 无资源：停掉问候，递归一次走非 greet 状态
        // PC emote may lock greet / greetN; missing clip must stop emote, not greet.
        if (PlayState.IsEmoteActive(chara)
            && PlayState.IsEmoteClipState(state)) {
            PlayState.StopEmote(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        if (state == "greet" || state.StartsWith("greet")) {
            PlayState.StopGreet(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        // revive 无资源：停掉复活动作，递归一次走其它状态
        if (state == "revive") {
            PlayState.StopRevive(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        if (state == "hurt") {
            PlayState.StopHurt(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        // die 缺片：清标记直接走 idle —— 尸体的躺姿由 ApplyDeadOrSleepPose 负责，
        // 不能落到「非 idle 缺片回 idle」那条通用兜底上（否则每帧都会重试一次 die）。
        if (state == "die") {
            PlayState.StopDie(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        // emote / emote.* missing: stop one-shot and resolve again
        if (PlayState.IsEmoteState(state)) {
            PlayState.StopEmote(chara);
            return GetAcsClip(chara, snow, suffixes);
        }

        // 非 idle 缺专属片 → 回退 idle（含前缀 idle）
        if (state != "idle") {
            if (prefix != null) {
                if (TryGetPrefixed(suffixes, prefix, "idle", out var prefixedIdle)) {
                    return prefixedIdle;
                }

                if (TryGetPrefixGeneric(suffixes, prefix, out var prefixAsIdle)) {
                    return prefixAsIdle;
                }
            }

            if (suffixes.TryGetValue(KeyIdle, out var idleClip)) {
                return idleClip;
            }
        }

        return null;
    }

    /// <summary>外部 API：强制使用某 override 前缀（写入 mapStr）。</summary>
    public static void PlayAcsClip(this Card owner, string clipName)
    {
        owner.mapStr.Set("acs_override", clipName);
    }

    /// <summary>外部 API：取消 override。</summary>
    public static void StopAcsClip(this Card owner)
    {
        owner.mapStr.Remove("acs_override");
    }

    /// <summary>
    /// combat 选片：专用武器键 → 通用 combat。
    /// 单套战斗动画只放 <c>_acs_combat</c>；多武器再加 <c>_acs_combat.sword</c> 等。
    /// </summary>
    private static bool TryGetCombat(
        Dictionary<string, SpriteData> suffixes,
        string? prefix,
        string? weaponKey,
        out SpriteData? data)
    {
        if (weaponKey != null) {
            if (TryGetCombatWeapon(suffixes, prefix, weaponKey, out data)) {
                return true;
            }
        }

        if (prefix != null) {
            return TryGetPrefixed(suffixes, prefix, "combat", out data);
        }

        return suffixes.TryGetValue(KeyCombat, out data);
    }

    private static bool TryGetCombatWeapon(
        Dictionary<string, SpriteData> suffixes,
        string? prefix,
        string weaponKey,
        out SpriteData? data)
    {
        if (prefix == null) {
            return suffixes.TryGetValue(CombatWeaponKey(weaponKey), out data);
        }

        if (prefix == "snow") {
            return suffixes.TryGetValue(SnowCombatWeaponKey(weaponKey), out data);
        }

        if (prefix == "married") {
            return suffixes.TryGetValue(MarriedCombatWeaponKey(weaponKey), out data);
        }

        // 自定义 override：_acs_{prefix}.combat.{weapon}
        return suffixes.TryGetValue("_acs_" + prefix + ".combat." + weaponKey, out data);
    }

    /// <summary>
    /// 通用攻击片 atk：magic/melee/range 缺专属片时的共享回退。
    /// 同其余状态：先试前缀专属片（snow/married/自定义 override），再试无前缀通用片。
    ///
    /// 武器修饰：主手武器是 sword/polearm/staff/gun 时先试 <c>atk.{weapon}</c>，
    /// 没有该武器片才回退普通 <c>atk</c>。武器是修饰维度，作者只需写扁平的
    /// <c>_acs_atk.gun</c>，不用写 combat.gun.atk.gun 那种嵌套名。
    /// </summary>
    private static bool TryGetAtk(
        Dictionary<string, SpriteData> suffixes,
        string? prefix,
        bool lockToPrefix,
        string? weaponKey,
        out SpriteData? data)
    {
        if (prefix != null) {
            if (weaponKey != null && TryGetAtkWeapon(suffixes, prefix, weaponKey, out data)) {
                return true;
            }

            if (TryGetPrefixed(suffixes, prefix, "atk", out data)) {
                return true;
            }
        }

        if (!lockToPrefix) {
            if (weaponKey != null && suffixes.TryGetValue(AtkWeaponKey(weaponKey), out data)) {
                return true;
            }

            if (suffixes.TryGetValue(KeyAtk, out data)) {
                return true;
            }
        }

        data = null;
        return false;
    }

    private static bool TryGetAtkWeapon(
        Dictionary<string, SpriteData> suffixes,
        string? prefix,
        string weaponKey,
        out SpriteData? data)
    {
        if (prefix == null) {
            return suffixes.TryGetValue(AtkWeaponKey(weaponKey), out data);
        }

        if (prefix == "snow") {
            return suffixes.TryGetValue(SnowAtkWeaponKey(weaponKey), out data);
        }

        if (prefix == "married") {
            return suffixes.TryGetValue(MarriedAtkWeaponKey(weaponKey), out data);
        }

        // 自定义 override：_acs_{prefix}.atk.{weapon}
        return suffixes.TryGetValue("_acs_" + prefix + ".atk." + weaponKey, out data);
    }

    private static string AtkWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeyAtkSword,
            "polearm" => KeyAtkPolearm,
            "staff" => KeyAtkStaff,
            "gun" => KeyAtkGun,
            _ => KeyAtk,
        };

    private static string SnowAtkWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeySnowAtkSword,
            "polearm" => KeySnowAtkPolearm,
            "staff" => KeySnowAtkStaff,
            "gun" => KeySnowAtkGun,
            _ => "_acs_snow.atk",
        };

    private static string MarriedAtkWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeyMarriedAtkSword,
            "polearm" => KeyMarriedAtkPolearm,
            "staff" => KeyMarriedAtkStaff,
            "gun" => KeyMarriedAtkGun,
            _ => "_acs_married.atk",
        };

    private static string CombatWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeyCombatSword,
            "polearm" => KeyCombatPolearm,
            "staff" => KeyCombatStaff,
            "gun" => KeyCombatGun,
            _ => KeyCombat,
        };

    private static string SnowCombatWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeySnowCombatSword,
            "polearm" => KeySnowCombatPolearm,
            "staff" => KeySnowCombatStaff,
            "gun" => KeySnowCombatGun,
            _ => KeySnowCombat,
        };

    private static string MarriedCombatWeaponKey(string weaponKey)
        => weaponKey switch {
            "sword" => KeyMarriedCombatSword,
            "polearm" => KeyMarriedCombatPolearm,
            "staff" => KeyMarriedCombatStaff,
            "gun" => KeyMarriedCombatGun,
            _ => KeyMarriedCombat,
        };

    /// <summary>状态名 → 预建键；未知状态才拼接（极少走）。</summary>
    private static string StateKey(string state)
        => state switch {
            "idle" => KeyIdle,
            "sleep" => KeySleep,
            "move" => KeyMove,
            "combat" => KeyCombat,
            "combat_begin" => KeyCombatBegin,
            "wet" => KeyWet,
            "drunk" => KeyDrunk,
            "confused" => KeyConfused,
            "blind" => KeyBlind,
            "greet" => KeyGreet,
            "greet1" => KeyGreet1,
            "greet2" => KeyGreet2,
            "greet3" => KeyGreet3,
            "greet4" => KeyGreet4,
            "eat" => KeyEat,
            "magic" => KeyMagic,
            "melee" => KeyMelee,
            "range" => KeyRanged,
            "cmove" => KeyCmove,
            "hurt" => KeyHurt,
            "revive" => KeyRevive,
            "emote" => KeyEmote,
            _ => "_acs_" + state,
        };

    /// <summary>旧式「仅前缀」片：_acs_snow / _acs_married / _acs_{custom}。</summary>
    private static bool TryGetPrefixGeneric(
        Dictionary<string, SpriteData> suffixes,
        string prefix,
        out SpriteData? data)
    {
        if (prefix == "snow") {
            return suffixes.TryGetValue(KeySnow, out data);
        }

        if (prefix == "married") {
            return suffixes.TryGetValue(KeyMarried, out data);
        }

        return suffixes.TryGetValue("_acs_" + prefix, out data);
    }

    /// <summary>前缀 + 状态：_acs_snow.combat 等。</summary>
    private static bool TryGetPrefixed(
        Dictionary<string, SpriteData> suffixes,
        string prefix,
        string state,
        out SpriteData? data)
    {
        if (prefix == "snow") {
            return suffixes.TryGetValue(SnowStateKey(state), out data);
        }

        if (prefix == "married") {
            return suffixes.TryGetValue(MarriedStateKey(state), out data);
        }

        // 自定义 override：热路径外，允许一次字符串拼接
        return suffixes.TryGetValue("_acs_" + prefix + "." + state, out data);
    }

    private static string SnowStateKey(string state)
        => state switch {
            "idle" => KeySnowIdle,
            "move" => KeySnowMove,
            "combat" => KeySnowCombat,
            "wet" => KeySnowWet,
            "drunk" => KeySnowDrunk,
            "confused" => KeySnowConfused,
            "blind" => KeySnowBlind,
            "greet" => KeySnowGreet,
            "greet1" => KeySnowGreet1,
            "greet2" => KeySnowGreet2,
            "greet3" => KeySnowGreet3,
            "greet4" => KeySnowGreet4,
            "eat" => KeySnowEat,
            "magic" => KeySnowMagic,
            "melee" => KeySnowMelee,
            "range" => KeySnowRanged,
            "cmove" => KeySnowCmove,
            "hurt" => KeySnowHurt,
            "revive" => KeySnowRevive,
            "emote" => KeySnowEmote,
            _ => "_acs_snow." + state,
        };

    private static string MarriedStateKey(string state)
        => state switch {
            "idle" => KeyMarriedIdle,
            "move" => KeyMarriedMove,
            "combat" => KeyMarriedCombat,
            "wet" => KeyMarriedWet,
            "drunk" => KeyMarriedDrunk,
            "confused" => KeyMarriedConfused,
            "blind" => KeyMarriedBlind,
            "greet" => KeyMarriedGreet,
            "greet1" => KeyMarriedGreet1,
            "greet2" => KeyMarriedGreet2,
            "greet3" => KeyMarriedGreet3,
            "greet4" => KeyMarriedGreet4,
            "eat" => KeyMarriedEat,
            "magic" => KeyMarriedMagic,
            "melee" => KeyMarriedMelee,
            "range" => KeyMarriedRanged,
            "cmove" => KeyMarriedCmove,
            "hurt" => KeyMarriedHurt,
            "revive" => KeyMarriedRevive,
            "emote" => KeyMarriedEmote,
            _ => "_acs_married." + state,
        };

}
