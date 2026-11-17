using System;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace ACS.Experimental;

/// <summary>
/// 实验性 3D 探针：在主角脚边画两个立方体，用来回答「3D 模型能不能正确参与本作的深度排序」。
///
/// <para>
/// <b>为什么需要这个探针</b>：本作没有 sortingOrder 排序，所有精灵都是 XY 平面的 quad，
/// 深度全塞在 z（<c>Point.Position()</c> 里 <c>z = 1000 + screenX*w.x + screenY*w.z</c>）。
/// 也就是说遮挡关系只可能来自深度缓冲。如果原版角色 shader 没开 ZWrite，
/// 那 3D 模型无论怎么摆都会盖在所有东西上面 —— 这条路当场作废，得改 RenderTexture 方案。
/// 这个探针就是为了在写一千多行 glTF 解析之前，用两百行代码把这件事验掉。
/// </para>
///
/// <para>
/// <b>要看的三个结果</b>：
/// <list type="number">
/// <item>立方体<b>被墙挡住</b>（走到墙 / 树后面看）→ 深度排序可用，A 路线成立；</item>
/// <item>立方体<b>永远浮在最上层</b> → 原版精灵不写深度，A 路线要改成 RT + 贴片；</item>
/// <item>立方体被地板 / 墙<b>切成一条线</b> → 深度可用但模型厚度跨了 z 层，必须压扁（slab 模式验证）。</item>
/// </list>
/// </para>
///
/// <para>
/// <b>为什么不挂 Harmony patch</b>：<c>CharaActorPCC.OnRender</c> 上已经有 BCS 自己的 postfix
/// （Priority.First），而 Harmony 对多个 postfix 的执行顺序不直观；BCS 还会在这之后挪
/// <c>actor.transform.position</c>（NPC 对齐偏移）。在 postfix 里读位置会读到「挪之前」的值，
/// 立方体会永久偏一截。改用 <c>Camera.onPreCull</c>：这时本帧所有 transform 都已定型、
/// 且还没开始渲染，与 patch 顺序完全无关。顺带连 patch 都不用挂，对渲染路径零侵入。
/// </para>
///
/// <para>
/// <b>回退</b>：默认关。关掉 = 不创建任何对象；整个功能就在 <c>src/Experimental/</c> 一个目录里，
/// 删掉目录 + <c>BcsConfig</c> 里两行挂接即可完全移除。
/// </para>
/// </summary>
internal static class Probe3D
{
    /// <summary>配置页分组名。与 <c>BcsConfig</c> 里其它分组并列，排在最后。</summary>
    internal const string SectionName = "实验：3D 模型";

    private const string KeyEnable = "3D探针";

    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("BCS/probe3d");

    private static ConfigEntry<bool>? _enable;

    /// <summary>开关镜像，只由 <see cref="Apply"/> 写（与 BcsConfig 的单一真值约定一致）。</summary>
    internal static bool Enabled { get; private set; }

    /// <summary>true = 把整体 z 压到 5%（薄片模式），用来对比「厚度导致的切片」。</summary>
    internal static bool SlabMode;

    /// <summary>单个立方体的边长（世界单位）。角色身高约 1.3，0.4 大约是小腿高度。</summary>
    internal static float CubeSize = 0.4f;

    private static GameObject? _root;
    private static Material? _matA;
    private static Material? _matB;
    private static string _matNameA = "<none>";
    private static string _matNameB = "<none>";
    private static bool _envLogged;
    private static bool _subscribed;

    /// <summary>两个立方体左右的横向偏移。放 ±0.7 是为了让它们<b>贴在角色身体两侧</b>：
    /// 既能和角色比身高，又不会和角色自己的 sprite quad 重叠导致 z-fighting 干扰判断。</summary>
    private const float SideOffset = 0.7f;

    // ---------------- 配置 ----------------

    /// <summary>绑定设置项。由 <c>BcsConfig.Init</c> 在绑定完自己的项、调 Apply 之前调一次。</summary>
    internal static void Bind(ConfigFile cfg)
    {
        _enable = cfg.Bind(
            SectionName,
            KeyEnable,
            false,
            new ConfigDescription(
                "实验性功能，默认关。打开后在主角左右两侧各画一个测试立方体（紫=无光照、白=受光），"
                + "用来验证 3D 物体能否被墙正确遮挡、以及模型厚度会不会被地板切片。"
                + "关掉 = 不创建任何对象，与本功能不存在时完全一致。"
                + "命令：ACS.Probe3D on|off|cube|slab|size <n>|info"));
        _enable.SettingChanged += (_, _) => Apply();
    }

