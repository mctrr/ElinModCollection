using System;
using System.Collections.Generic;
using System.IO;
using ACS.Experimental.Gltf;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace ACS.Experimental;

/// <summary>
/// 用 3D 模型替换主角外观（实验性）。默认关。
///
/// <para>
/// <b>已验证的前提</b>（见 <see cref="Probe3D"/> 的实机结论）：本作没有 sortingOrder，
/// 遮挡只由深度缓冲决定；把不透明几何体放在 <c>renderQueue = 2000</c> 先画并写深度，
/// 后面的精灵（<c>Custom/Obj</c> q=3000 / <c>Custom/SpriteThing</c> q=3010）在各自绘制时
/// 做深度测试，于是墙、树、房顶会正确挡住模型。所以这里不需要 RenderTexture。
/// </para>
///
/// <para>
/// <b>位置来源</b>：每帧在 <c>Camera.onPreCull</c> 读主角 actor 的 <c>transform.position</c>。
/// 这个时机晚于所有 Update / Harmony postfix（含 BCS 自己的对齐偏移），拿到的是本帧最终值。
/// </para>
///
/// <para>
/// <b>回退</b>：<see cref="Enabled"/> = false 时立刻销毁模型树与贴图，不留任何渲染副作用；
/// 整块功能在 <c>src/Experimental/</c>，删目录 + <c>BcsConfig</c> 两行即可完全移除。
/// </para>
/// </summary>
internal static class Model3D
{
    internal const string SectionName = Probe3D.SectionName;

    private const string KeyEnable = "3D主角";
    private const string KeyPath = "模型路径";
    private const string KeyScale = "模型缩放";
    private const string KeyYOffset = "垂直偏移";
    private const string KeyYaw = "朝向角度";
    private const string KeyIdleClip = "idle动画";
    private const string KeyMoveClip = "move动画";
    private const string KeyAnimeSpeed = "动画速度";
    private const string KeyFacing = "朝向模式";
    private const string KeyBrightness = "模型亮度";

    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("BCS/model3d");

    private static ConfigEntry<bool>? _enable;
    private static ConfigEntry<string>? _path;
    private static ConfigEntry<float>? _scale;
    private static ConfigEntry<float>? _yOffset;
    private static ConfigEntry<float>? _yaw;
    private static ConfigEntry<string>? _idleClip;
    private static ConfigEntry<string>? _moveClip;
    private static ConfigEntry<float>? _animeSpeed;
    private static ConfigEntry<string>? _facing;
    private static ConfigEntry<float>? _brightness;

    /// <summary>呈现方式。</summary>
    internal enum Facing
    {
        /// <summary>永远正面朝向相机 —— 像一张会动的立绘（2D 手感）。</summary>
        Billboard,

        /// <summary>按移动方向真的转身：向屏幕右走看到右侧面、向上走看到背面（真 3D 手感）。</summary>
        Directional,
    }

    internal static Facing FacingMode = Facing.Billboard;

    /// <summary>动画播放倍率。1 = glTF 里声明的时长。</summary>
    internal static float AnimeSpeed = 1f;

    /// <summary>
    /// 模型亮度（乘在 emission 上）。默认 0.8 —— 1.0 会把近白的贴图推到后处理 bloom 的阈值以上，
    /// 白衣 / 白发整片烧成纯白，什么层次都看不到（实测过）。
    /// </summary>
    internal static float Brightness = 0.5f;

    internal static bool Enabled { get; private set; }

    /// <summary>额外缩放倍率。1 = 自动按「模型身高 1.3 世界单位」归一。</summary>
    internal static float ScaleMul = 1f;

    /// <summary>垂直偏移（世界单位）。正数上抬。</summary>
    internal static float YOffset;

    /// <summary>绕 Y 轴朝向（度）。</summary>
    internal static float Yaw = 180f;

    internal static string IdleClipName = "Normal_Idle";
    internal static string MoveClipName = "Move_Ing";

    /// <summary>最后一次加载/失败的一句话状态，给控制台命令看。</summary>
    internal static string Status { get; private set; } = "未加载";

    private static GltfLoader? _loader;
    private static GltfAnimator? _animator;
    private static bool _subscribed;
    private static bool _warnedNoActor;

    // ---------------- 配置 ----------------

