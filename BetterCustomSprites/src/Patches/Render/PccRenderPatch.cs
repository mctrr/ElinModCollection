using System;
using System.Collections.Generic;
using ACS.API;
using ACS.Frame;
using ACS.Skin;
using HarmonyLib;
using UnityEngine;

namespace ACS.Patches;

/// <summary>
/// 为主角（PCC 系统）提供动态贴图支持。
/// 在 CharaActorPCC.OnRender 结束后用 ACS 帧覆盖 sr.sprite；
/// 隐藏 PCC 武器 tile overlay，但保留/重绘真实手持物，使其叠在 ACS 前面。
/// </summary>
[HarmonyPatch]
internal class PccRenderPatch
{
    // 临时把 temp 设为 -1，跳过原版 OnRender 的主/副手绘制（含战斗武器 tile）
    //
    // 保护现场按 actor 记账 + 深度计数。以前是三个静态字段（左/右/已保存标志）加一个静态
    // _org，只能撑一层：一次 PCC 渲染里若嵌套渲染了同一个或另一个 PCC（骑乘、别的 mod 在
    // OnRender 里画人），第二层会覆盖第一层保存的原值，恢复后 temp 残留 -1 ——
    // 该角色从此不再画武器，而且最终只在别处表现为「手里东西没了」，极难定位。
    private struct SavedState
    {
        internal int TempLeft;
        internal int TempRight;
        internal int Depth;
        internal Vector3 Org;
    }

    private static readonly Dictionary<int, SavedState> SavedByActor = new();

    // 23.359.0 把 spriteTimer / spriteIndex 改成 public，直接访问在这版上没问题；
    // 但旧本体（&lt; 23.359.0）里这两个字段仍是 private，直访会 FieldAccessException。
    // FieldRefAccess 用 skipVisibility 的动态方法，两版都能用 —— 这是兼容旧本体的代价，
    // 不是「没清理干净」。
    private static readonly AccessTools.FieldRef<CardActor, float> SpriteTimerRef =
        AccessTools.FieldRefAccess<CardActor, float>("spriteTimer");

    private static readonly AccessTools.FieldRef<CardActor, int> SpriteIndexRef =
        AccessTools.FieldRefAccess<CardActor, int>("spriteIndex");

    // 按 actor 分状态推进帧，避免多 PCC 共享 _sharedTimer 串帧
    // 逐帧推进状态机在 ClipClock.State（见 ClipClock.cs），23.359.0 起只服务 PC 路径；
    // 这里只留“actor.InstanceID → 状态”的字典，键与清理入口 ClearRuntimeCaches 不变。
    private static readonly Dictionary<int, ClipClock.State> FrameByActor = new Dictionary<int, ClipClock.State>();

    // 按 actor 实例分别记左右朝向；禁止全局共享（NPC 会污染 PC 的 W/S）
    private static readonly Dictionary<int, bool> FlipByActor = new Dictionary<int, bool>();

    /// <summary>控制台重载：清帧推进、朝向粘滞与 temp 保护现场，避免旧 clip 索引 / 残留 -1。</summary>
    internal static void ClearRuntimeCaches()
    {
        FrameByActor.Clear();
        FlipByActor.Clear();
        SavedByActor.Clear();
    }