    /// <summary>把配置值推到 <see cref="Enabled"/>；关掉时立即销毁所有对象并退订回调。</summary>
    internal static void Apply()
    {
        bool enabled = _enable?.Value ?? false;
        if (enabled == Enabled) {
            // 值没变也要保证订阅存在（例如 Init 阶段 Enabled 默认 false 而配置为 true 时不会走到这）
            if (enabled) {
                Subscribe();
            }

            return;
        }

        Enabled = enabled;
        if (Enabled) {
            Subscribe();
            Report("enabled（尺寸 " + CubeSize.ToString("0.###") + "，模式 " + (SlabMode ? "薄片" : "立方体") + "）");
        }
        else {
            Unsubscribe();
            Teardown();
            Report("disabled");
        }
    }

    /// <summary>控制台命令写入口。走 ConfigEntry，与配置页开关同一条路径（不会被下一次 Apply 覆盖）。</summary>
    internal static void SetEnabled(bool on)
    {
        if (_enable is not null && _enable.Value != on) {
            _enable.Value = on;

            // 与 BcsConfig.Set 同理：插件 ConfigFile 的 SaveOnConfigSet 是关的，不显式存一重启就没了。
            if (!_enable.ConfigFile.SaveOnConfigSet) {
                _enable.ConfigFile.Save();
            }
        }

        Apply();
    }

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

    // ---------------- 每帧定位 ----------------

    /// <summary>
    /// 每帧渲染前把立方体摆到主角身上。
    ///
    /// 顺序保证：<c>onPreCull</c> 晚于所有 Update / LateUpdate / 各 Harmony postfix，
    /// 早于剔除与绘制，因此读到的是本帧<b>最终</b>的 actor 位置（含 BCS 的对齐偏移）。
    /// 每个相机都会回调一次，函数是幂等的，重复摆没有代价。
    /// </summary>
    private static void OnPreCull(Camera cam)
    {
        if (!Enabled) {
            return;
        }

        try {
            var actor = ResolvePcActor();
            if (actor is null) {
                Hide();
                return;
            }

            EnsureScene();
            if (_root == null) {
                return;
            }

            Transform src = actor.transform;
            _root.SetActive(true);
            _root.transform.position = src.position;
            _root.transform.rotation = Quaternion.identity;
            // 薄片模式：只压 z。相机是沿 Z 的正交投影，压扁在画面上完全看不出来，
            // 只影响深度写入的范围 —— 这正是要对比的变量。
            _root.transform.localScale = new Vector3(1f, 1f, SlabMode ? 0.05f : 1f);

            if (!_envLogged) {
                _envLogged = true;
                LogEnv(src);
            }
        }
        catch (Exception ex) {
            // 探针绝不能把渲染路径弄崩：这里失败只意味着看不到立方体。
            AcsMod.WarnThrottled("[BCS] probe3d", "[BCS] probe3d failed: " + ex);
        }
    }

    /// <summary>
    /// 取主角的 actor（<c>CharaActorPCC</c>）。actor 可能为 null（不在当前地图 / 池里没有）。
    /// 注意 <c>EClass.pc</c> 本身在模组刷新、读档、场景初始化期间会抛，所以整段都在 try 内。
    /// </summary>
    private static CardActor? ResolvePcActor()
    {
        var pc = EClass.pc;
        if (pc is null) {
            return null;
        }

        var renderer = pc.renderer as CardRenderer;
        return renderer?.actor;
    }

    private static void Hide()
    {
        if (_root != null) {
            _root.SetActive(false);
        }
    }

    // ---------------- 对象构造 ----------------

    private static void EnsureScene()
    {
        if (_root != null) {
            return;
        }

        _root = new GameObject("BCS_Probe3D");
        // 不进场景保存：纯运行时对象，读档 / 切场景时随场景卸载，下一帧自动重建。
        _root.hideFlags = HideFlags.DontSave;

        MakeCube(_root.transform, "unlit", new Vector3(-SideOffset, 0f, 0f), Color.magenta);
        MakeCube(_root.transform, "lit", new Vector3(SideOffset, 0f, 0f), new Color(0.85f, 0.85f, 0.85f));

        Report($"spawned: unlit='{_matNameA}' lit='{_matNameB}' size={CubeSize:0.###} slab={SlabMode}");
    }

