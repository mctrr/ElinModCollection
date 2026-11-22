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
    private const string KeyAttackClip = "攻击动画";
    private const string KeyAnimeSpeed = "动画速度";
    private const string KeyFacing = "朝向模式";
    private const string KeyBrightness = "模型亮度";
    private const string KeyWalkSlow = "移动减速";
    private const string KeyLit = "材质模式";
    private const string KeyLight = "光照强度";
    private const string KeyPitch = "视角俯仰";

    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("BCS/model3d");

    private static ConfigEntry<bool>? _enable;
    private static ConfigEntry<string>? _path;
    private static ConfigEntry<float>? _scale;
    private static ConfigEntry<float>? _yOffset;
    private static ConfigEntry<float>? _yaw;
    private static ConfigEntry<string>? _idleClip;
    private static ConfigEntry<string>? _moveClip;
    private static ConfigEntry<string>? _attackClip;
    private static ConfigEntry<float>? _animeSpeed;
    private static ConfigEntry<string>? _facing;
    private static ConfigEntry<float>? _brightness;
    private static ConfigEntry<float>? _walkSlow;
    private static ConfigEntry<string>? _lit;
    private static ConfigEntry<float>? _light;
    private static ConfigEntry<float>? _pitch;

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

    /// <summary>
    /// 视角俯仰（度）。本作是 2.5D：地面按俯视画，角色贴图也是微微从上往下看的。
    /// 3D 模型如果完全立着，就是「平视看到的人」站在一张俯视的地图上，观感很割裂。
    /// 把模型整体往镜头方向前倾一点，就能对上地图的俯视角度。
    /// <b>负数是俯视</b>（实测比对：-30 像俯瞰；正数反而是"从下往上看她"）。
    /// </summary>
    internal static float Pitch = -30f;

    /// <summary>
    /// 深度前移量。模型写深度后，脚下的影子（地面贴片）与角色同深度、且后画，
    /// 会整块盖住腿 —— 实测就是这样。把模型往镜头方向挪一丝，影子就正常待在脚下。
    /// </summary>
    internal const float DepthForward = 0.05f;

    internal static string IdleClipName = "Normal_Idle";
    internal static string MoveClipName = "Move_Ing";
    internal static string AttackClipName = "Normal_Attack_Ing";

    /// <summary>光环自转角速度（度/秒）。glTF 动画里没有这一条通道，由我们每帧转。
    /// 0 = 停；命令 ACS.Model3D halo &lt;度/秒&gt; 可实时调。</summary>
    internal static float HaloSpinSpeed = 90f;

    /// <summary>
    /// 真实移动减速倍率。1 = 原版步速；2 = 走一格用两倍时间。
    /// <para>
    /// 走的是原版自己的 <c>EClass.player.renderExtraTime</c>（斜向移动就靠它把一步拖长），
    /// 所以是<b>真的变慢</b>而不是只把动画放慢：补间变长、这期间世界也暂停，
    /// 玩家再按也走不快。默认 1.8 —— 3D 角色的步子比 2D 贴图更容易显快。
    /// </para>
    /// </summary>
    internal static float WalkSlow = 1.8f;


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

        _attackClip = cfg.Bind(
            SectionName,
            KeyAttackClip,
            "Normal_Attack_Ing",
            new ConfigDescription(
                "攻击时播放的一次性动画名（glTF animation 名）。播完自动回 idle / move。"
                + "留空则关闭攻击动画。"));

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

        _walkSlow = cfg.Bind(
            SectionName,
            KeyWalkSlow,
            1.8f,
            new ConfigDescription(
                "真实移动减速倍率。1 = 原版步速，2 = 走一格用两倍时间。\n"
                + "走的是原版自己的「斜向移动延迟」通道（EClass.player.renderExtraTime），"
                + "所以是真的变慢，不是只把动画放慢。3D 角色的步子比 2D 贴图更容易显快，默认 1.8。",
                new AcceptableValueRange<float>(1f, 4f)));

        _lit = cfg.Bind(
            SectionName,
            KeyLit,
            "平光（扁平，颜色准确）",
            new ConfigDescription(
                "模型材质模式，改完会自动重载模型：\n"
                + "• 平光 = 贴图原色直出，不受场景光照影响。颜色最准，但完全没有明暗，像纸片。\n"
                + "• 受光 = 用一台自带方向光照明，有真正的立体感（更接近网页预览器的观感），"
                + "代价是本作环境光偏亮，颜色会整体偏灰/偏暗一点，可以用亮度与光照强度调。",
                new AcceptableValueList<string>("平光（扁平，颜色准确）", "受光（有明暗）")));

        _light = cfg.Bind(
            SectionName,
            KeyLight,
            1f,
            new ConfigDescription(
                "受光模式下的方向光强度。0 = 只剩环境光（很平），1 左右开始有明显的明暗交界。",
                new AcceptableValueRange<float>(0f, 3f)));

        _pitch = cfg.Bind(
            SectionName,
            KeyPitch,
            -30f,
            new ConfigDescription(
                "视角俯仰（度）。本作是 2.5D：地面与角色贴图都是微微俯视画的，"
                + "3D 模型完全立着会像「平视的人站在俯视的地图上」。"
                + "实测 <b>负数才对</b>：-30 左右像俯瞰，正数反而是从下往上看她。0 = 完全立正。",
                new AcceptableValueRange<float>(-60f, 45f)));

        _enable.SettingChanged += (_, _) => Apply();
        _path.SettingChanged += (_, _) => Apply();
        _scale.SettingChanged += (_, _) => Apply();
        _yOffset.SettingChanged += (_, _) => Apply();
        _yaw.SettingChanged += (_, _) => Apply();
        _idleClip.SettingChanged += (_, _) => Apply();
        _moveClip.SettingChanged += (_, _) => Apply();
        _attackClip.SettingChanged += (_, _) => Apply();
        _animeSpeed.SettingChanged += (_, _) => Apply();
        _brightness.SettingChanged += (_, _) => Apply();
        _facing.SettingChanged += (_, _) => Apply();
        _walkSlow.SettingChanged += (_, _) => Apply();
        _lit.SettingChanged += (_, _) => Apply();
        _light.SettingChanged += (_, _) => Apply();
        _pitch.SettingChanged += (_, _) => Apply();
    }

    internal static void Apply()
    {
        // 先同步所有镜像字段：即使不重新加载模型，调参（缩放/偏移/角度）也要立刻生效。
        bool wasEnabled = Enabled;
        bool wasLit = GltfLoader.LitMode;
        string previousPath = _path?.Value ?? "";

        ScaleMul = _scale?.Value ?? 1f;
        YOffset = _yOffset?.Value ?? 0f;
        Yaw = _yaw?.Value ?? 180f;
        IdleClipName = _idleClip?.Value ?? "Normal_Idle";
        MoveClipName = _moveClip?.Value ?? "Move_Ing";
        AttackClipName = _attackClip?.Value ?? "Normal_Attack_Ing";
        AnimeSpeed = _animeSpeed?.Value ?? 1f;
        Brightness = _brightness?.Value ?? 0.5f;
        WalkSlow = _walkSlow?.Value ?? 1.8f;
        GltfLoader.Brightness = Brightness;
        GltfLoader.LitMode = string.Equals(_lit?.Value, "受光（有明暗）", StringComparison.Ordinal);
        GltfLoader.LightIntensity = _light?.Value ?? 1f;
        Pitch = _pitch?.Value ?? -30f;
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

        // 材质模式只能在建材质时定，切换必须重载模型（几秒）。
        if (_loader is not null && wasLit != GltfLoader.LitMode) {
            Report("material mode changed, reloading");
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

    internal static void SetWalkSlow(float value)
    {
        if (_walkSlow is not null) {
            _walkSlow.Value = Mathf.Clamp(value, 1f, 4f);
            SaveIfNeeded(_walkSlow);
        }

        Apply();
    }

    /// <summary>true = 受光（有明暗），false = 平光。会重载模型。</summary>
    internal static void SetLit(bool on)
    {
        if (_lit is not null) {
            _lit.Value = on ? "受光（有明暗）" : "平光（扁平，颜色准确）";
            SaveIfNeeded(_lit);
        }

        Apply();
    }

    internal static void SetLightIntensity(float value)
    {
        if (_light is not null) {
            _light.Value = Mathf.Clamp(value, 0f, 3f);
            SaveIfNeeded(_light);
        }

        Apply();
    }

    internal static void SetPitch(float value)
    {
        if (_pitch is not null) {
            _pitch.Value = Mathf.Clamp(value, -60f, 45f);
            SaveIfNeeded(_pitch);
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
        RestorePcSprite();
        _pcCard = null;

        try {
            GltfLoader.DestroyLight();
        }
        catch (Exception) {
            // 退出阶段
        }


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
        _moveIdleTime = 0f;
        _wasAttacking = false;
        _attackPlaying = false;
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
                _pcCard = null;
                return;
            }

            _warnedNoActor = false;
            _pcCard = actor.owner;
            SetVisible(true);
            HidePcSprite(actor);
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

    // ── 隐藏原版主角 ────────────────────────────────────────────────────────
    //
    // 三个都不能用（都实测/源码核过）：
    //  • actor.gameObject.SetActive(false) —— CardRenderer.Draw 每帧先 SetActive(true)，
    //    CardActor.OnRender 自己再 SetActive(true)，关掉下一帧就被打回来，只会闪一下。
    //  • CharaActor.OnRender 里 sr.enabled=false —— 下一帧 OnRender 会 SetVisible(true)，
    //    而 SetVisible 只在 visible 标志变化时才写 sr.enabled，所以「直接写 enabled」其实
    //    能撑住，但只能用在我们自己控制的时机上。
    //  • 只藏 sr —— 帽子和手持物走 RenderData.Draw 的立即绘制，跟 sr 无关。
    //
    // 实际做法分三处：
    //  1) 这里每帧把 sr / sr2 关掉（PCC 的身体就是这两个 SpriteRenderer）；
    //  2) CharaActorPCC.OnRender 被 Model3DHidePatch 跳过（身体、武器 tile、BCS 皮肤覆盖都不画）；
    //  3) 帽子由 Model3DHidePatch 跳过 CharaRenderer.DrawHat。
    private static void HidePcSprite(CardActor actor)
    {
        if (actor.sr is not null && actor.sr.enabled) {
            actor.sr.enabled = false;
        }

        if (actor.sr2 is not null && actor.sr2.enabled) {
            actor.sr2.enabled = false;
        }
    }

    /// <summary>恢复主角的贴图绘制。开关关闭 / 卸载模型时调用。</summary>
    private static void RestorePcSprite()
    {
        try {
            var actor = ResolvePcActor();
            if (actor?.sr is not null) {
                actor.sr.enabled = true;
            }

            if (actor?.sr2 is not null) {
                actor.sr2.enabled = true;
            }
        }
        catch (Exception) {
            // 读档 / 退出到标题：actor 已经没了，没什么可恢复的
        }
    }

    // 这一帧的主角（OnPreCull 里更新）。渲染补丁不能现读 EClass.pc 的 getter：
    // 它在读档 / 换场景时会抛，而且 Chara.IsPC 是 `this == EClass.player.chara`，
    // 一样会踩到 player 为 null。
    private static Card? _pcCard;

    /// <summary>这个角色此刻是否由 3D 模型代替（供渲染补丁判断要不要跳过原版绘制）。</summary>
    internal static bool HidesPc(Card? card)
    {
        return Enabled && card is not null && ReferenceEquals(card, _pcCard);
    }

    private static void Follow(CardActor actor)
    {
        var root = _loader!.Root;
        Transform dst = root.transform;

        float s = _loader.UnitScale * ScaleMul;

        // 站姿基准 = 原版精灵的落点，也就是 CharaRenderer.UpdatePosition 写进
        // EClass.player.position 的那个 position（= 格子 Point.Position + 补间进度）。
        // 不能改用 actor.transform.position：那个值在 PCC 上是
        // p + data.offset + SubPassData.offset，而 SubPassData 每个部件都不一样
        // （实测同一格静止时会跳到 0.41 / 0.93 两个值），拿它当基准模型就会忽沉忽浮。
        Vector3 feet = ResolveFeet(actor);

        // 模型的局部原点不在脚底：骨骼最低点在原点下方 BoneMinY，按缩放抬回脚底。
        float groundLift = -_loader.BoneMinY * s;

        // 水平要再右移半个精灵宽：原版角色精灵是「底左 pivot」，
        // Point.Position 给的是精灵的<b>左下角</b>而不是中心 —— 所以视觉中心在 +半个宽。
        // （BCS 自己换算中心锚点时 y 加的就是同一个值 0.64，见 AcsSpritePresenter。）
        // 模型的原点在两脚中间，属于「中心」，因此必须补这一跳，否则整体偏左半个身位。
        float halfW = ResolveSpriteHalfWidth();

        dst.position = new Vector3(
            feet.x + halfW,
            feet.y + ResolveFeetLift() + YOffset + groundLift,
            feet.z - DepthForward);

        // root 的 localScale.x 被 loader 设成 -1（右手→左手），这里只叠倍率，符号不要动。
        dst.localScale = new Vector3(-s, s, s);

        // 先按朝向转，再整体后仰（世界 X 轴）：后仰必须发生在世界空间，
        // 否则角色一转身，"后仰"就成了侧倒。
        dst.rotation = Quaternion.Euler(Pitch, 0f, 0f) * Quaternion.Euler(0f, ResolveYaw(feet), 0f);
    }

    private static float? _spriteHalfWidth;

    /// <summary>
    /// 原版角色精灵的半宽（世界单位）。普通角色那份 <c>RenderData/chara</c> 是网格大小的一半，
    /// 实测 0.64；<c>custom_chara</c> 的 offset 也正好是 chara 的 offset 加这一份。
    /// 取不到就退回 0.64（同一份资源的实测值）。
    /// </summary>
    private static float ResolveSpriteHalfWidth()
    {
        if (_spriteHalfWidth is float cached) {
            return cached;
        }

        const float Known = 0.64f;
        try {
            var data = ResourceCache.Load<RenderData>("Scene/Render/Data/chara");
            var size = data?.pass?.pmesh?.size.x ?? 0f;
            if (size > 0.01f) {
                _spriteHalfWidth = size * 0.5f;
                Report("sprite half width = " + _spriteHalfWidth.Value.ToString("0.###"));
                return _spriteHalfWidth.Value;
            }
        }
        catch (Exception) {
            // 资源库还没起来
        }

        return Known;
    }

    private static float? _feetLift;

    /// <summary>
    /// <c>Point.Position()</c> 的 y 不是脚底：原版角色精灵是「底左 pivot」，
    /// 靠 RenderData 的 offset.y 把脚抬到地板面上。普通角色那一份（<c>chara</c>）实测 0.30 ——
    /// BCS 自己换算中心锚点时也是这个数（<c>custom_chara</c> = 0.30 + 半身高 0.64 = 0.94）。
    /// <para>
    /// 这里读原版资源而不是写死：取值失败才退回 0.30（同一份数据的实测值）。
    /// </para>
    /// </summary>
    private static float ResolveFeetLift()
    {
        if (_feetLift is float cached) {
            return cached;
        }

        const float Known = 0.30f;
        try {
            var data = ResourceCache.Load<RenderData>("Scene/Render/Data/chara");
            if (data is not null) {
                _feetLift = data.offset.y;
                Report("feet lift = " + data.offset.y.ToString("0.###") + " (RenderData/chara offset.y)");
                return data.offset.y;
            }
        }
        catch (Exception) {
            // 资源库还没起来
        }

        return Known;
    }

    /// <summary>
    /// 主角这一帧的落点（世界坐标，y 就是脚底所在的平面）。
    /// 优先用原版算好的 <c>EClass.player.position</c>（带补间、相机也读它）；
    /// 场景刚加载 / 还没同步时退回 actor 自己的位置。
    /// </summary>
    private static Vector3 ResolveFeet(CardActor actor)
    {
        try {
            var player = EClass.player;
            var pc = EClass.pc;
            if (player is not null && pc is not null && pc.isSynced) {
                Vector3 p = player.position;
                if (!float.IsNaN(p.x) && !float.IsNaN(p.y) && !float.IsNaN(p.z)) {
                    return p;
                }
            }
        }
        catch (Exception) {
            // EClass.pc / player 在换场景、读档期间会抛
        }

        return actor.transform.position;
    }

    // 走一步的减速：由 Model3DWalkPatch 在 Chara._Move 成功后调用。
    /// <summary>
    /// 把这一步真的走慢：向原版 <c>EClass.player.renderExtraTime</c> 叠加额外时间。
    ///
    /// <para>
    /// 这个字段是原版给「斜向移动」用的（<c>Chara._Move</c> 里按 actTime × diagonalSpeed 写），
    /// 语义是<b>把手上一格补间拉长</b>：<c>Playing.Update</c> 每帧扣它，扣到 0 之前
    /// <c>FixedUpdate</c> 整局不推进。所以玩家按住方向键也是走完这一格才迈下一步 ——
    /// 这才是「实际移动比原版慢」，而不是只把走路动画放慢。
    /// </para>
    ///
    /// <para>
    /// <b>必须在 <c>_Move</c> 内部（补间开始之前）写</b>：渲染器的这一步时长只在
    /// <c>movePoint != owner.pos</c> 的那一帧取一次 <c>owner.actTime + renderExtraTime</c>。
    /// 晚一帧写就只是「走完之后世界停一下」，看着是一顿一顿，而不是整体走慢。
    /// </para>
    /// </summary>
    internal static void OnPcMoved(Chara? pc)
    {
        if (!Enabled || pc is null || WalkSlow <= 1.001f) {
            return;
        }

        try {
            var player = EClass.player;
            if (player is null) {
                return;
            }

            float extra = Mathf.Max(0.05f, pc.actTime) * (WalkSlow - 1f);
            player.renderExtraTime += extra;
        }
        catch (Exception) {
            // 读档 / 换场景：这一帧不加，不影响别的
        }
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


    // ── 动画状态：移动粘滞 + 攻击一次性 ────────────────────────────────────
    //
    // 走路"卡动作"的根因：原版 CharaRenderer.isMoving 在每格补间结束那一帧变 false，
    // 下一格开始又变 true。3D 模型这边每次 moving 翻转都会 Play() 切 clip 并从 0 重播，
    // 于是持续走路时 move/idle 来回抖（日志里实测每格一对 Move_Ing/Normal_Idle）。
    // 修法：移动信号消失后不立刻回 idle，先保持 move 一小段时间（粘滞）。
    private const float MoveSticky = 0.18f;
    private static float _moveIdleTime;

    // 攻击是一次性动作：只在「没在攻击 → 正在攻击」的上升沿触发一次，
    // 之后靠动画自己的时长播完，不跟着 IsMeleeActive 反复重播。
    private static bool _wasAttacking;

    private static void Animate(CardActor actor)
    {
        var animator = _animator!;
        var owner = actor.owner as Chara;

        // 光环自转与动作状态无关，放在所有分支之前（攻击 early-return 也照转）。
        _loader!.SpinHalo(HaloSpinSpeed * Time.deltaTime);

        bool movingRaw = IsMoving(actor.owner);
        // 粘滞：只要还在动就把计时清零；停下后计时累加，超过阈值才承认"真的停了"。
        if (movingRaw) {
            _moveIdleTime = 0f;
        }
        else {
            _moveIdleTime += Time.deltaTime;
        }

        bool moving = movingRaw || _moveIdleTime < MoveSticky;

        // 攻击判定：melee / ranged / magic 任一处于活动窗口。
        bool attacking = false;
        if (owner is not null && !string.IsNullOrEmpty(AttackClipName)) {
            try {
                attacking = ACS.Frame.PlayState.IsMeleeActive(owner)
                            || ACS.Frame.PlayState.IsRangedActive(owner)
                            || ACS.Frame.PlayState.IsMagicCombatActive(owner);
            }
            catch (Exception) {
                // 战斗状态读取失败就当没攻击，不影响 idle/move
            }
        }

        // 上升沿：切到攻击 clip，从头播。下降沿不主动切 —— 让攻击动画自己播完。
        bool attackStart = attacking && !_wasAttacking;
        _wasAttacking = attacking;

        if (attackStart) {
            var atk = animator.Find(AttackClipName);
            if (atk is not null) {
                animator.Play(atk, restart: true);
                Report("clip -> " + atk.Name + " (attack start)");
                _attackPlaying = true;
                _attackElapsed = 0f;
                _attackDuration = atk.Duration;
            }
        }

        // 攻击期间不切 idle/move；按 glTF 原速播满一个 clip 时长后自动退出。
        // 注意 animator 是循环的（Tick 里对时长取模），不能用 Current==atk 判断"播完"。
        if (_attackPlaying) {
            _attackElapsed += Time.deltaTime;
            if (_attackElapsed >= _attackDuration) {
                _attackPlaying = false;
            }
            else {
                animator.Tick(Time.deltaTime);
                _loader!.SyncOutline();
                return;
            }
        }

        var desired = animator.Find(moving ? MoveClipName : IdleClipName)
                      ?? animator.Find(IdleClipName)
                      ?? (animator.Clips.Count > 0 ? animator.Clips[0] : null);

        if (animator.Play(desired)) {
            Report("clip -> " + (desired?.Name ?? "<null>") + " (moving=" + moving + ")");
        }

        // 播放速率分两种：
        // - 走路：按「PC 实际走一格耗时」自适应。减速后一格耗时 = actTime × WalkSlow
        //   （减速靠 renderExtraTime 拉长同一段补间），所以这里也要乘进去，
        //   否则步子变慢、动画还在按原速播，就成了「滑步」。
        //   一格推进半个 walk 循环：rate = clipDuration * 0.5 / 一格耗时。
        // - 站立：直接用 AnimeSpeed（idle 本来就和位移无关）。
        // 都用真实时间，不乘 RenderObject.gameSpeed（那是整局倍速，最高能到 10）。
        float rate = AnimeSpeed;
        if (moving) {
            float clipDur = desired?.Duration ?? 0.6f;
            if (clipDur > 0.01f) {
                float stepTime = Mathf.Max(0.05f, ResolveActTime()) * Mathf.Max(1f, WalkSlow);
                rate = clipDur * 0.5f / stepTime * AnimeSpeed;
            }
        }

        animator.Tick(Time.deltaTime * Mathf.Max(0.01f, rate));

        // 描边外壳是一份独立的骨架副本，必须把这一帧的骨骼姿态抄过去。
        _loader!.SyncOutline();
    }

    private static bool _attackPlaying;
    private static float _attackElapsed;
    private static float _attackDuration;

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
        // EClass.pc 的 getter 在标题画面 / 读档 / 换场景时本身会抛 NullReferenceException，
        // 这里必须自己吞掉：早先没包 try，进存档前刷了 1 万多条 frame failed。
        try {
            var pc = EClass.pc;
            if (pc is null) {
                return null;
            }

            return (pc.renderer as CardRenderer)?.actor;
        }
        catch (Exception) {
            return null;
        }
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
        sb.Append(" | idle='").Append(IdleClipName).Append("' move='").Append(MoveClipName)
          .Append("' attack='").Append(AttackClipName).Append('\'');
        sb.Append(" | 动画速度×").Append(AnimeSpeed.ToString("0.##"));
        sb.Append(" | 移动减速×").Append(WalkSlow.ToString("0.##"))
          .Append(" | 光环").Append(HaloSpinSpeed.ToString("0")).Append("°/s");
        sb.Append(" | 材质=").Append(GltfLoader.LitMode ? "受光" : "平光")
          .Append("×").Append(Brightness.ToString("0.##"));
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