    internal static void Bind(ConfigFile cfg)
    {
        _enable = cfg.Bind(
            SectionName,
            KeyEnable,
            false,
            new ConfigDescription(
                "实验性功能，默认关。用 3D 模型（.glb）替换主角外观，替代 BCS 的贴图皮肤。"
                + "关掉 = 立刻销毁模型，主角恢复原本的贴图皮肤。"
                + "命令：ACS.Model3D on|off|load <路径>|clip <名字>|info"));

        _path = cfg.Bind(
            SectionName,
            KeyPath,
            @"E:\Downloads\Mika.glb",
            new ConfigDescription("模型文件路径（.glb 或 .gltf）。只在打开「3D主角」时读取。"));

        _scale = cfg.Bind(
            SectionName,
            KeyScale,
            1f,
            new ConfigDescription(
                "额外缩放倍率。1 = 自动归一化到本作角色身高（约 1.3 世界单位）。",
                new AcceptableValueRange<float>(0.1f, 5f)));

        _yOffset = cfg.Bind(
            SectionName,
            KeyYOffset,
            0f,
            new ConfigDescription(
                "垂直偏移（世界单位）。正数上抬、负数下沉。用来对齐脚底与地板。",
                new AcceptableValueRange<float>(-2f, 2f)));

        _yaw = cfg.Bind(
            SectionName,
            KeyYaw,
            180f,
            new ConfigDescription(
                "绕 Y 轴的朝向（度）。180 = 面朝相机（glTF 模型通常面朝 +Z，而本作相机从 -Z 看向 +Z）。",
                new AcceptableValueRange<float>(0f, 360f)));

        _idleClip = cfg.Bind(
            SectionName,
            KeyIdleClip,
            "Normal_Idle",
            new ConfigDescription("站立时播放的动画名（glTF animation 名，支持子串匹配）。"));

        _moveClip = cfg.Bind(
            SectionName,
            KeyMoveClip,
            "Move_Ing",
            new ConfigDescription("移动时播放的动画名（glTF animation 名，支持子串匹配）。"));

        _animeSpeed = cfg.Bind(
            SectionName,
            KeyAnimeSpeed,
            1f,
            new ConfigDescription(
                "动画播放速度倍率。1 = glTF 里声明的时长（Move_Ing 是 0.6 秒一个循环）。"
                + "走路看着太急就调小，太拖就调大。"
                + "注意这<b>不影响</b>角色在地图上的移动速度 —— 那是原版的。",
                new AcceptableValueRange<float>(0.1f, 4f)));

        _facing = cfg.Bind(
            SectionName,
            KeyFacing,
            "正面朝向相机",
            new ConfigDescription(
                "呈现方式，用来对比两种手感：\n"
                + "• 正面朝向相机 = 模型永远正对镜头，像一张会动的立绘，和原版 2D 皮肤观感一致。\n"
                + "• 随移动方向转身 = 模型按移动方向真的转过去：向屏幕右走看到右侧面、向上走看到背面。"
                + "这是「真 3D」的观感，但和等距视角的地图混在一起会有割裂感。\n"
                + "两种都用同一个 \"朝向角度\" 作为基准。",
                new AcceptableValueList<string>("正面朝向相机", "随移动方向转身")));

        _brightness = cfg.Bind(
            SectionName,
            KeyBrightness,
            0.5f,
            new ConfigDescription(
                "模型亮度。贴图本身接近纯白（白发白裙），按 1.0 输出会被本作的泛光后处理烧成一片白，"
                + "丢掉衣服和头发的层次。实测 0.5 既能看清细节又不显灰。",
                new AcceptableValueRange<float>(0.2f, 1.5f)));

        _enable.SettingChanged += (_, _) => Apply();
        _path.SettingChanged += (_, _) => Apply();
        _scale.SettingChanged += (_, _) => Apply();
        _yOffset.SettingChanged += (_, _) => Apply();
        _yaw.SettingChanged += (_, _) => Apply();
        _idleClip.SettingChanged += (_, _) => Apply();
        _moveClip.SettingChanged += (_, _) => Apply();
        _animeSpeed.SettingChanged += (_, _) => Apply();
        _brightness.SettingChanged += (_, _) => Apply();
        _facing.SettingChanged += (_, _) => Apply();
    }

