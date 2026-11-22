using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ACS.Experimental.Gltf;

/// <summary>
/// 把 <see cref="GltfFile"/> 建成一棵 Unity GameObject 树。
///
/// <para>
/// <b>坐标系</b>：glTF 是右手 Y-up，Unity 是左手 Y-up。两者对 +Z 的视觉解释相反，
/// 所以整个模型要沿一个轴镜像。做法是把镜像放在<b>根节点的 <c>localScale.x = -1</c></b> 上，
/// 网格顶点、bindpose、骨骼 TRS 全部保持 glTF 原值 —— 这是 UnityGLTF 的做法，也是唯一不用
/// 手工推导「四元数如何共轭」的写法。
/// </para>
///
/// <para>
/// <b>为什么放根节点而不是烘焙进顶点</b>：Unity 的蒙皮结果 = <c>boneWorld * bindpose * v</c>，
/// <b>不乘 renderer 自己的 transform</b>。骨骼在这根镜像节点之下 → 每个 <c>boneWorld</c> 都带镜像
/// → 整体镜像。把镜像烘焙进顶点、却让骨骼保持不镜像，网格就会和骨骼错位。
/// 代价：<c>SkinnedMeshRenderer</c> 的包围盒得手动放大，否则会被视锥错误剔除。
/// </para>
/// </summary>
internal sealed class GltfLoader
{
    private readonly GltfFile _file;
    private readonly GltfRoot _root;
    private readonly List<string> _notes = new();

    /// <summary>node 索引 → Transform。这是骨骼 / 动画通道的寻址表。</summary>
    internal Transform?[] NodeTransforms { get; }

    /// <summary>建好的所有网格渲染器（含身体、光环、武器）。</summary>
    internal List<SkinnedMeshRenderer> Renderers { get; } = new();

    /// <summary>建好时创建的贴图，卸载时要逐个 Destroy，否则切图累积显存。</summary>
    internal List<Texture2D> Textures { get; } = new();

    /// <summary>根节点：外面只挂这一个，缩放/位置/朝向由宿主控制。</summary>
    internal GameObject Root { get; }

    /// <summary>角色的统一缩放。模型身高归一到约 1.0 世界单位（与原版 PCC 视觉齐肩）。</summary>
    internal float UnitScale { get; private set; } = 1f;

    /// <summary>骨骼包围盒的最低点（模型自身坐标）。模型原点通常不在脚底，落地要按它补偿。</summary>
    internal float BoneMinY { get; private set; }

    /// <summary>绑定姿态下所有顶点的包围盒（模型自身坐标，未乘 UnitScale）。</summary>
    internal Bounds BindBounds { get; private set; }

    internal IReadOnlyList<string> Notes => _notes;

    // ---------------- 描边（反向外壳） ----------------

    /// <summary>描边外壳根节点（挂在 <see cref="Root"/> 下，随它一起显隐）。</summary>
    internal GameObject? OutlineRoot { get; private set; }

    /// <summary>原模型骨骼 → 外壳骨骼 的对应表，每帧同步局部 TRS。</summary>
    private readonly List<(Transform Src, Transform Dst)> _outlinePairs = new();

    private readonly List<Material> _outlineMats = new();

    /// <summary>
    /// 头上的光环节点。glTF 的 33 条动画里光环 0 条通道（实测），也就是模型自己不会转 ——
    /// 网页播放器/原游戏是另外让它转的。这里留出来由宿主每帧给它加自转。
    /// </summary>
    internal readonly List<Transform> HaloNodes = new();

    /// <summary>
    /// 光环整组的父节点。它的局部 Z 轴正好是模型的竖直轴（实测四元数 0.5,0.5,0.5,-0.5），
    /// 绕它慢转 = 光环绕头顶公转；只转网格自己的局部 Z 是自转，圆环对称几乎看不出来。
    /// </summary>
    private Transform? _haloRoot;

    /// <summary>半透明材质名的前缀。描边外壳用它识别「不要给这一层画深色剪影」。</summary>
    internal const string BlendMatPrefix = "bcs_blend_";

