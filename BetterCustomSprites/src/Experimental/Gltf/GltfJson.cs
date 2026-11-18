using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;

// 这一整个文件都是 JSON 反序列化的 DTO：字段由 Newtonsoft 通过反射填充，
// 代码里从不赋值，所以 CS0649（「字段从未赋值」）在这里全部是误报。
#pragma warning disable 0649

namespace ACS.Experimental.Gltf;

// glTF 2.0 的数据模型 —— 只声明本工程实际用到的字段。
//
// 不追求完整规范：sparse accessor、morph target 权重动画、KHR_* 扩展一律不支持（遇到了就跳过并记一笔）。
// 这份模型是 Blue Archive 的导出器产的，用不到那些。真需要时再补，别提前写。

internal sealed class GltfRoot
{
    [JsonProperty("asset")] public GltfAssetInfo? Asset;
    [JsonProperty("scene")] public int Scene;
    [JsonProperty("scenes")] public List<GltfScene>? Scenes;
    [JsonProperty("nodes")] public List<GltfNode>? Nodes;
    [JsonProperty("meshes")] public List<GltfMesh>? Meshes;
    [JsonProperty("skins")] public List<GltfSkin>? Skins;
    [JsonProperty("animations")] public List<GltfAnimation>? Animations;
    [JsonProperty("materials")] public List<GltfMaterial>? Materials;
    [JsonProperty("textures")] public List<GltfTexture>? Textures;
    [JsonProperty("images")] public List<GltfImage>? Images;
    [JsonProperty("accessors")] public List<GltfAccessor>? Accessors;
    [JsonProperty("bufferViews")] public List<GltfBufferView>? BufferViews;
    [JsonProperty("buffers")] public List<GltfBuffer>? Buffers;
}

internal sealed class GltfAssetInfo
{
    [JsonProperty("version")] public string? Version;
    [JsonProperty("generator")] public string? Generator;
}

internal sealed class GltfScene
{
    [JsonProperty("nodes")] public List<int>? Nodes;
}

internal sealed class GltfNode
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("children")] public List<int>? Children;
    [JsonProperty("mesh")] public int Mesh = -1;
    [JsonProperty("skin")] public int Skin = -1;
    [JsonProperty("translation")] public float[]? Translation;
    [JsonProperty("rotation")] public float[]? Rotation;
    [JsonProperty("scale")] public float[]? Scale;
    [JsonProperty("matrix")] public float[]? Matrix;
}

internal sealed class GltfMesh
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("primitives")] public List<GltfPrimitive>? Primitives;
}

internal sealed class GltfPrimitive
{
    [JsonProperty("attributes")] public Dictionary<string, int>? Attributes;
    [JsonProperty("indices")] public int Indices = -1;
    [JsonProperty("material")] public int Material = -1;
    [JsonProperty("mode")] public int Mode = 4;   // 4 = TRIANGLES，其它模式一律跳过

    public int Attr(string key) => Attributes is not null && Attributes.TryGetValue(key, out int v) ? v : -1;
}

internal sealed class GltfSkin
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("joints")] public List<int>? Joints;
    [JsonProperty("inverseBindMatrices")] public int InverseBindMatrices = -1;
    [JsonProperty("skeleton")] public int Skeleton = -1;
}

internal sealed class GltfAnimation
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("channels")] public List<GltfChannel>? Channels;
    [JsonProperty("samplers")] public List<GltfSampler>? Samplers;
}

internal sealed class GltfChannel
{
    [JsonProperty("sampler")] public int Sampler;
    [JsonProperty("target")] public GltfTarget? Target;
}

internal sealed class GltfTarget
{
    [JsonProperty("node")] public int Node = -1;
    [JsonProperty("path")] public string? Path;   // translation / rotation / scale / weights
}

internal sealed class GltfSampler
{
    [JsonProperty("input")] public int Input = -1;
    [JsonProperty("output")] public int Output = -1;
    [JsonProperty("interpolation")] public string? Interpolation;   // LINEAR / STEP / CUBICSPLINE
}