    internal static void Apply()
    {
        // 先同步所有镜像字段：即使不重新加载模型，调参（缩放/偏移/角度）也要立刻生效。
        bool wasEnabled = Enabled;
        string previousPath = _path?.Value ?? "";

        ScaleMul = _scale?.Value ?? 1f;
        YOffset = _yOffset?.Value ?? 0f;
        Yaw = _yaw?.Value ?? 180f;
        IdleClipName = _idleClip?.Value ?? "Normal_Idle";
        MoveClipName = _moveClip?.Value ?? "Move_Ing";
        AnimeSpeed = _animeSpeed?.Value ?? 1f;
        Brightness = _brightness?.Value ?? 0.5f;
        GltfLoader.Brightness = Brightness;
        FacingMode = string.Equals(_facing?.Value, "随移动方向转身", StringComparison.Ordinal)
            ? Facing.Directional
            : Facing.Billboard;
        Enabled = _enable?.Value ?? false;

        if (!Enabled) {
            if (wasEnabled) {
                Unload();
                Report("disabled");
            }

            Unsubscribe();
            return;
        }

        Subscribe();

        // 已加载但路径变了 → 重载。
        if (_loader is not null && !string.Equals(previousPath, _loadedPath, StringComparison.OrdinalIgnoreCase)) {
            Report("model path changed, reloading");
            Unload();
        }

        if (_loader is null) {
            LoadInternal(previousPath);
        }
    }

    internal static void SetEnabled(bool on)
    {
        if (_enable is not null && _enable.Value != on) {
            _enable.Value = on;
            SaveIfNeeded(_enable);
        }

        Apply();
    }

    internal static void SetPath(string path)
    {
        if (_path is not null) {
            _path.Value = path;
            SaveIfNeeded(_path);
        }

        Unload();
        Apply();
    }

    internal static void SetScale(float value)
    {
        if (_scale is not null) {
            _scale.Value = value;
            SaveIfNeeded(_scale);
        }

        Apply();
    }

    internal static void SetYOffset(float value)
    {
        if (_yOffset is not null) {
            _yOffset.Value = value;
            SaveIfNeeded(_yOffset);
        }

        Apply();
    }

    internal static void SetYaw(float value)
    {
        if (_yaw is not null) {
            _yaw.Value = value;
            SaveIfNeeded(_yaw);
        }

        Apply();
    }

    internal static void SetBrightness(float value)
    {
        if (_brightness is not null) {
            _brightness.Value = value;
            SaveIfNeeded(_brightness);
        }

        GltfLoader.Brightness = value;
        Apply();
    }

    internal static void SetAnimeSpeed(float value)
    {
        if (_animeSpeed is not null) {
            _animeSpeed.Value = value;
            SaveIfNeeded(_animeSpeed);
        }

        Apply();
    }

    /// <summary>true = 随移动方向转身（真 3D）；false = 正面朝向相机（立绘手感）。</summary>
    internal static void SetDirectional(bool on)
    {
        if (_facing is not null) {
            _facing.Value = on ? "随移动方向转身" : "正面朝向相机";
            SaveIfNeeded(_facing);
        }

        Apply();
    }

    private static void SaveIfNeeded<T>(ConfigEntry<T> entry)
    {
        if (!entry.ConfigFile.SaveOnConfigSet) {
            entry.ConfigFile.Save();
        }
    }

    // ---------------- 加载 ----------------

    private static string _loadedPath = "";

    /// <summary>手动加载一个模型文件（不改配置项）。</summary>
    internal static string LoadFile(string path)
    {
        Unload();
        return LoadInternal(path);
    }

    private static string LoadInternal(string path)
    {
        _loadedPath = path;
        Status = "加载中: " + path;

        try {
            if (string.IsNullOrWhiteSpace(path)) {
                Status = "路径为空";
                Report(Status);
                return Status;
            }

            if (!File.Exists(path)) {
                Status = "文件不存在: " + path;
                Report(Status);
                return Status;
            }

            var file = GltfFile.Load(path);
            Report(file.Describe());

            _loader = new GltfLoader(file);
            _animator = new GltfAnimator(file, _loader.NodeTransforms);

            Report(_loader.Notes.Count == 0
                ? "loader notes: <none>"
                : "loader notes:\n  " + string.Join("\n  ", _loader.Notes));

            if (file.Warnings.Count > 0) {
                Report("gltf warnings:\n  " + string.Join("\n  ", file.Warnings));
            }

            Report(_loader.DescribeShaderUse());
            Report(_animator.Describe());
            Report(_animator.Notes.Count == 0
                ? "animator notes: <none>"
                : "animator notes:\n  " + string.Join("\n  ", _animator.Notes));

            // 模型建好但还没挂到场景：挂到 Root 下，位置每帧由 OnPreCull 更新。
            var root = _loader.Root;
            root.transform.position = Vector3.zero;

            Status = "已加载: " + Path.GetFileName(path)
                     + " | 渲染器 " + _loader.Renderers.Count
                     + " | 身高 " + _loader.BindBounds.size.y.ToString("0.###")
                     + " → 缩放 " + (_loader.UnitScale * ScaleMul).ToString("0.###")
                     + " | clip " + _animator.Clips.Count;
            Report(Status);

            if (_loader.Renderers.Count == 0) {
                Status += " （警告：没有任何网格建出来，看日志的 loader notes）";
                Report(Status);
            }

            return Status;
        }
        catch (Exception ex) {
            _loader = null;
            _animator = null;
            Status = "加载失败: " + ex.GetType().Name + ": " + ex.Message;
            Report(Status + "\n" + ex);
            return Status;
        }
    }