    /// <summary>
    /// 做一圈描边：把整个模型复制一份，整体放大一点点、涂成深色、只画背面（Cull Front），
    /// 画在模型之前。这是游戏里常见的「反向外壳」描边法 —— 不需要自定义 shader，
    /// 而本作把 Toon / Outline 那类 shader 全剥了，只有这条路。
    ///
    /// <para>
    /// 必须复制整棵骨架：蒙皮网格的顶点由<b>骨骼世界矩阵</b>决定，给 SkinnedMeshRenderer
    /// 的 transform 改缩放完全没用。所以外壳是一份独立的（同样放大过的）骨架，
    /// 每帧把原骨架的局部 TRS 抄过去。
    /// </para>
    ///
    /// <para>
    /// 放大量是相对模型原点（脚底）的，所以描边在头部略粗、脚底几乎为 0 —— 与手绘描边
    /// 的粗细趋势恰好一致，不算缺陷。
    /// </para>
    /// </summary>
    private void BuildOutline()
    {
        if (Root is null || Renderers.Count == 0) {
            return;
        }

        var shader = Shader.Find("Standard");
        if (shader is null) {
            _notes.Add("outline: no Standard shader, skipped");
            return;
        }

        try {
            // 剪影法：复制一份整体放大、涂成深色的模型，画在<b>模型之前</b>且<b>不写深度</b>，
            // 模型随后自己画上来盖住中间那块 —— 只在轮廓外缘露出的一圈深色就是描边。
            //
            // 为什么不是「反向外壳 / Cull Front」：那套做法要求网格是闭合的体。
            // 这个模型的头发 / 脸 / 眉 / 裙摆全是**薄片**，Cull Front 只会把背朝镜头的
            // 层整片涂黑（实测整个人变成一团黑），根本出不来边。
            // 剪影法不依赖法线、也不要求闭合，薄片照样有边。
            var clone = UnityEngine.Object.Instantiate(Root, Root.transform, false);
            clone.name = "BCS_Model3D_outline";
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one * OutlineExpand;

            // 以身体中段为缩放中心，否则从脚底放大 → 头顶的边特别粗、脚下几乎没有。
            float k = OutlineExpand;
            float cy = BindBounds.center.y;
            clone.transform.localPosition = new Vector3(0f, cy * (1f - k), 0f);

            // 深色也带原贴图的 alpha：这样剪影和本体的形状完全一致，
            // 不会在头发缝、裙摆镂空处糊出一片黑。
            var cache = new Dictionary<Material, Material>();
            foreach (var r in clone.GetComponentsInChildren<Renderer>(true)) {
                var src = r.sharedMaterial;
                if (src is not null && src.name.StartsWith(BlendMatPrefix, StringComparison.Ordinal)) {
                    // 半透明拖尾不再画一份深色剪影：那会在光环外糊出一圈脏边。
                    r.enabled = false;
                    continue;
                }

                if (src is not null) {
                    if (!cache.TryGetValue(src, out var dark)) {
                        dark = MakeOutlineMaterial(shader, src);
                        cache[src] = dark;
                        _outlineMats.Add(dark);
                    }

                    r.sharedMaterial = dark;
                }

                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            }

            OutlineRoot = clone;
            // 从「根的子物体」开始配对：根自己不能配 —— 根的缩放就是外壳的放大量，
            // 抄过去会把放大量抹掉（描边直接消失）。
            for (int i = 0; i < Root.transform.childCount; i++) {
                var c = Root.transform.GetChild(i);
                if (c == clone.transform || i >= clone.transform.childCount) {
                    continue;
                }

                CollectPairs(c, clone.transform.GetChild(i));
            }
        }
        catch (Exception ex) {
            _notes.Add("outline build failed: " + ex.GetType().Name + ": " + ex.Message);
            OutlineRoot = null;
        }
    }

    /// <summary>
    /// 由本体材质派生一份「描边用的深色材质」：同一张贴图（只为了拿 alpha 形状）、
    /// 深色、alpha cutout、<b>不写深度</b>。
    /// <para>
    /// 不写深度是关键：写深度的话它会把模型本体挡在背后（整个人变黑）。
    /// 只做深度测试 → 墙仍然能挡住它。
    /// </para>
    /// </summary>
    private static Material MakeOutlineMaterial(Shader shader, Material src)
    {
        var mat = new Material(shader) { name = "bcs_outline_" + src.name, hideFlags = HideFlags.DontSave };
        // 深灰紫而不是纯黑：纯黑压在草绿上太扎眼，动画描边通常也是深色同色系。
        mat.SetColor("_Color", new Color(0.13f, 0.09f, 0.14f, 1f));
        mat.SetFloat("_Metallic", 0f);
        mat.SetFloat("_Glossiness", 0f);

        if (src.HasProperty("_MainTex")) {
            var tex = src.GetTexture("_MainTex");
            if (tex is not null) {
                mat.SetTexture("_MainTex", tex);
            }
        }

        mat.SetFloat("_Mode", 1f);
        mat.SetOverrideTag("RenderType", "TransparentCutout");
        mat.SetInt("_SrcBlend", (int)BlendMode.One);
        mat.SetInt("_DstBlend", (int)BlendMode.Zero);
        mat.SetInt("_ZWrite", 0);
        mat.EnableKeyword("_ALPHATEST_ON");
        mat.DisableKeyword("_EMISSION");
        mat.SetFloat("_Cutoff", 0.5f);
        if (mat.HasProperty("_Cull")) {
            mat.SetFloat("_Cull", (float)CullMode.Off);
        }

        // 必须晚于地板 pass（实测 queue=1998、写深度）：1990 时描边先画，
        // 随后整块地板盖上来，轮廓就整个看不见了。1999 仍在模型（2000）之前，
        // 模型照常覆盖中间；地板该挡住模型的地方深度测试的照样挡住描边。
        mat.renderQueue = 1999;
        return mat;
    }

    /// <summary>外壳放大量。1 = 不放大（等于没有描边）。</summary>
    internal const float OutlineExpand = 1.035f;

    /// <summary>
    /// 画两份相同层级的两棵树配对（只走子层，见调用处的说明）。
    /// 外壳是 <see cref="Root"/> 的子物体且最后追加，所以下标一一对应。
    /// </summary>
    private void CollectPairs(Transform src, Transform dst)
    {
        _outlinePairs.Add((src, dst));

        int n = src.childCount;
        for (int i = 0; i < n; i++) {
            if (i >= dst.childCount) {
                break;
            }

            CollectPairs(src.GetChild(i), dst.GetChild(i));
        }
    }

    /// <summary>
    /// 让光环自转。glTF 的 33 条动画里光环 0 条通道（实测），网页播放器/原游戏是另外转的。
    /// <para>
    /// 转的是<b>带网格的光环节点自己的局部 Z 轴</b>：光环是 XY 平面上的一圈贴图，
    /// 法线就是局部 Z，绕它转等于「图案在环内旋转」，不会带着整棵光环子树乱飞。
    /// </para>
    /// </summary>
    internal void SpinHalo(float degrees)
    {
        if (HaloNodes.Count == 0 || Mathf.Abs(degrees) < 1e-5f) {
            return;
        }

        // 父节点慢转 = 整圈光环绕头顶公转（肉眼明显）；网格快转 = 环内图案自转。
        if (_haloRoot is not null) {
            _haloRoot.localRotation = _haloRoot.localRotation
                                      * Quaternion.Euler(0f, 0f, degrees * 0.35f);
        }

        var spin = Quaternion.Euler(0f, 0f, degrees);
        for (int i = 0; i < HaloNodes.Count; i++) {
            var t = HaloNodes[i];
            if (t is not null) {
                t.localRotation = t.localRotation * spin;
            }
        }
    }