    private static void MakeCube(Transform parent, string tag, Vector3 localPos, Color color)
    {
        // 用内置 primitive 而不是手搓 mesh：绕序一定是 Unity 认可的方向，
        // 免得「看不见」到底是背面剔除还是根本没画上去都分不清。
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "BCS_Probe3D_" + tag;
        go.hideFlags = HideFlags.DontSave;

        // primitive 自带 BoxCollider；探针绝不能参与物理（会被踩、会被墙挤）。
        var collider = go.GetComponent<Collider>();
        if (collider != null) {
            UnityEngine.Object.Destroy(collider);
        }

        go.transform.SetParent(parent, worldPositionStays: false);
        go.transform.localPosition = localPos;
        go.transform.localScale = Vector3.one * CubeSize;

        // primitive 的网格来自 unity default resources；万一被裁掉，CreatePrimitive 会给出空 MeshFilter，
        // 表现是「什么都看不见」——那会被误判成「深度排序不行」。所以先量一下顶点数记进日志。
        int verts = 0;
        var mf = go.GetComponent<MeshFilter>();
        if (mf != null && mf.sharedMesh != null) {
            verts = mf.sharedMesh.vertexCount;
        }

        var mr0 = go.GetComponent<MeshRenderer>();
        if (mr0 != null) {
            // 探针不该往外投影，也不该被场景灯光投射阴影（可能根本没有阴影管线，纯防意外）。
            mr0.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr0.receiveShadows = false;
        }

        Report("cube '" + tag + "' verts=" + verts);

        var mat = BuildMaterial(color, lit: tag == "lit", out string shaderName);
        if (tag == "lit") {
            _matB = mat;
            _matNameB = shaderName;
        }
        else {
            _matA = mat;
            _matNameA = shaderName;
        }

        if (mat is null) {
            return;
        }

        var mr = go.GetComponent<MeshRenderer>();
        if (mr != null) {
            // sharedMaterial：探针只有这一个实例，不需要每渲染器复制一份。
            mr.sharedMaterial = mat;
        }
    }

    /// <summary>无光照链：只要能看见几何体就是成功，与场景有没有灯无关。</summary>
    private static readonly string[] UnlitChain =
    {
        "Unlit/Color", "Unlit/Texture", "Sprites/Default", "Custom/Sprite", "Standard",
    };

    /// <summary>受光链：验证本作有没有可用的 3D 光照 shader（Standard 之类）。</summary>
    private static readonly string[] LitChain =
    {
        "Standard", "Legacy Shaders/Diffuse", "Legacy Shaders/Transparent/Diffuse",
        "Legacy Shaders/Transparent/VertexLit", "Unlit/Color",
    };

    /// <summary>启动时把这张表逐条探一遍写进日志 —— 这就是「本作还剩哪些 3D shader」的答案。</summary>
    private static readonly string[] ProbeShaders =
    {
        "Standard", "Unlit/Color", "Unlit/Texture", "Sprites/Default",
        "Legacy Shaders/Diffuse", "Legacy Shaders/Transparent/Diffuse",
        "Legacy Shaders/Transparent/VertexLit", "Legacy Shaders/VertexLit",
        "Custom/Sprite", "Custom/Quad", "Custom/Obj", "Custom/QuadPCC",
    };

    private static Material? BuildMaterial(Color color, bool lit, out string shaderName)
    {
        shaderName = "<none>";
        string[] chain = lit ? LitChain : UnlitChain;

        foreach (string candidate in chain) {
            Shader? shader = null;
            try {
                shader = Shader.Find(candidate);
            }
            catch (Exception) {
                // Shader.Find 理论上不抛，兜一手
            }

            if (shader is null) {
                continue;
            }

            var mat = new Material(shader) { name = "BCS_Probe3D_" + candidate };
            shaderName = candidate;

            if (mat.HasProperty("_Color")) {
                mat.SetColor("_Color", color);
            }

            // Unlit/Texture 之类靠 _MainTex 取色：没有贴图就填白，免得采样到默认的灰。
            if (mat.HasProperty("_MainTex") && mat.GetTexture("_MainTex") == null) {
                mat.SetTexture("_MainTex", Texture2D.whiteTexture);
            }

            // Standard 在无光场景里会全黑：开自发光保证「看得见」，
            // 否则和「根本没画上去」分不清。
            if (mat.HasProperty("_EmissionColor")) {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", color * 0.6f);
            }

            mat.renderQueue = 2000;   // Geometry：先于半透明绘制，且写深度
            return mat;
        }

        Report("no usable shader found for '" + (lit ? "lit" : "unlit") + "' chain");
        return null;
    }