    internal static void Unload()
    {
        try {
            if (_loader is not null) {
                _loader.Destroy();
            }
        }
        catch (Exception ex) {
            Report("destroy failed: " + ex.Message);
        }

        _loader = null;
        _animator = null;
        _loadedPath = "";
        _warnedNoActor = false;
        _hasLastActorPos = false;
        _yawInit = false;
    }

    // ---------------- 每帧 ----------------

    private static void Subscribe()
    {
        if (_subscribed) {
            return;
        }

        _subscribed = true;
        Camera.onPreCull += OnPreCull;
    }

    private static void Unsubscribe()
    {
        if (!_subscribed) {
            return;
        }

        _subscribed = false;
        Camera.onPreCull -= OnPreCull;
    }

    private static void OnPreCull(Camera cam)
    {
        if (!Enabled || _loader is null || _animator is null) {
            return;
        }

        try {
            var actor = ResolvePcActor();
            if (actor is null || actor.transform is null) {
                if (!_warnedNoActor) {
                    _warnedNoActor = true;
                    Report("no PC actor yet (title screen / loading?)");
                }

                SetVisible(false);
                return;
            }

            _warnedNoActor = false;
            SetVisible(true);
            Follow(actor);
            Animate(actor);
        }
        catch (Exception ex) {
            AcsMod.WarnThrottled("[BCS] model3d", "[BCS] model3d frame failed: " + ex);
        }
    }

    private static void SetVisible(bool on)
    {
        var root = _loader?.Root;
        if (root is null || root.activeSelf == on) {
            return;
        }

        root.SetActive(on);
    }

    private static void Follow(CardActor actor)
    {
        var root = _loader!.Root;
        Transform src = actor.transform;
        Transform dst = root.transform;

        float s = _loader.UnitScale * ScaleMul;

        // 落地分两段：
        // 1) 原版把「格子地面」画在 position - StandOffset 处（实测静止 PC 的
        //    actor.y - 格子 y = 0.93 = data.offset.y 0.4 + PCC 网格半高 0.53）。
        //    原版精灵 pivot 在脚底，所以它画出来正好站在地上；模型也按同一基准。
        // 2) 模型的局部原点不在脚底（骨骼 minY 在原点下方），按骨骼最低点抬回脚底。
        //    这段要乘缩放（模型空间 → 世界空间）。
        float s1 = ResolveStandOffset(src.position);
        float groundLift = -_loader.BoneMinY * s;

        Vector3 pos = src.position;
        dst.position = pos + new Vector3(0f, YOffset + groundLift - s1, 0f);

        // root 的 localScale.x 被 loader 设成 -1（右手→左手），这里只叠倍率，符号不要动。
        dst.localScale = new Vector3(-s, s, s);
        dst.rotation = Quaternion.Euler(0f, ResolveYaw(pos), 0f);
    }

    private static float _cachedStandOffset;
    private static Vector3 _lastStandProbe;