    /// <summary>把原骨架这一帧的局部 TRS 抄给外壳骨架。动画推进之后调用。</summary>
    internal void SyncOutline()
    {
        if (OutlineRoot is null) {
            return;
        }

        for (int i = 0; i < _outlinePairs.Count; i++) {
            var (src, dst) = _outlinePairs[i];
            if (src is null || dst is null) {
                continue;
            }

            dst.localPosition = src.localPosition;
            dst.localRotation = src.localRotation;
            dst.localScale = src.localScale;
        }
    }

    internal GltfLoader(GltfFile file)
    {
        _file = file;
        _root = file.Root;

        int nodeCount = _root.Nodes?.Count ?? 0;
        NodeTransforms = new Transform?[nodeCount];

        Root = new GameObject("BCS_Model3D");
        Root.hideFlags = HideFlags.DontSave;
        // 右手 → 左手：只翻转 X。绕序由 Unity 对负缩放自动处理（材质另外设 Cull Off 兜底）。
        Root.transform.localScale = new Vector3(-1f, 1f, 1f);

        BuildNodes();
        BuildMeshes();
        ComputeBindBounds();
        BuildOutline();
    }

    // ---------------- 节点树 ----------------

    private void BuildNodes()
    {
        var nodes = _root.Nodes;
        if (nodes is null) {
            return;
        }

        // 第一遍：建立全部 Transform（父子关系下一遍接）。
        for (int i = 0; i < nodes.Count; i++) {
            var go = new GameObject(SafeName(nodes[i].Name, "node" + i));
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(Root.transform, worldPositionStays: false);
            ApplyTrs(go.transform, nodes[i]);
            NodeTransforms[i] = go.transform;
            if (string.Equals(nodes[i].Name, "HaloRoot", StringComparison.OrdinalIgnoreCase)) {
                _haloRoot = go.transform;
            }

            // 只收「带网格的光环节点」：名字里有 Halo 的还有 HaloRoot / FX_CH0069_Halo 这些
            // 纯父节点，转它们会带动整棵子树（光环公转而不是自转）。
            // 这个是实测结构：mesh 12 = 光环本体，13/14 = 拖尾，都是带网格的叶子。
            string? nodeName = nodes[i].Name;
            if (nodes[i].Mesh >= 0
                && nodeName is not null
                && nodeName.IndexOf("Halo", StringComparison.OrdinalIgnoreCase) >= 0) {
                HaloNodes.Add(go.transform);
            }
        }

        // 第二遍：接父子。接的时候保留局部 TRS（worldPositionStays: false）。
        for (int i = 0; i < nodes.Count; i++) {
            var children = nodes[i].Children;
            if (children is null) {
                continue;
            }

            var parent = NodeTransforms[i];
            if (parent is null) {
                continue;
            }

            foreach (int child in children) {
                if (child < 0 || child >= NodeTransforms.Length || NodeTransforms[child] is null) {
                    _notes.Add("node " + i + " child " + child + " out of range");
                    continue;
                }

                NodeTransforms[child]!.SetParent(parent, worldPositionStays: false);
            }
        }

        // 没有父节点的（scene 根）统一挂到 Root 下，避免它们各自飘在场景根。
        // 之前第一遍已经 SetParent(Root)，但第二遍可能把它们挂到别的节点下 —— 这里只处理真正没有父级的。
        for (int i = 0; i < nodes.Count; i++) {
            var tr = NodeTransforms[i];
            if (tr is not null && tr.parent == null) {
                tr.SetParent(Root.transform, worldPositionStays: false);
            }
        }
    }

    private static void ApplyTrs(Transform tr, GltfNode node)
    {
        // matrix 优先（规范：两者同时出现时 matrix 优先，且 children 的 TRS 与之相乘）。
        if (node.Matrix is { Length: 16 }) {
            var m = new Matrix4x4();
            for (int col = 0; col < 4; col++) {
                for (int row = 0; row < 4; row++) {
                    m[row, col] = node.Matrix[col * 4 + row];
                }
            }

            // 分解成 TRS 写进 Transform：Unity 的 Transform 没有「直接给矩阵」的接口。
            Vector3 pos = m.GetColumn(3);
            Vector3 scale = new(m.GetColumn(0).magnitude, m.GetColumn(1).magnitude, m.GetColumn(2).magnitude);

            // 负行列式 = 含镜像，Unity 的 TRS 表达不了，只能记一笔。
            Quaternion rot = m.rotation;
            tr.localPosition = pos;
            tr.localRotation = rot;
            tr.localScale = scale;
            return;
        }

        if (node.Translation is { Length: 3 }) {
            tr.localPosition = new Vector3(node.Translation[0], node.Translation[1], node.Translation[2]);
        }

        if (node.Rotation is { Length: 4 }) {
            // glTF 四元数是 (x, y, z, w)，Unity 构造器也是 (x, y, z, w)。
            tr.localRotation = new Quaternion(node.Rotation[0], node.Rotation[1], node.Rotation[2], node.Rotation[3]);
        }

        if (node.Scale is { Length: 3 }) {
            tr.localScale = new Vector3(node.Scale[0], node.Scale[1], node.Scale[2]);
        }
    }

    // ---------------- 网格 ----------------