internal sealed class GltfMaterial
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("pbrMetallicRoughness")] public GltfPbr? Pbr;
    [JsonProperty("alphaMode")] public string? AlphaMode;    // OPAQUE / MASK / BLEND
    [JsonProperty("alphaCutoff")] public float AlphaCutoff = 0.5f;
    [JsonProperty("doubleSided")] public bool DoubleSided;
    [JsonProperty("emissiveFactor")] public float[]? EmissiveFactor;
}

internal sealed class GltfPbr
{
    [JsonProperty("baseColorFactor")] public float[]? BaseColorFactor;
    [JsonProperty("baseColorTexture")] public GltfTextureRef? BaseColorTexture;
    [JsonProperty("metallicFactor")] public float MetallicFactor = 1f;
    [JsonProperty("roughnessFactor")] public float RoughnessFactor = 1f;
}

internal sealed class GltfTextureRef
{
    [JsonProperty("index")] public int Index = -1;
    [JsonProperty("texCoord")] public int TexCoord;
}

internal sealed class GltfTexture
{
    [JsonProperty("source")] public int Source = -1;
}

internal sealed class GltfImage
{
    [JsonProperty("name")] public string? Name;
    [JsonProperty("mimeType")] public string? MimeType;
    [JsonProperty("bufferView")] public int BufferView = -1;
    [JsonProperty("uri")] public string? Uri;
}

internal sealed class GltfAccessor
{
    [JsonProperty("bufferView")] public int BufferView = -1;
    [JsonProperty("byteOffset")] public int ByteOffset;
    [JsonProperty("componentType")] public int ComponentType;
    [JsonProperty("normalized")] public bool Normalized;
    [JsonProperty("count")] public int Count;
    [JsonProperty("type")] public string? Type;
    [JsonProperty("min")] public float[]? Min;
    [JsonProperty("max")] public float[]? Max;
}

internal sealed class GltfBufferView
{
    [JsonProperty("buffer")] public int Buffer;
    [JsonProperty("byteOffset")] public int ByteOffset;
    [JsonProperty("byteLength")] public int ByteLength;
    [JsonProperty("byteStride")] public int ByteStride;
}

internal sealed class GltfBuffer
{
    [JsonProperty("byteLength")] public int ByteLength;
    [JsonProperty("uri")] public string? Uri;
}

/// <summary>
/// 一次 accessor 读取的结果，按「元素个数 × 分量数」摊平的 float 数组。
/// 用统一容器是为了后续组装 Mesh 时不用为每种 type 写一遍。
/// </summary>
internal sealed class AccessorData
{
    internal int Count;
    internal int Components;
    internal float[] Values = Array.Empty<float>();

    internal float Get(int element, int comp) => Values[element * Components + comp];

    internal UnityEngine.Vector2 Vec2(int i) => new(Get(i, 0), Get(i, 1));

    internal UnityEngine.Vector3 Vec3(int i) => new(Get(i, 0), Get(i, 1), Get(i, 2));

    internal UnityEngine.Vector4 Vec4(int i) => new(Get(i, 0), Get(i, 1), Get(i, 2), Get(i, 3));

    internal UnityEngine.Quaternion Quat(int i) => new(Get(i, 0), Get(i, 1), Get(i, 2), Get(i, 3));

    internal UnityEngine.Matrix4x4 Mat4(int i)
    {
        // glTF 的 MAT4 是列主序（column-major）16 个 float。Unity 的 Matrix4x4 索引器是
        // [row, column]，底层同样列主序存储 —— 用索引器逐格按 col*4+row 取，与规范一致。
        var m = new UnityEngine.Matrix4x4();
        for (int col = 0; col < 4; col++) {
            for (int row = 0; row < 4; row++) {
                m[row, col] = Get(i, col * 4 + row);
            }
        }

        return m;
    }
}