    /// <summary>
    /// 原版「格子地面 → actor 位置」的站姿偏移。取法：拿 PC 当前所在格子的理论 y
    /// （<c>Point.Position</c> 的公式，本作的等距坐标），减 actor 实际 y。
    /// 缓存到变化为止 —— PC 站在坡上 / 桥上时数值会变，走动中取的是补间中间值不能信，
    /// 所以只在静止时更新。
    /// </summary>
    private static float ResolveStandOffset(Vector3 actorPos)
    {
        try {
            var pc = EClass.pc;
            if (pc is null || pc.renderer is not CardRenderer cr || cr.IsMoving) {
                return _cachedStandOffset;
            }

            var pos = pc.pos;
            if (pos is null) {
                return _cachedStandOffset;
            }

            var screen = EClass.screen;
            if (screen is null) {
                return _cachedStandOffset;
            }

            float groundY = (pos.z - pos.x) * screen.tileAlign.y + pos.cell.height * screen.tileMap._heightMod.y;
            float stand = actorPos.y - groundY;

            // 合理窗口（0~2 格）之外的不采信：切场景瞬间 / 补间残留。
            if (stand > 0f && stand < 2f && Mathf.Abs(stand - _cachedStandOffset) > 0.001f) {
                _cachedStandOffset = stand;
                _lastStandProbe = actorPos;
                Report("stand offset = " + stand.ToString("0.####"));
            }
        }
        catch (Exception) {
            // 场景切换期照常退回缓存值
        }

        return _cachedStandOffset;
    }

    // 朝向平滑用的状态。按「上一帧位置」算移动方向，所以要跨帧记。
    private static Vector3 _lastActorPos;
    private static bool _hasLastActorPos;
    private static float _smoothYaw;
    private static bool _yawInit;

    /// <summary>
    /// 算出这一帧模型该绕 Y 转多少度。
    ///
    /// <para>
    /// <b>两种模式</b>：
    /// <list type="bullet">
    /// <item><see cref="Facing.Billboard"/> —— 恒等于配置的 <see cref="Yaw"/>，永远正对镜头。
    /// 观感和原版 2D 皮肤一致，不会有「半张脸」的割裂感。</item>
    /// <item><see cref="Facing.Directional"/> —— 朝移动方向转身。<b>WASD 优先</b>：
    /// 键盘按住时直接读输入轴（手感最直接，松开保持最后朝向），没有键盘输入
    /// （点地 / 寻路 / 跟随）才退回「屏幕位移差分」推断方向。</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// <b>角度约定</b>：模型在 <c>yaw=180</c> 时面朝相机（朝 −Z）。要让模型朝 +X（屏幕右）需要
    /// <c>yaw=90</c>，朝 +Z（背对，即屏幕上移）需要 <c>yaw=0</c>。设屏幕方向角
    /// <c>θ = atan2(dy, dx)</c>（0=右、90=上），则 <c>target = Yaw − 90 − θ</c>。
    /// 这四个基准点都代进去验过：右→90、上→0、左→270、下→180。
    /// </para>
    /// </summary>
    private static float ResolveYaw(Vector3 pos)
    {
        float target;

        if (FacingMode == Facing.Billboard) {
            target = Yaw;
            _hasLastActorPos = false;
        }
        else {
            Vector2 move = ResolveScreenMove(pos);
            if (move.sqrMagnitude > 1e-6f) {
                float theta = Mathf.Atan2(move.y, move.x) * Mathf.Rad2Deg;
                target = Yaw - 90f - theta;
            }
            else {
                // 没有方向信号（没按键也没位移）：保持最后朝向不动。
                target = _smoothYaw;
            }
        }

        if (!_yawInit) {
            _yawInit = true;
            _smoothYaw = target;
        }

        // 每帧插 18%：60fps 下大约 0.1 秒转完，够快但不生硬。
        _smoothYaw = Mathf.LerpAngle(_smoothYaw, target, 0.18f);
        return _smoothYaw;
    }

    /// <summary>
    /// 这一帧的「屏幕平面移动方向」。
    /// 键盘 WASD / 方向键 → <c>EInput.axis</c>（与原版 PCC 朝向判定同一输入源，xy 即屏幕方向）；
    /// 没有键盘输入时退回位置差分（点地 / 寻路 / AI 走位）。
    /// </summary>
    private static Vector2 ResolveScreenMove(Vector3 pos)
    {
        // EClass.pc 在模组刷新 / 读档 / 场景初始化期间本身会抛，整段必须防着。
        try {
            Vector2 raw = EInput.axis;
            if (raw.sqrMagnitude > 0.001f) {
                return raw;
            }
        }
        catch (Exception) {
            // 输入系统未就绪
        }

        Vector3 delta = _hasLastActorPos ? pos - _lastActorPos : Vector3.zero;
        _lastActorPos = pos;
        _hasLastActorPos = true;

        // 位移太小（站着不动 / 补间抖动）返回零向量，让朝向保持不动。
        return delta.sqrMagnitude > 1e-4f ? new Vector2(delta.x, delta.y) : Vector2.zero;
    }