    // ---------------- 清理 ----------------

    internal static void Teardown()
    {
        if (_root != null) {
            UnityEngine.Object.Destroy(_root);
            _root = null;
        }

        if (_matA != null) {
            UnityEngine.Object.Destroy(_matA);
            _matA = null;
        }

        if (_matB != null) {
            UnityEngine.Object.Destroy(_matB);
            _matB = null;
        }

        _matNameA = "<none>";
        _matNameB = "<none>";
        _envLogged = false;
    }

    // ---------------- 诊断 ----------------

    /// <summary>重新打一遍环境快照（<c>ACS.Probe3D info</c>）。</summary>
    internal static void DumpEnv()
    {
        _envLogged = false;
        Report("--- env dump requested ---");
    }

    private static void LogEnv(Transform actorTransform)
    {
        try {
            var cam = Camera.main;
            var sb = new StringBuilder();

            if (cam != null) {
                Transform ct = cam.transform;
                sb.Append("cam='").Append(cam.name).Append('\'')
                  .Append(" ortho=").Append(cam.orthographic)
                  .Append(" size=").Append(cam.orthographicSize.ToString("0.###"))
                  .Append(" near=").Append(cam.nearClipPlane.ToString("0.####"))
                  .Append(" far=").Append(cam.farClipPlane.ToString("0.####"))
                  .Append(" pos=").Append(V(ct.position))
                  .Append(" rot=").Append(V(ct.eulerAngles))
                  .Append(" path=").Append(cam.renderingPath)
                  .Append(" mask=").Append(cam.cullingMask)
                  // 若本作是「低分辨率 RT + 放大」渲染，3D 模型也会被一起像素化 ——
                  // 这一点直接决定后续要不要在 RT 里单独以高分辨率画模型。
                  .Append(" camRes=").Append(cam.pixelWidth).Append('x').Append(cam.pixelHeight)
                  .Append(" screen=").Append(Screen.width).Append('x').Append(Screen.height)
                  .Append(" rt=").Append(cam.targetTexture != null
                      ? cam.targetTexture.width + "x" + cam.targetTexture.height
                      : "none");
            }
            else {
                sb.Append("cam=<null>");
            }

            sb.Append(" | gpu=").Append(SystemInfo.graphicsDeviceType)
              .Append(" sm=").Append(SystemInfo.graphicsShaderLevel);
            Report(sb.ToString());

            // 深度精度：非 reversed、24 位深度的经典估算 Δz ≈ z²/(near·2^24)·far/(far−near)。
            // 这是「模型厚度能不能小于一格 z」的唯一依据；用实测 near/far 算，不猜。
            if (cam != null) {
                double z = actorTransform.position.z;
                double near = cam.nearClipPlane;
                double far = cam.farClipPlane;
                double res = (near > 1e-4 && far > near)
                    ? z * z / (near * 16777216.0) * (far / (far - near))
                    : -1.0;
                Report($"depth actorZ={z:0.###} tileZ={TileZ()} estRes={res:0.######}");
            }

            // 着色器盘点：本作到底还剩哪些 3D shader。
            var found = new StringBuilder("shaders ");
            foreach (string name in ProbeShaders) {
                bool ok;
                try {
                    ok = Shader.Find(name) != null;
                }
                catch (Exception) {
                    ok = false;
                }

                found.Append(name).Append('=').Append(ok ? "OK" : "null").Append("  ");
            }
            Report(found.ToString());

            Report("actor pos=" + V(actorTransform.position)
                   + " scale=" + V(actorTransform.localScale)
                   + " probeRoot=" + (_root != null ? V(_root.transform.position) : "<none>")
                   + " slab=" + SlabMode);
        }
        catch (Exception ex) {
            Report("env dump failed: " + ex.Message);
        }
    }

    private static string TileZ()
    {
        try {
            var pos = EClass.pc?.pos;
            if (pos is null) {
                return "?";
            }

            // Position() 返回类内共享缓存的 ref，立刻取值，别持引用。
            return pos.Position().z.ToString("0.###");
        }
        catch (Exception) {
            return "?";
        }
    }

    private static string V(Vector3 v)
        => "(" + v.x.ToString("0.###") + "," + v.y.ToString("0.###") + "," + v.z.ToString("0.###") + ")";

    /// <summary>
    /// 探针专用日志：<b>不看「诊断日志」开关</b>（探针本身就是诊断，要求玩家再去开另一个开关没意义）。
    /// 独立 log source，名字在日志里一眼能筛出探针输出。
    /// </summary>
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