    // ── temp 篡改的兼容性设计 ──────────────────────────────────────────────
    // 为了跳过原版 OnRender 的武器 tile / 装备手持绘制，需要让原版方法体读到
    // tempLeft/tempRight == -1（原版 switch 的 case -1 就是"不画"）。
    // 但直接改 pcc.data.temp 会污染"同样 patch CharaActorPCC.OnRender"的其它 mod：
    // 它们在 BCS 之后执行的 prefix / postfix 会看到被篡改的 -1（例如亚瑟动画模型
    // MountedNativeRiderEquipmentPatch 读 temp 画骑乘装备 → 走错分支 NRE）。
    // 因此把篡改窗口压到最小：prefix 用 Priority.Last 最后一个执行（其它 mod 的
    // prefix 先跑、看到原始值），postfix 用 Priority.First 第一个恢复（其它 mod 的
    // postfix 后跑、也看到原始值），中间只有原版方法体处于 -1 窗口。
    // 另加 finalizer 兜底：原版 / 其它 patch 抛异常时 postfix 不执行，若没有兜底
    // 恢复 temp 会永久残留 -1（该角色从此不再画武器）。
    [HarmonyPrefix]
    [HarmonyPriority(Priority.Last)]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.OnRender))]
    internal static void OnPccRenderPrefix(CharaActorPCC __instance)
    {
        if (!ShouldUseAcsOverlay(__instance) || __instance.pcc?.data is null) {
            return;
        }

        int key = __instance.GetInstanceID();
        SavedByActor.TryGetValue(key, out var state);

        // 只在最外层保存原值：嵌套调用时原值已被外层存好，再存就是把 -1 当成原值记下来。
        if (state.Depth == 0) {
            state.TempLeft = __instance.pcc.data.tempLeft;
            state.TempRight = __instance.pcc.data.tempRight;
        }

        state.Depth++;
        SavedByActor[key] = state;

        // temp=-1：原版 switch 直接 break，不画武器 tile / 装备手持。
        // 工具类手持由 Postfix DrawHeldInFront 在非战斗时补画。
        __instance.pcc.data.tempLeft = -1;
        __instance.pcc.data.tempRight = -1;
    }

    /// <summary>
    /// 幂等恢复 temp 原值；正常 postfix 路径与异常 finalizer 兜底共用。
    /// 深度计数保证嵌套渲染时只有最外层真正恢复（内层恢复会让外层提前退出篡改窗口）。
    /// </summary>
    private static void RestoreTemps(CharaActorPCC? __instance)
    {
        if (__instance is null) {
            return;
        }

        int key = __instance.GetInstanceID();
        if (!SavedByActor.TryGetValue(key, out var state) || state.Depth <= 0) {
            return;
        }

        state.Depth--;
        if (state.Depth > 0) {
            SavedByActor[key] = state;
            return;
        }

        SavedByActor.Remove(key);

        if (__instance.pcc?.data is not null) {
            __instance.pcc.data.tempLeft = state.TempLeft;
            __instance.pcc.data.tempRight = state.TempRight;
        }
    }

    [HarmonyFinalizer]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.OnRender))]
    internal static void OnPccRenderFinalizer(CharaActorPCC __instance)
    {
        // 原版或其它 patch 中途抛异常时 postfix 不会执行，finalizer 保证恢复，
        // 防止 temp 残留 -1 导致该角色此后永远不画武器 / 其它 mod 读错值。
        RestoreTemps(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPriority(Priority.First)]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.OnRender))]
    internal static void OnPccRender(CharaActorPCC __instance, RenderParam p)
    {
        // 最先恢复 temp：让同方法上其它 mod 的 postfix 看到原始值（见上方注释）。
        RestoreTemps(__instance);

        if (!TryGetAcs(out var owner, out var data, __instance, p.snow)) {
            return;
        }

        // 记录手持绘制原点（与原版 OnRender 一致），供 ACS 后重绘手持物
        // 变身/形态切换瞬间 renderer.data 可能为 null（原版正在重建），空防护。
        // 按 actor 存，不放进共享静态字段：同一帧可能有多个 PCC 在渲染。
        int key = __instance.GetInstanceID();
        SavedByActor.TryGetValue(key, out var state);
        state.Org.x = p.x;
        state.Org.y = p.y;
        state.Org.z = p.z + (owner.renderer?.data?.offset.z ?? 0f);
        SavedByActor[key] = state;

        // 静态单帧 skin 不推进动画计时
        if (data.frame > 1) {
            if (PlayState.HoldDead(
                owner, data.frame, SpriteIndexRef(__instance), SpriteTimerRef(__instance), data.time)) {
                // 尸体定格：dead 片播到末帧就停住（与 NPC 路径同一条语义）
                SpriteTimerRef(__instance) = 0f;
                SpriteIndexRef(__instance) = data.frame - 1;
            }
            else {
                AdvanceFrame(__instance, data, owner);
            }
        }
        else {
            SpriteTimerRef(__instance) = 0f;
            SpriteIndexRef(__instance) = 0;
            // 单帧 revive / greet 也要清一次性标记，否则会粘死
            PlayState.StopOneShotIfLastFrame(owner, data.frame, 0);
        }
        ApplyAcsSprite(__instance, data, p);
        if (owner is not null) {
            // 睡觉 / 死亡：按整图重算横躺落点（见 ApplyDeadOrSleepPose 注释）
            AcsSpritePresenter.ApplyDeadOrSleepPose(owner, __instance);
            AcsSpritePresenter.ProbePose("PC", owner, __instance, p.y);
        }
        // ACS 身体是 SpriteRenderer，可能盖住 mesh 手持物；在 ACS 之后再画一次手持
        DrawHeldInFront(__instance, p, owner, state.Org);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.NextDir))]
    internal static void OnNextDir(CharaActorPCC __instance)
    {
        if (!TryGetAcs(out _, out var data, __instance, snow: false)) {
            return;
        }
        ApplyAcsSprite(__instance, data, null);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.RefreshSprite))]
    internal static void OnRefreshSprite(CharaActorPCC __instance)
    {
        if (!TryGetAcs(out _, out var data, __instance, snow: false)) {
            return;
        }
        ApplyAcsSprite(__instance, data, null);
    }

    private static bool ShouldUseAcsOverlay(CharaActorPCC __instance)
    {
        if (__instance.pcc?.data is null || __instance.pcc.data.isUnique) {
            return false;
        }
        var owner = __instance.owner;
        if (owner is null || owner.mimicry != null) {
            return false;
        }
        // ACS 动态 clip 或静态 Package Skin 均可叠在 PCC 上
        return SkinIndex.ResolveSuffixes(owner) is not null
            || PcSkinPatch.GetStaticSkinData(owner.spriteReplacer) is not null;
    }

    private static bool TryGetAcs(out Chara owner, out SpriteData data, CharaActorPCC actor, bool snow)
    {
        owner = null!;
        data = null!;
        if (actor is null) {
            return false;
        }
        var o = actor.owner;
        if (o is null || o.mimicry != null) {
            return false;
        }
        if (actor.pcc?.data?.isUnique == true) {
            return false;
        }

        // 读档/冷启动：spriteReplacer 为空或尚无可用 skin 时重绑
        if (!o.c_idSpriteReplacer.IsEmpty() && o.renderer is CharaRenderer cr
            && (o.spriteReplacer is null
                || (SkinIndex.ResolveSuffixes(o) is null
                    && PcSkinPatch.GetStaticSkinData(o.spriteReplacer) is null))) {
            PcSkinPatch.TryApplyPcSkin(cr);
        }

        // 优先动态 ACS（多帧）；否则回退静态 Package Skin 底图
        var suffixes = SkinIndex.ResolveSuffixes(o);
        if (suffixes is not null) {
            var clip = o.GetAcsClip(snow, suffixes);
            if (clip is not null) {
                owner = o;
                data = clip;
                return true;
            }
        }

        var staticData = PcSkinPatch.GetStaticSkinData(o.spriteReplacer, o);
        if (staticData is null) {
            // 切勿 localScale=one：会把原版 PCC 的 source.size*SubPass 缩放打成 1
            return false;
        }

        owner = o;
        data = staticData;
        return true;
    }

    private static void AdvanceFrame(CharaActorPCC __instance, SpriteData data, Chara owner)
    {
        int actorKey = __instance.GetInstanceID();
        if (!FrameByActor.TryGetValue(actorKey, out var st) || st is null) {
            st = new ClipClock.State();
            FrameByActor[actorKey] = st;
        }

        // 同帧去重 + sig/clip 变化重播 + timer 累进 + 帧钳制，由 ClipClock.State.StepFrame 负责。
        int index = st.StepFrame(owner, data);
        SpriteTimerRef(__instance) = st.Timer;
        SpriteIndexRef(__instance) = index;
    }

    /// <summary>
    /// 同步 angle 后按左右半球翻转。Elin 角色 shader 读 _Rect UV，不能只靠 sr.flipX。
    /// 仅 A/D（左右）更新朝向；W/S（上下）保持上次左右朝向。
    /// </summary>
    private static void ApplyAcsSprite(CharaActorPCC __instance, SpriteData data, RenderParam? p)
    {
        try {
            if (__instance.sr is null || __instance.mpb is null) {
                return;
            }

            // 按需释放的「在用」信号：底图与 _acs_ 片都要续期（理由同 RenderFramePatch）。
            SpriteCacheEvict.Touch(data);

            // ACS 横条：显示前校正 frame 并确保 sprites 按帧切开
            // （避免 frame=1 时切出整条 1920 宽图，move 看起来比 idle 大很多）
            if (!data.path.IsEmpty()
                && data.path.IndexOf("_acs_", StringComparison.Ordinal) >= 0) {
                SkinListPatch.EnsureAcsSprites(data);
            }

            var sprites = data.GetSprites();
            if (sprites is null || sprites.Length == 0) {
                return;
            }

            // GetSprites 可能又走了 Load→LoadAnimationIni；再校正一次切片
            if (!data.path.IsEmpty()
                && data.path.IndexOf("_acs_", StringComparison.Ordinal) >= 0
                && (data.sprites is null
                    || data.sprites.Length != data.frame
                    || (data.frame > 1 && data.sprites.Length == 1))) {
                SkinListPatch.EnsureAcsSprites(data);
                sprites = data.sprites ?? data.GetSprites();
                if (sprites is null || sprites.Length == 0) {
                    return;
                }
            }

            int idx = SpriteIndexRef(__instance);
            if (idx < 0 || idx >= sprites.Length) {
                idx = 0;
            }
            var sprite = sprites[idx];
            if (sprite is null || sprite.texture is null) {
                return;
            }

            // 用原版中心 pivot Sprite（与 NPC / SpriteData.LoadSprites 一致）。
            // Y 定位见下方：PC 与 NPC 用的是两套原版数据，差值由 ResolveNpcAlignmentDy 补齐。

            // 每帧用 owner.angle 刷新 provider（WASD 改的是 angle）
            if (__instance.provider is not null && __instance.owner is not null) {
                __instance.provider.angle = __instance.owner.angle;
                __instance.provider.SetDir();
            }

            bool flip = ResolveHorizontalFlip(__instance);

            __instance.sr.sprite = sprite;
            __instance.sr.flipX = flip;
            // 不改 texture.filterMode：原版 IO.LoadPNG 默认 Point，BCS 自造的贴图在创建时已设。
            __instance.mpb.SetTexture("_MainTex", sprite.texture);

            if (__instance.transform is not null) {
                // 原版 PCC OnRender: localScale = source.size * SubPassData.scale
                // ACS 覆盖后不能硬塞 Vector3.one：会丢掉场景缩放，且忽略 SpriteData.scale。
                // 两套约定：
                // - ACS ApplyClipMeta 写 scale=100 → 1.0 世界倍率（/100）
                // - 原版静态 skin 默认 scale=50 → 1.0（NPC 路径按 /50；若误用 /100 会缩成一半）
                // 注：曾试过乘 source.size，PC 变锐但体型过大（PCC 部件 size≠ACS 全身图），已回滚。
                float m = AcsSpritePresenter.ComputeLocalScaleMultiplier(__instance.owner, data);
                Vector3 passScale = SubPassData.Current.scale;
                // SubPass 未就绪时退回 1，避免 0 缩放
                if (passScale.x == 0f && passScale.y == 0f && passScale.z == 0f) {
                    passScale = Vector3.one;
                }
                Vector3 localScale = new Vector3(
                    passScale.x * m,
                    passScale.y * m,
                    passScale.z * m);
                __instance.transform.localScale = localScale;

                // **Y 定位 = 原版 NPC 那一套**。PC 因为 pccData，CardRenderer.GetPref() 返回
                // refs.prefs.pcc、renderer.data 是 RenderDataPcc；NPC 走的是 Chara.Pref +
                // 种族 RenderData。两套只差一个常量，这里补上（见 AcsSpritePresenter.ResolveNpcAlignmentDy）。
                var alignOwner = __instance.owner;
                float alignDy = AcsSpritePresenter.PcYAdjust;
                if (alignOwner is not null) {
                    alignDy += AcsSpritePresenter.ResolveNpcAlignmentDy(alignOwner, alignOwner.renderer?.data, alignOwner.dir);
                }
                if (alignDy != 0f) {
                    Vector3 pos = __instance.transform.position;
                    pos += Vector3.up * alignDy;
                    __instance.transform.position = pos;
                }
            }

            Texture2D tex = sprite.texture;
            Rect tr = sprite.textureRect;
            float x0 = tr.x / (float)tex.width;
            float x1 = tr.xMax / (float)tex.width;
            float y0 = tr.yMin / (float)tex.height;
            float y1 = tr.yMax / (float)tex.height;
            // 自定义 shader 用 _Rect 采样；左右翻转必须交换 x
            Vector4 rect = flip
                ? new Vector4(x1, y0, x0, y1)
                : new Vector4(x0, y0, x1, y1);
            __instance.mpb.SetVector("_Rect", rect);
            __instance.mpb.SetFloat("_PixelHeight", sprite.rect.height);
            __instance.sr.SetPropertyBlock(__instance.mpb);
        }
        catch (Exception ex) {
            // 以前只吞 NullReferenceException：任何别的异常都会从 postfix 冒进 Unity 的
            // 绘制循环，而且不留日志。PC 与 NPC 两条路径的兜底级别必须一致。
            AcsMod.WarnThrottled("[BCS] pcc apply sprite", "[BCS] PCC ApplyAcsSprite failed: " + ex);
        }
    }

    /// <summary>
    /// 左右朝向（贴图默认朝左：flip=false 左，true 右）：
    /// PC 键盘：只认 EInput.axis.x（勿 ConvertAxis）。A/D 更新；纯 W/S 粘滞。
    /// PC 点地：无键时用「当前一步」的屏幕水平分量（等距 screenX∝mapX+mapZ），纯屏竖步粘滞。
    /// PC 施法：mcombat 窗口内朝向目标屏幕水平方向（原版 LookAt 改 angle，PC ACS 不读 angle）。
    /// PC 绝不用 angle（等距 W≈NE 会误改朝向）。
    /// NPC：angle 8 扇区；纯 N/S 粘滞。
    /// 必须按 actor 分状态，禁止全局 lastFlip。
    /// </summary>
    private static bool ResolveHorizontalFlip(CharaActorPCC actor)
    {
        int key = actor.GetInstanceID();
        FlipByActor.TryGetValue(key, out bool lastFlip);

        if (actor.owner is { IsPC: true } owner) {
            Vector2 raw = EInput.axis;
            // 1) A/D：键盘优先，与点地无关
            if (raw.sqrMagnitude > 0.0001f && Mathf.Abs(raw.x) > 0.01f) {
                lastFlip = raw.x > 0f; // +x = D/右 → flip
                FlipByActor[key] = lastFlip;
                return lastFlip;
            }

            // 2) 纯 W/S：粘滞，不走点地逻辑
            if (raw.sqrMagnitude > 0.0001f) {
                return lastFlip;
            }

            // 3) 施法窗口：朝向目标的屏幕水平方向（原版 LookAt 改了 angle，PC ACS 不读 angle）
            if (PlayState.TryGetMagicFaceRight(owner, out bool magicRight)) {
                lastFlip = magicRight;
                FlipByActor[key] = lastFlip;
                return lastFlip;
            }

            // 4) 无键：点地/寻路当前一步转头（迷宫拐弯随 movePoint 更新）
            if (TryFlipFromClickStep(owner, ref lastFlip)) {
                FlipByActor[key] = lastFlip;
            }

            return lastFlip;
        }

        float angle;
        if (actor.provider is not null) {
            angle = actor.provider.angle;
        }
        else if (actor.owner is not null) {
            angle = actor.owner.angle;
        }
        else {
            return lastFlip;
        }

        // 与 GetDirIdx 一致：((angle+22.5) 归一) / 45 → 0..7
        // 0=E,1=NE,2=N,3=NW,4=W,5=SW,6=S,7=SE
        angle = (angle % 360f + 360f) % 360f;
        float sector = (angle + 22.5f) % 360f;
        int dirIdx = (int)(sector / 45f);
        if (dirIdx < 0) {
            dirIdx = 0;
        }
        else if (dirIdx > 7) {
            dirIdx = 7;
        }

        // 纯北/南：保持上次左右
        if (dirIdx == 2 || dirIdx == 6) {
            return lastFlip;
        }

        // 0=E,1=NE,7=SE → 朝右 flip；3=NW,4=W,5=SW → 朝左
        lastFlip = dirIdx is 0 or 1 or 7;
        FlipByActor[key] = lastFlip;
        return lastFlip;
    }

    /// <summary>
    /// 点地朝向：看「当前这一步」的屏幕水平分量，不看最终终点、不用 angle。
    /// 等距 Point.Position：screenX ∝ (mapX+mapZ)，故 map 纯 ±z（屏上右上/左下）也有水平分量。
    /// 有屏水平分量则更新；纯屏竖步（map dx=-dz）返回 false（调用方保持 lastFlip）。
    ///
    /// 原版点地链路（IL 已核）：
    /// - 邻格/按住：AM_Adv → GoalManualMove，步进向量在 Player.nextMove（及 static dest）
    /// - 远点：PressedActionMove → AI_Goto，走 owner.path.nodes[nodeIndex]（递减，非 Count-1）
    /// - CharaRenderer.movePoint 在 UpdatePosition 起步时被 Set(pos)，与 pos 相等，不能当下一步
    /// </summary>
    private static bool TryFlipFromClickStep(Chara owner, ref bool lastFlip)
    {
        try {
            // 1) GoalManualMove / 箭头 / 按住点地：nextMove 即本步 (map dx, map dz→y)
            Player? player = EClass.player;
            if (player is not null) {
                Vector2 nm = player.nextMove;
                if (Mathf.Abs(nm.x) > 0.01f || Mathf.Abs(nm.y) > 0.01f) {
                    return TryApplyScreenHorizontalFlip(nm.x, nm.y, ref lastFlip);
                }
            }

            // 2) GoalManualMove.dest = GetFirstStep(pos+nextMove)；nextMove 被清零的帧仍可用
            if (owner.ai is GoalManualMove && owner.pos is not null) {
                Point dest = GoalManualMove.dest;
                if (dest is not null && dest.IsValid && !dest.Equals(owner.pos)) {
                    return TryApplyScreenHorizontalFlip(
                        dest.x - owner.pos.x,
                        dest.z - owner.pos.z,
                        ref lastFlip);
                }
            }

            // 3) AI_Goto 远点：path.nodes[nodeIndex]（与 TryGoTo 一致；Count-1 只在起步碰巧相同）
            PathProgress path = owner.path;
            if (path is not null
                && path.HasPath
                && path.nodes is not null
                && path.nodes.Count > 0
                && owner.pos is not null
                && !path.IsDestinationReached(owner.pos)) {
                int idx = path.nodeIndex;
                if (idx < 0 || idx >= path.nodes.Count) {
                    idx = path.nodes.Count - 1;
                }

                Algorithms.PathFinderNode node = path.nodes[idx];
                // 与 AI_Goto 相同：当前格等于节点时退一格
                if (node.X == owner.pos.x && node.Z == owner.pos.z && idx > 0) {
                    idx--;
                    node = path.nodes[idx];
                }

                if (node.X == owner.pos.x && node.Z == owner.pos.z) {
                    return false;
                }

                return TryApplyScreenHorizontalFlip(
                    node.X - owner.pos.x,
                    node.Z - owner.pos.z,
                    ref lastFlip);
            }

            return false;
        }
        catch {
            return false;
        }
    }

    /// <summary>
    /// 地图步进 (dx,dz) → 等距屏幕水平符号。
    /// Point.Position：screenX = (x+z)*tileAlign.x，故水平分量符号 = sign(dx+dz)。
    /// 右上(+z)/右下(+x) → 朝右；左下(-z)/左上(-x) → 朝左；纯屏竖(dx=-dz) → 粘滞。
    /// </summary>
    private static bool TryApplyScreenHorizontalFlip(float mapDx, float mapDz, ref bool lastFlip)
    {
        float screenH = mapDx + mapDz;
        if (Mathf.Abs(screenH) <= 0.01f) {
            return false;
        }

        lastFlip = screenH > 0f;
        return true;
    }

    private static void DrawHeldInFront(CharaActorPCC actor, RenderParam p, Chara owner, Vector3 org)
    {
        try {
            if (actor.pcc?.data is null || actor.pcc.data.isUnique) {
                return;
            }
            if (owner.IsDeadOrSleeping) {
                return;
            }
            // 战斗中完全不画手持/武器，交给 combat ACS
            if (PlayState.IsCombatVisual(owner)) {
                return;
            }
            // 拿着非工具 held 时不画
            if (owner.held != null && !(owner.held.trait.ShowAsTool && !HotItemHeld.disableTool)) {
                return;
            }

            Cell cell = owner.Cell;
            if (!(owner.Cell.isFloating || !cell.sourceSurface.tileType.IsDeepWater || cell.IsIceTile)) {
                return;
            }

            // 仅工具：热键栏工具 / ShowAsTool 的 held，不画 slotMainHand 装备武器
            Thing? thing = null;
            if (owner.IsPC && EMono.player.currentHotItem.RenderThing != null) {
                var rt = EMono.player.currentHotItem.RenderThing;
                if (rt.trait.ShowAsTool && !HotItemHeld.disableTool) {
                    thing = rt;
                }
            }
            if (thing is null) {
                return;
            }

            int num = actor.currentDir;
            int frame = actor.provider is not null ? actor.provider.currentFrame : 0;
            if (frame < 0 || frame >= EMono.setting.render.animeWalk.Length) {
                frame = 0;
            }

            bool flag2 = num == 0 || num == 1;
            if (thing.trait.InvertHeldSprite) {
                flag2 = !flag2;
            }
            Vector3[] mainHandPos = EMono.setting.render.mainHandPos;
            Vector3[] mainHand = EMono.setting.render.animeWalk[frame].mainHand;
            SourcePref pref = thing.Pref;
            thing.dir = flag2 ? 0 : 1;
            thing.SetRenderParam(p);
            p.x = org.x + mainHandPos[num].x + mainHand[num].x + (flag2 ? 0.01f : -0.01f) * pref.equipX;
            p.y = org.y + mainHandPos[num].y + mainHand[num].y + 0.01f * pref.equipY;
            p.z = org.z - thing.renderer.data.offset.z + mainHandPos[num].z + mainHand[num].z - 0.02f;
            if (thing.renderer.hasActor) {
                thing.renderer.RefreshSprite();
                if (!flag2) {
                    p.x -= thing.renderer.data._offset.x * 2f;
                }
            }
            p.v.x = p.x;
            p.v.y = p.y;
            p.v.z = p.z;
            thing.renderer.Draw(p, ref p.v, drawShadow: false);

            p.x = org.x;
            p.y = org.y;
            p.z = org.z - owner.renderer.data.offset.z;
        }
        catch (Exception ex) {
            // 以前是 catch (Exception) 空吞：手持重绘失败不留任何线索。
            AcsMod.WarnThrottled("[BCS] pcc held draw", "[BCS] PCC held draw failed: " + ex);
        }
    }
}