    private static void Animate(CardActor actor)
    {
        var animator = _animator!;

        bool moving = IsMoving(actor.owner);
        var desired = animator.Find(moving ? MoveClipName : IdleClipName)
                      ?? animator.Find(IdleClipName)
                      ?? (animator.Clips.Count > 0 ? animator.Clips[0] : null);

        if (animator.Play(desired)) {
            Report("clip -> " + (desired?.Name ?? "<null>") + " (moving=" + moving + ")");
        }

        // 播放速率分两种：
        // - 走路：按「PC 实际一格耗时」自适应。原版 PC 的 move 循环是每格播一半
        //   （actTime≈0.26~0.3s 播半个 walk 循环），模型按同样的节奏播，脚步才不会
        //   比位移快。公式：rate = clipDuration * 0.5 / actTime，再乘手动倍率兜底微调。
        // - 站立：直接用 AnimeSpeed（idle 本来就和位移无关）。
        // 都用真实时间，不乘 RenderObject.gameSpeed（那是整局倍速，最高能到 10）。
        float rate = AnimeSpeed;
        if (moving) {
            float clipDur = desired?.Duration ?? 0.6f;
            if (clipDur > 0.01f) {
                float actTime = ResolveActTime();
                rate = clipDur * 0.5f / Mathf.Max(0.05f, actTime) * AnimeSpeed;
            }
        }

        animator.Tick(Time.deltaTime * Mathf.Max(0.01f, rate));
    }

    private static float _cachedActTime;

    /// <summary>
    /// PC 走一格的实际耗时（<c>Chara.actTime</c>，随角色速度属性变化）。
    /// 缓存 + 每秒刷新一次：actTime 不会每帧变，但加速 buff 会改它。
    /// </summary>
    private static float ResolveActTime()
    {
        try {
            var pc = EClass.pc;
            if (pc is not null && pc.actTime > 0.01f) {
                _cachedActTime = pc.actTime;
            }
        }
        catch (Exception) {
            // 场景切换期
        }

        return _cachedActTime > 0.01f ? _cachedActTime : 0.3f;
    }

    /// <summary>移动判定：与原版 <c>CharaRenderer.IsMoving</c> 一致（格子变了 / 正在补间）。</summary>
    private static bool IsMoving(Card owner)
    {
        try {
            if (owner is null) {
                return false;
            }

            if (owner.renderer is CardRenderer cr) {
                return cr.IsMoving;
            }
        }
        catch (Exception) {
            // 场景切换期 renderer 可能不可用
        }

        return false;
    }

    private static CardActor? ResolvePcActor()
    {
        var pc = EClass.pc;
        if (pc is null) {
            return null;
        }

        return (pc.renderer as CardRenderer)?.actor;
    }

    // ---------------- 诊断 ----------------

    internal static string Describe()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("3D主角 = ").Append(Enabled ? "开" : "关");
        sb.Append(" | 路径 = ").Append(_path?.Value ?? "<unset>");
        sb.Append(" | 缩放×").Append(ScaleMul.ToString("0.##"));
        sb.Append(" | Y偏移 ").Append(YOffset.ToString("0.###"));
        sb.Append(" | 朝向 ").Append(Yaw.ToString("0"));
        sb.Append(" | idle='").Append(IdleClipName).Append("' move='").Append(MoveClipName).Append('\'');
        sb.Append(" | 动画速度×").Append(AnimeSpeed.ToString("0.##"));
        sb.Append(" | 朝向=").Append(FacingMode == Facing.Directional ? "随移动转身" : "正面朝相机");
        sb.Append("\n状态 = ").Append(Status);

        if (_animator is not null) {
            sb.Append("\n").Append(_animator.Describe());
            sb.Append(" | 当前 clip = ").Append(_animator.Current?.Name ?? "<none>")
              .Append(' ').Append(_animator.Time.ToString("0.00")).Append('s');
        }

        if (_loader is not null) {
            sb.Append("\n渲染器 ").Append(_loader.Renderers.Count)
              .Append(" | bindBounds ").Append(_loader.BindBounds.size.ToString("0.###"))
              .Append(" | unitScale ").Append(_loader.UnitScale.ToString("0.###"));
        }

        return sb.ToString();
    }

    private static void Report(string message)
    {
        try {
            Log.LogInfo(message);
        }
        catch (Exception) {
            // 日志失败不影响渲染
        }
    }
}