    private void BuildMeshes()
    {
        var nodes = _root.Nodes;
        var meshes = _root.Meshes;
        if (nodes is null || meshes is null) {
            return;
        }

        var texCache = new Dictionary<int, Texture2D?>();
        var matCache = new Dictionary<int, Material?>();

        for (int i = 0; i < nodes.Count; i++) {
            var node = nodes[i];
            if (node.Mesh < 0 || node.Mesh >= meshes.Count) {
                continue;
            }

            var holder = NodeTransforms[i];
            if (holder is null) {
                continue;
            }

            var mesh = meshes[node.Mesh];

            // 表情嘴巴是 12 个位置完全重合的小网格（Mouth_300/305/401…），靠 UV 区分不同嘴型。
            // 全建出来就是十二张嘴叠在一起糊成一团 —— 只留一个，其余跳过。
            if (IsMouth(mesh.Name) && !string.Equals(mesh.Name, MouthMesh, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            BuildNodeMeshes(holder, node, mesh, texCache, matCache);
        }
    }

    /// <summary>
    /// 保留哪一个嘴型网格。蓝档案模型里 <c>Mouth_*</c> 是位置重合的表情差分，
    /// 默认 <c>Mouth_300</c>（普通闭合）；换成 <c>Mouth_401</c> 之类就是另一个表情。
    /// </summary>
    internal static string MouthMesh = "Mouth_300";

    private static bool IsMouth(string? meshName)
        => meshName is not null && meshName.StartsWith("Mouth_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 一个 node 上的所有 primitive。每个 primitive 单独一个子 GameObject：
    /// 它们共用顶点但材质不同（这个模型的身体是「头发/脸/眉/眼嘴/身体」五层叠加），
    /// 合到一个 Mesh 里会丢掉多材质，合成多 submesh 又要处理 material 数组，反而更绕。
    /// </summary>
    private void BuildNodeMeshes(
        Transform holder,
        GltfNode node,
        GltfMesh mesh,
        Dictionary<int, Texture2D?> texCache,
        Dictionary<int, Material?> matCache)
    {
        var primitives = mesh.Primitives;
        if (primitives is null || primitives.Count == 0) {
            return;
        }

        var skins = _root.Skins;
        GltfSkin? skin = node.Skin >= 0 && skins is not null && node.Skin < skins.Count ? skins[node.Skin] : null;

        // 骨骼数组：顺序必须与 skin.joints 完全一致 —— BoneWeight.boneIndex 是相对这个数组的下标。
        Transform[] bones = Array.Empty<Transform>();
        Matrix4x4[] bindposes = Array.Empty<Matrix4x4>();

        if (skin?.Joints is not null && skin.Joints.Count > 0) {
            bones = new Transform[skin.Joints.Count];
            for (int j = 0; j < skin.Joints.Count; j++) {
                int nodeIndex = skin.Joints[j];
                if (nodeIndex >= 0 && nodeIndex < NodeTransforms.Length && NodeTransforms[nodeIndex] is not null) {
                    bones[j] = NodeTransforms[nodeIndex]!;
                }
                else {
                    // 缺骨骼时补一个空 Transform，否则 BoneWeight 的下标会错位到别的骨头。
                    var stub = new GameObject("stub_bone_" + j);
                    stub.hideFlags = HideFlags.DontSave;
                    stub.transform.SetParent(Root.transform, worldPositionStays: false);
                    bones[j] = stub.transform;
                }
            }

            bindposes = ReadBindposes(skin, bones.Length);
        }

        for (int p = 0; p < primitives.Count; p++) {
            var prim = primitives[p];

            if (prim.Mode != 4) {
                _notes.Add("mesh '" + mesh.Name + "' prim " + p + " mode " + prim.Mode + " skipped (triangles only)");
                continue;
            }

            var built = BuildPrimitive(prim, bones, bindposes);
            if (built is null) {
                continue;
            }

            var material = ResolveMaterial(prim.Material, texCache, matCache);
            if (material is null) {
                // 材质建不出来（BLEND / 缺 shader）就不画这个 primitive：与其画成白块，不如不画。
                UnityEngine.Object.Destroy(built);
                continue;
            }

            var go = new GameObject("prim_" + p);
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(holder, worldPositionStays: false);

            var smr = go.AddComponent<SkinnedMeshRenderer>();
            smr.sharedMesh = built;
            smr.sharedMaterial = material;
            smr.bones = bones;
            // bindposes 只存在于 Mesh 上（BuildPrimitive 里已经设过），SkinnedMeshRenderer 没有这个属性。
            smr.rootBone = bones.Length > 0 ? bones[0] : null;
            smr.shadowCastingMode = ShadowCastingMode.Off;
            smr.receiveShadows = false;
            smr.skinnedMotionVectors = false;
            // 包围盒估错时整块会消失；这个开关让它在屏幕外也更新，代价是常量级开销。
            smr.updateWhenOffscreen = true;

            Renderers.Add(smr);
            _notes.Add("prim ok: mesh='" + mesh.Name + "' prim=" + p
                       + " verts=" + built.vertexCount + " tris=" + (built.triangles.Length / 3)
                       + " bones=" + bones.Length + " mat='" + material.name + "'");
        }
    }

    private Matrix4x4[] ReadBindposes(GltfSkin skin, int expected)
    {
        var data = _file.ReadAccessor(skin.InverseBindMatrices);
        if (data is null || data.Components != 16) {
            _notes.Add("skin '" + skin.Name + "' has no usable inverseBindMatrices");
            return new Matrix4x4[expected];
        }

        int count = Mathf.Min(expected, data.Count);
        var result = new Matrix4x4[expected];
        for (int i = 0; i < count; i++) {
            result[i] = data.Mat4(i);
        }

        return result;
    }

    private Mesh? BuildPrimitive(GltfPrimitive prim, Transform[] bones, Matrix4x4[] bindposes)
    {
        int posIndex = prim.Attr("POSITION");
        if (posIndex < 0) {
            _notes.Add("primitive without POSITION skipped");
            return null;
        }

        var positions = _file.ReadAccessor(posIndex);
        if (positions is null || positions.Count == 0) {
            return null;
        }

        int count = positions.Count;
        var vertices = new Vector3[count];
        for (int i = 0; i < count; i++) {
            vertices[i] = positions.Vec3(i);
        }

        var mesh = new Mesh { name = "bcs_prim" };
        mesh.hideFlags = HideFlags.DontSave;
        // 顶点可能超过 65535（这个模型单个 primitive 只有 8184，但别赌）——始终用 32 位索引。
        mesh.indexFormat = IndexFormat.UInt32;
        mesh.vertices = vertices;

        var normals = _file.ReadAccessor(prim.Attr("NORMAL"));
        if (normals is not null && normals.Count == count) {
            var n = new Vector3[count];
            for (int i = 0; i < count; i++) {
                n[i] = normals.Vec3(i);
            }

            mesh.normals = n;
        }
        else {
            mesh.RecalculateNormals();
        }

        var uvs = _file.ReadAccessor(prim.Attr("TEXCOORD_0"));
        if (uvs is not null && uvs.Count == count) {
            var uv = new Vector2[count];
            for (int i = 0; i < count; i++) {
                // glTF 的 UV 原点在左上，Unity 在左下 → v 取反。
                uv[i] = new Vector2(uvs.Get(i, 0), 1f - uvs.Get(i, 1));
            }

            mesh.uv = uv;
        }

        var weights = BuildBoneWeights(prim, count);
        if (weights is not null && bones.Length > 0) {
            mesh.boneWeights = weights;
            mesh.bindposes = bindposes;
        }

        var indices = BuildIndices(prim, count);
        if (indices is null || indices.Length < 3) {
            _notes.Add("primitive without usable indices skipped");
            UnityEngine.Object.Destroy(mesh);
            return null;
        }

        mesh.triangles = indices;
        // 负缩放会翻转绕序，normal 方向也会跟着错 —— 重算一次最省心，代价是构建时一次遍历。
        if (mesh.normals.Length == count) {
            // 保留 glTF 自带法线：它们比 RecalculateNormals 更贴合原模型（含硬边）。
        }
        else {
            mesh.RecalculateNormals();
        }

        mesh.RecalculateBounds();
        return mesh;
    }

    private BoneWeight[]? BuildBoneWeights(GltfPrimitive prim, int count)
    {
        var joints = _file.ReadAccessor(prim.Attr("JOINTS_0"));
        var weights = _file.ReadAccessor(prim.Attr("WEIGHTS_0"));
        if (joints is null || weights is null || joints.Count != count || weights.Count != count) {
            return null;
        }

        var result = new BoneWeight[count];
        for (int i = 0; i < count; i++) {
            result[i] = new BoneWeight
            {
                boneIndex0 = (int)joints.Get(i, 0),
                boneIndex1 = (int)joints.Get(i, 1),
                boneIndex2 = (int)joints.Get(i, 2),
                boneIndex3 = (int)joints.Get(i, 3),
                weight0 = weights.Get(i, 0),
                weight1 = weights.Get(i, 1),
                weight2 = weights.Get(i, 2),
                weight3 = weights.Get(i, 3),
            };
        }

        return result;
    }

    private int[]? BuildIndices(GltfPrimitive prim, int vertexCount)
    {
        if (prim.Indices < 0) {
            // 没有索引 = 顺序三角形。
            if (vertexCount < 3) {
                return null;
            }

            var seq = new int[vertexCount];
            for (int i = 0; i < vertexCount; i++) {
                seq[i] = i;
            }

            return seq;
        }

        var data = _file.ReadAccessor(prim.Indices);
        if (data is null || data.Count < 3) {
            return null;
        }

        var result = new int[data.Count];
        for (int i = 0; i < data.Count; i++) {
            int v = (int)data.Get(i, 0);
            result[i] = v >= 0 && v < vertexCount ? v : 0;
        }

        return result;
    }

    // ---------------- 材质 ----------------

    private Material? ResolveMaterial(int index, Dictionary<int, Texture2D?> texCache, Dictionary<int, Material?> matCache)
    {
        if (index < 0) {
            return null;
        }

        if (matCache.TryGetValue(index, out var cached)) {
            return cached;
        }

        var materials = _root.Materials;
        if (materials is null || index >= materials.Count) {
            return null;
        }

        var src = materials[index];

        bool blend = string.Equals(src.AlphaMode, "BLEND", StringComparison.Ordinal);

        // 一律走 cutout，不看 glTF 声明的 alphaMode（BLEND 除外，下面单独配半透明）。
        // 这个模型里 Weapon / Hair / Face / Eyebrow / Body / Halo 都写的是 OPAQUE，
        // 但它们其实是**同一张全身尺寸的平面**，各自靠贴图 alpha 只露出自己那块 ——
        // 按 OPAQUE 画就是「头发盖住脸、脸盖住眼嘴」。导出器把 alphaMode 写错是常态，
        // 而对真正不透明的贴图（alpha 全 1）开 alpha test 没有任何副作用。
        const bool cutout = true;

        Shader? shader = Shader.Find("Standard");
        if (shader is null) {
            shader = Shader.Find("Unlit/Texture");
        }

        if (shader is null) {
            _notes.Add("no usable shader for material '" + src.Name + "'");
            matCache[index] = null;
            return null;
        }

        var mat = new Material(shader)
        {
            name = (blend ? BlendMatPrefix : "bcs_") + SafeName(src.Name, "mat" + index)
        };
        mat.hideFlags = HideFlags.DontSave;
        string shaderName = shader.name;
        _shaderUse.TryGetValue(shaderName, out int used);
        _shaderUse[shaderName] = used + 1;

        Texture2D? tex = null;
        if (src.Pbr?.BaseColorTexture is not null) {
            tex = _file.LoadTexture(src.Pbr.BaseColorTexture.Index, texCache);
            if (tex is not null) {
                Textures.Add(tex);
                mat.SetTexture("_MainTex", tex);
            }
        }

        var factor = src.Pbr?.BaseColorFactor;
        var color = factor is { Length: 4 }
            ? new Color(factor[0], factor[1], factor[2], factor[3])
            : Color.white;

        if (shaderName == "Standard") {
            if (blend) {
                ConfigureBlend(mat, tex, color);
            }
            else {
                ConfigureStandard(mat, tex, color, cutout, src.AlphaCutoff);
            }
        }
        else {
            // 兜底路径（Unlit/Texture）：不透明、不吃光照，但**没有 cutout** ——
            // 这个模型的身体是五层重叠网格，没 cutout 会互相盖住，只看到最后一层。
            // 所以只在拿不到 Standard 时才会走到这里，并在日志里明说。
            _notes.Add("material '" + src.Name + "': Standard unavailable, no alpha cutout");
            if (mat.HasProperty("_Color")) {
                mat.SetColor("_Color", color);
            }
        }

        // 队列必须钉死在 2000（Geometry）：先于本作所有精灵（3000+）绘制并写深度，
        // 精灵随后做深度测试时才会被模型正确遮挡 —— 探针实测过的唯一可行顺序。
        // Standard 的 cutout 默认队列是 2450，不覆盖会破坏遮挡。
        // 半透明拖尾例外：必须晚于不透明模型（2450），但早于本作精灵（3000+），
        // 这样墙（2000，写深度）仍然挡得住它，而它又能叠在光环本体上。
        mat.renderQueue = blend ? 2450 : 2000;
        if (blend) {
            _notes.Add("material '" + src.Name + "': alpha blend enabled (queue 2450, ZWrite off)");
        }

        matCache[index] = mat;
        return mat;
    }

    /// <summary>
    /// 配一个 Standard 材质：<b>贴图走 emission 输出，albedo 归零</b>。
    ///
    /// <para>
    /// <b>为什么不用常规 albedo</b>：本作为了照亮 2D 精灵把环境光设得很强（实测贴图解码、
    /// 颜色、UV 全部正确，模型却整体过曝成白）。Standard 的漫反射吃那份环境光，
    /// 而 <c>_EmissionColor</c> 是<b>加性、不受光照影响</b>的通道 —— 把贴图塞进
    /// <c>_EmissionMap</c>、albedo 涂黑，输出就精确等于贴图原色，一步绕开光照。
    /// </para>
    ///
    /// <para>
    /// <b>alpha 不受影响</b>：Standard 的 alpha test 取 <c>_MainTex.a * _Color.a</c>，
    /// 这里 <c>_MainTex</c> 仍是原贴图、<c>_Color.a = 1</c>，所以 cutout 行为与常规配置一致。
    /// 只把 <c>_Color.rgb</c> 归零，不动 alpha。
    /// </para>
    ///
    /// <para>
    /// <b>cutout 是硬需求</b>：这个模型的身体是「头发 / 脸 / 眉 / 眼嘴 / 身体」五层完整网格叠加，
    /// 各自靠贴图 alpha 只露出自己那块。没有 cutout 就是五层不透明层互相覆盖，只看到最上面一层。
    /// 而本作把 <c>Unlit/Transparent Cutout</c>、<c>Legacy Shaders/Transparent/Cutout/*</c>
    /// 全部剥离了，Standard 是唯一还能裁切的内置 shader。
    /// </para>
    /// </summary>
    /// <summary>
    /// 亮度倍率（0~1.5），由 <c>Model3D.Brightness</c> 写入。
    /// 乘在 emission 上：1.0 会把近白贴图推进本作泛光（bloom）后处理的阈值，
    /// 白发白裙整片烧成纯白 —— 实测 0.5 附近才能看清衣服层次。
    /// </summary>
    internal static float Brightness = 0.5f;

    /// <summary>
    /// true = 受光模式（albedo + 方向光，有明暗），false = 平光（emission，无明暗）。
    ///
    /// <para>
    /// 平光是「保证颜色准确」的兜底：贴图原样输出、不受场景光照影响，但完全没有体积感，
    /// 看着像一张纸片 —— 这就是它和网页预览器（带明暗）差最多的那一点。
    /// </para>
    ///
    /// <para>
    /// 受光模式用一台我们自己的方向光 + Standard 的漫反射，能出真正的明暗。
    /// 环境光（Standard 的间接光）是全局 <c>RenderSettings</c>，本作为了照 2D 精灵配得偏亮，
    /// 所以 albedo 要乘 <see cref="Brightness"/> 压回来 —— 不是因为贴图有问题。
    /// 两种模式都要<b>重载模型</b>才生效（材质只在加载时建一次）。
    /// </para>
    /// </summary>
    internal static bool LitMode;

    /// <summary>受光模式的方向光强度。</summary>
    internal static float LightIntensity = 1f;

    private static GameObject? _lightGo;

    /// <summary>
    /// 受光模式那台方向光。挂在自己的 GameObject 上，随模型一起销毁。
    /// 朝向照本作精灵的高光方向配（左上偏前）；光应该固定在世界里，不跟着角色转。
    /// </summary>
    private static void EnsureLight()
    {
        if (!LitMode) {
            DestroyLight();
            return;
        }

        if (_lightGo is null) {
            _lightGo = new GameObject("bcs_model3d_light");
            _lightGo.hideFlags = HideFlags.DontSave;
            var light = _lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.shadows = LightShadows.None;
            light.color = Color.white;
        }

        _lightGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
        var l = _lightGo.GetComponent<Light>();
        if (l is not null) {
            l.intensity = LightIntensity;
        }
    }

    internal static void DestroyLight()
    {
        if (_lightGo is null) {
            return;
        }

        UnityEngine.Object.Destroy(_lightGo);
        _lightGo = null;
    }

    /// <summary>
    /// 脸部那几层（Face / Eyebrow / EyeMouth / Mouth）在受光模式下也走平光，且亮度固定 1。
    /// <para>
    /// 实测：受光模式把 albedo 乘 0.5 后，贴图里嘴周那圈本来很淡的粉色阴影被整体压暗，
    /// 看起来就像戴了个灰色口罩；网页播放器里那一圈只是很轻的暖色。
    /// 这几层本来就是贴在脸上的平面，本来就不该吃方向光 —— 强制 emission 原色输出
    /// 才能和播放器一致。身体/头发/衣服仍按配置走受光。
    /// </para>
    /// </summary>
    private static bool IsFaceMaterial(string name)
    {
        return name.IndexOf("Face", StringComparison.OrdinalIgnoreCase) >= 0
               || name.IndexOf("Eyebrow", StringComparison.OrdinalIgnoreCase) >= 0
               || name.IndexOf("EyeMouth", StringComparison.OrdinalIgnoreCase) >= 0
               || name.IndexOf("Mouth", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void ConfigureStandard(Material mat, Texture2D? tex, Color color, bool cutout, float cutoff)
    {
        EnsureLight();

        mat.SetFloat("_Metallic", 0f);
        mat.SetFloat("_Glossiness", 0f);

        bool face = IsFaceMaterial(mat.name);
        float b = face ? Mathf.Max(1f, Brightness) : Brightness;

        if (tex is not null) {
            if (LitMode && !face) {
                // 受光：贴图走 albedo，靠方向光出明暗。rgb 乘亮度压住本作偏亮的环境光；
                // alpha 必须保持 1（cutout 取 _MainTex.a * _Color.a，动 alpha 会整片被裁掉）。
                mat.SetColor("_Color", new Color(b, b, b, 1f));
            }
            else {
                // 平光：albedo 归零，贴图走 emission（加性、不吃光照），颜色精确等于贴图。
                mat.SetColor("_Color", new Color(0f, 0f, 0f, 1f));
                if (mat.HasProperty("_EmissionMap")) {
                    mat.SetTexture("_EmissionMap", tex);
                }

                mat.SetColor("_EmissionColor", new Color(color.r * b, color.g * b, color.b * b));
                mat.EnableKeyword("_EMISSION");
            }
        }
        else {
            // 没有贴图只能靠 albedo 出颜色，那就别涂黑。
            mat.SetColor("_Color", color);
        }

        if (cutout) {
            mat.SetFloat("_Mode", 1f);
            mat.SetOverrideTag("RenderType", "TransparentCutout");
            mat.SetInt("_SrcBlend", (int)BlendMode.One);
            mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            mat.SetInt("_ZWrite", 1);
            mat.EnableKeyword("_ALPHATEST_ON");
            mat.DisableKeyword("_ALPHABLEND_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.SetFloat("_Cutoff", Mathf.Clamp(cutoff <= 0f ? 0.5f : cutoff, 0.01f, 0.99f));
        }
        else {
            mat.SetFloat("_Mode", 0f);
            mat.SetOverrideTag("RenderType", "Opaque");
            mat.SetInt("_SrcBlend", (int)BlendMode.One);
            mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            mat.SetInt("_ZWrite", 1);
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.DisableKeyword("_ALPHABLEND_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        }

        // 双面：角色贴图是整张图带 alpha 的多层叠加，单面剔除会从内侧看到洞。
        if (mat.HasProperty("_Cull")) {
            mat.SetFloat("_Cull", (float)CullMode.Off);
        }
    }

    /// <summary>
    /// BLEND 材质（这个模型里只有光环拖尾 <c>FX_MAT_Halo_Trail_01</c>）：真正的 Alpha Blend。
    /// <para>
    /// 之前是直接跳过，结果光环只有一圈硬边本体、没有原游戏那种柔和拖尾。
    /// 排序问题用「钉死队列」绕开：不透明层 2000、这里 2450、本作精灵 3000+，
    /// 墙先写深度所以照样挡得住；拖尾自己不写深度，不会把后面的精灵挖洞。
    /// </para>
    /// </summary>
    private void ConfigureBlend(Material mat, Texture2D? tex, Color color)
    {
        EnsureLight();

        mat.SetFloat("_Metallic", 0f);
        mat.SetFloat("_Glossiness", 0f);

        // 光环拖尾贴图本身是不透明度很高的纯色，直接按 alpha=1 混合会变成一把
        // 实心紫色刀刃（实机截图）。整体压到 0.45 才接近播放器里的柔光拖影。
        float alpha = color.a * 0.45f;

        if (tex is not null) {
            float b = Brightness;
            if (LitMode) {
                mat.SetColor("_Color", new Color(color.r * b, color.g * b, color.b * b, alpha));
            }
            else {
                // 平光：albedo 的 rgb 归零，颜色走 emission（加性、不受光照影响）；
                // alpha 必须留在 _Color.a 上，Standard 的混合系数取的是 _MainTex.a * _Color.a。
                mat.SetColor("_Color", new Color(0f, 0f, 0f, alpha));
                if (mat.HasProperty("_EmissionMap")) {
                    mat.SetTexture("_EmissionMap", tex);
                }

                mat.SetColor("_EmissionColor", new Color(color.r * b, color.g * b, color.b * b));
                mat.EnableKeyword("_EMISSION");
            }
        }
        else {
            mat.SetColor("_Color", new Color(color.r, color.g, color.b, alpha));
        }

        mat.SetFloat("_Mode", 3f);
        mat.SetOverrideTag("RenderType", "Transparent");
        mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
        mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
        mat.SetInt("_ZWrite", 0);
        mat.EnableKeyword("_ALPHABLEND_ON");
        mat.DisableKeyword("_ALPHATEST_ON");
        mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        if (mat.HasProperty("_Cull")) {
            mat.SetFloat("_Cull", (float)CullMode.Off);
        }
    }

    /// <summary>各 shader 实际被用了几次，加载完打一行，省得猜「到底命中了哪种」。</summary>
    private readonly Dictionary<string, int> _shaderUse = new();

    internal string DescribeShaderUse()
    {
        if (_shaderUse.Count == 0) {
            return "shaders: <none>";
        }

        var sb = new System.Text.StringBuilder("shaders:");
        foreach (var kv in _shaderUse) {
            sb.Append(' ').Append(kv.Key).Append('×').Append(kv.Value);
        }

        return sb.ToString();
    }


    // ---------------- 尺寸 ----------------

    /// <summary>
    /// 量出模型在 bind pose 下的高度，用来把角色归一化到本作体型。
    ///
    /// <para>
    /// <b>为什么不用 <c>Mesh.bounds</c></b>：那是<b>顶点在各自 mesh 局部空间</b>的范围。
    /// 这个模型有 18 个 primitive，分别挂在不同的 node 下（光环的局部空间比身体小一个量级），
    /// 直接合并会得到一个小得多的数字 —— 实测那样算出来是 0.633，导出后人物被放大到 2 倍。
    /// </para>
    ///
    /// <para>
    /// <b>改用骨骼</b>：bind pose 下骨骼的世界坐标就是它在该模型空间里的位置（bindpose 保证
    /// <c>boneWorld * bindpose * v == v</c>）。遍历所有骨骼取包围盒，再按比例补上「关节到头顶 /
    /// 脚底」的软组织余量，结果和肉眼看到的轮廓一致。测量期间临时把 Root 的缩放归 1，
    /// 否则那个 <c>x=-1</c> 的镜像会让包围盒的 x 变成负向。
    /// </para>
    /// </summary>
    private void ComputeBindBounds()
    {
        var tr = Root.transform;
        Vector3 savedScale = tr.localScale;
        Vector3 savedPos = tr.position;
        Quaternion savedRot = tr.rotation;

        tr.localScale = Vector3.one;
        tr.position = Vector3.zero;
        tr.rotation = Quaternion.identity;

        var bounds = new Bounds(Vector3.zero, Vector3.zero);
        bool first = true;

        foreach (var smr in Renderers) {
            if (smr is null) {
                continue;
            }

            foreach (var bone in smr.bones) {
                if (bone is null) {
                    continue;
                }

                Vector3 p = bone.position;
                if (first) {
                    bounds = new Bounds(p, Vector3.zero);
                    first = false;
                }
                else {
                    bounds.Encapsulate(p);
                }
            }
        }

        tr.localScale = savedScale;
        tr.position = savedPos;
        tr.rotation = savedRot;

        if (first) {
            // 一根骨骼都没有（不该发生）——给一个合理的默认，别让缩放变成 0。
            bounds = new Bounds(new Vector3(0f, 0.5f, 0f), new Vector3(0.6f, 1f, 0.6f));
            _notes.Add("bind bounds: no bones found, using default 1.0 height");
        }

        // 骨骼只到关节：头顶、指尖、裙摆都会超出。按 1.12 倍补上软组织。
        // 这个系数不是「按画面猜」调出来的，是「关节 → 轮廓边缘」的固定余量。
        const float SoftTissue = 1.12f;
        BindBounds = bounds;

        // 记下骨骼最低点（模型空间）：模型原点通常在身体中心而不是脚底，
        // 落地 = 把这个点对齐到 actor 的 y（见 Model3D.Follow 的 GroundOffset）。
        BoneMinY = bounds.min.y;

        // Elin 角色贴图的「1.3 世界单位」是含头顶余白的整张图高；实际人物轮廓只占约 1.0。
        // 实测把模型拉到 1.3 会比周围的 PCC 明显大一号，1.0 正好齐肩。
        float height = Mathf.Max(0.05f, bounds.size.y) * SoftTissue;
        UnitScale = 1.0f / height;

        _notes.Add("bind bounds center=" + bounds.center.ToString("0.###")
                   + " size=" + bounds.size.ToString("0.###")
                   + " → height=" + height.ToString("0.###")
                   + " unitScale=" + UnitScale.ToString("0.###")
                   + " boneMinY=" + BoneMinY.ToString("0.###"));

        // 蒙皮后的实际包围盒与骨骼包围盒不完全一致；给 60% 余量再叠加 updateWhenOffscreen，
        // 彻底避免「人突然消失」。
        foreach (var smr in Renderers) {
            if (smr is null) {
                continue;
            }

            var b = bounds;
            b.Expand(0.6f);
            smr.localBounds = b;
        }
    }

    // ---------------- 清理 ----------------

    internal void Destroy()
    {
        foreach (var smr in Renderers) {
            if (smr is not null && smr.sharedMesh is not null) {
                UnityEngine.Object.Destroy(smr.sharedMesh);
            }
        }

        Renderers.Clear();

        foreach (var tex in Textures) {
            if (tex is not null) {
                UnityEngine.Object.Destroy(tex);
            }
        }

        Textures.Clear();

        foreach (var mat in _outlineMats) {
            if (mat is not null) {
                UnityEngine.Object.Destroy(mat);
            }
        }

        _outlineMats.Clear();

        OutlineRoot = null;
        _outlinePairs.Clear();

        if (Root != null) {
            UnityEngine.Object.Destroy(Root);
        }
    }

    private static string SafeName(string? name, string fallback)
        => string.IsNullOrEmpty(name) ? fallback : name!.Replace('/', '_').Replace('\\', '_');
}
