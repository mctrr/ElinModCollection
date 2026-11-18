using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace ACS.Experimental.Gltf;

/// <summary>
/// 一个装好数据的 .glb / .gltf：JSON 结构 + 二进制缓冲 + accessor 随机读取。
///
/// <para>
/// <b>为什么自己解析而不是用 UnityGLTF</b>：<c>AssetBundle</c> 需要**完全一致**的编辑器版本
/// （本作是 2021.3.45f2），UnityGLTF 是编译期扩展，两者都要求玩家装一个精确版本的工具链。
/// 自己解析只依赖 <c>File.ReadAllBytes</c> 和一个 JSON 库，出问题全在 C# 里可调、可加日志。
/// </para>
///
/// <para>
/// <b>glb 布局</b>：12 字节头（magic "glTF" / version / 总长）+ N 个 chunk。
/// 每个 chunk = 4 字节长度 + 4 字节类型 + 数据（4 字节对齐）。
/// 类型 <c>0x4E4F534A</c>=JSON、<c>0x004E4942</c>=BIN。chunk 顺序不保证，按类型认。
/// </para>
/// </summary>
internal sealed class GltfFile
{
    private const uint Magic = 0x46546C67;   // "glTF"
    private const uint ChunkJson = 0x4E4F534A;
    private const uint ChunkBin = 0x004E4942;

    internal GltfRoot Root { get; }
    internal byte[] Bin { get; }
    internal string SourcePath { get; }

    /// <summary>解析过程中跳过的内容（不支持的 accessor 类型、sparse、非三角图元…），供日志核对。</summary>
    internal readonly List<string> Warnings = new();

    private readonly Dictionary<int, AccessorData> _accessorCache = new();

    private GltfFile(GltfRoot root, byte[] bin, string path)
    {
        Root = root;
        Bin = bin;
        SourcePath = path;
    }

    // ---------------- 入口 ----------------

    internal static GltfFile Load(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length < 12) {
            throw new InvalidDataException("file too small: " + raw.Length + " bytes");
        }

        uint magic = BitConverter.ToUInt32(raw, 0);
        if (magic != Magic && !IsTextGltf(raw)) {
            throw new InvalidDataException("not a glb/gltf (magic 0x" + magic.ToString("X8") + ")");
        }

        // .gltf（纯文本 + 外部 .bin）也支持一下：导出器可选输出格式，成本只有几行。
        if (magic != Magic) {
            return LoadTextGltf(raw, path);
        }

        uint version = BitConverter.ToUInt32(raw, 4);
        if (version != 2) {
            throw new InvalidDataException("unsupported glb version " + version);
        }

        int expected = (int)BitConverter.ToUInt32(raw, 8);

        byte[]? json = null;
        byte[]? bin = null;

        int offset = 12;
        while (offset + 8 <= raw.Length) {
            int chunkLength = (int)BitConverter.ToUInt32(raw, offset);
            uint chunkType = BitConverter.ToUInt32(raw, offset + 4);
            offset += 8;

            if (chunkLength < 0 || offset + chunkLength > raw.Length) {
                throw new InvalidDataException("chunk overruns file at " + offset + " len " + chunkLength);
            }

            if (chunkType == ChunkJson && json is null) {
                json = new byte[chunkLength];
                Buffer.BlockCopy(raw, offset, json, 0, chunkLength);
            }
            else if (chunkType == ChunkBin && bin is null) {
                bin = new byte[chunkLength];
                Buffer.BlockCopy(raw, offset, bin, 0, chunkLength);
            }

            // chunk 之间按 4 字节对齐
            offset += (chunkLength + 3) & ~3;
        }

        if (json is null) {
            throw new InvalidDataException("no JSON chunk");
        }

        var root = JsonConvert.DeserializeObject<GltfRoot>(Encoding.UTF8.GetString(json))
                   ?? throw new InvalidDataException("JSON chunk parsed to null");

        if (root.Asset?.Version is not null && !root.Asset.Version.StartsWith("2", StringComparison.Ordinal)) {
            throw new InvalidDataException("unsupported glTF version '" + root.Asset.Version + "'");
        }

        var file = new GltfFile(root, bin ?? Array.Empty<byte>(), path);
        file.CheckSize(expected, raw.Length);
        return file;
    }

    private static bool IsTextGltf(byte[] raw)
    {
        // 跳过 UTF-8 BOM 后第一个非空白字符是 '{'
        int i = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t' || raw[i] == '\r' || raw[i] == '\n')) {
            i++;
        }

        return i < raw.Length && raw[i] == (byte)'{';
    }

    private static GltfFile LoadTextGltf(byte[] raw, string path)
    {
        var root = JsonConvert.DeserializeObject<GltfRoot>(Encoding.UTF8.GetString(raw))
                   ?? throw new InvalidDataException(".gltf parsed to null");

        // .gltf 的 buffer 走 uri：既可能是同目录的相对路径，也可能是 data:base64。
        // 本工程只做前者（导出器默认这么写），base64 记一笔跳过。
        byte[]? bin = null;
        string dir = Path.GetDirectoryName(path) ?? ".";
        foreach (var buffer in root.Buffers ?? new List<GltfBuffer>()) {
            string? uri = buffer.Uri;
            if (string.IsNullOrEmpty(uri)) {
                continue;
            }

            if (uri!.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) {
                bin ??= Array.Empty<byte>();
                continue;
            }

            string full = Path.Combine(dir, Uri.UnescapeDataString(uri));
            if (File.Exists(full)) {
                bin ??= File.ReadAllBytes(full);
            }
        }

        var file = new GltfFile(root, bin ?? Array.Empty<byte>(), path);
        if (file.Warnings.Count == 0 && bin is null) {
            file.Warnings.Add("no binary buffer found for .gltf");
        }

        return file;
    }

    private void CheckSize(int headerLength, int actualLength)
    {
        if (headerLength != 0 && headerLength != actualLength) {
            Warnings.Add($"header length {headerLength} != file length {actualLength} (truncated?)");
        }
    }

    // ---------------- accessor 读取 ----------------

    internal AccessorData? ReadAccessor(int index)
    {
        if (index < 0) {
            return null;
        }

        if (_accessorCache.TryGetValue(index, out var cached)) {
            return cached;
        }

        var accessors = Root.Accessors;
        if (accessors is null || index >= accessors.Count) {
            Warnings.Add("accessor " + index + " out of range");
            return null;
        }

        var acc = accessors[index];
        int components = ComponentsOf(acc.Type);
        if (components == 0) {
            Warnings.Add("accessor " + index + " unsupported type '" + acc.Type + "'");
            return null;
        }

        int elementSize = ElementSize(acc.ComponentType) * components;
        if (elementSize == 0) {
            Warnings.Add("accessor " + index + " unsupported componentType " + acc.ComponentType);
            return null;
        }

        var result = new AccessorData { Count = acc.Count, Components = components, Values = new float[acc.Count * components] };

        var views = Root.BufferViews;
        if (acc.BufferView < 0 || views is null || acc.BufferView >= views.Count) {
            // 没有 bufferView = 全零（规范允许，配合 sparse 使用）。这里当零填充，不算错误。
            _accessorCache[index] = result;
            return result;
        }

        var view = views[acc.BufferView];
        int stride = view.ByteStride > 0 ? view.ByteStride : elementSize;
        int start = view.ByteOffset + acc.ByteOffset;
        int viewEnd = view.ByteOffset + view.ByteLength;

        for (int i = 0; i < acc.Count; i++) {
            int elemStart = start + i * stride;
            if (elemStart + elementSize > Bin.Length || elemStart + elementSize > viewEnd) {
                Warnings.Add("accessor " + index + " truncated at element " + i + "/" + acc.Count);
                break;
            }

            for (int c = 0; c < components; c++) {
                int at = elemStart + c * ElementSize(acc.ComponentType);
                result.Values[i * components + c] = ReadComponent(acc, at);
            }
        }

        _accessorCache[index] = result;
        return result;
    }

    /// <summary>读单个分量并按 <c>normalized</c> 归一化。</summary>
    private float ReadComponent(GltfAccessor acc, int at)
    {
        switch (acc.ComponentType) {
            case 5120: {   // BYTE
                sbyte v = unchecked((sbyte)Bin[at]);
                return acc.Normalized ? Mathf.Max(v / 127f, -1f) : v;
            }

            case 5121: {   // UNSIGNED_BYTE
                byte v = Bin[at];
                return acc.Normalized ? v / 255f : v;
            }

            case 5122: {   // SHORT
                short v = BitConverter.ToInt16(Bin, at);
                return acc.Normalized ? Mathf.Max(v / 32767f, -1f) : v;
            }

            case 5123: {   // UNSIGNED_SHORT
                ushort v = BitConverter.ToUInt16(Bin, at);
                return acc.Normalized ? v / 65535f : v;
            }

            case 5125: {   // UNSIGNED_INT
                uint v = BitConverter.ToUInt32(Bin, at);
                return acc.Normalized ? v / 4294967295f : v;
            }

            case 5126:     // FLOAT
                return BitConverter.ToSingle(Bin, at);

            default:
                return 0f;
        }
    }

    private static int ElementSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => 0,
    };

    private static int ComponentsOf(string? type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT2" => 4,
        "MAT3" => 9,
        "MAT4" => 16,
        _ => 0,
    };

    // ---------------- 图片 ----------------

    /// <summary>
    /// 把 <c>images[i]</c> 解成 Texture2D。glb 里图片是 bufferView 内嵌的 PNG/JPEG；
    /// <c>.gltf</c> 里是 uri。同一张图会被多个材质引用，缓存以 <c>texture</c> 索引为键。
    /// </summary>
    internal Texture2D? LoadTexture(int textureIndex, Dictionary<int, Texture2D?> cache)
    {
        if (textureIndex < 0) {
            return null;
        }

        if (cache.TryGetValue(textureIndex, out var cached)) {
            return cached;
        }

        cache[textureIndex] = null;   // 先占位，防同一帧内递归

        var textures = Root.Textures;
        var images = Root.Images;
        if (textures is null || images is null || textureIndex >= textures.Count) {
            Warnings.Add("texture " + textureIndex + " out of range");
            return null;
        }

        int imageIndex = textures[textureIndex].Source;
        if (imageIndex < 0 || imageIndex >= images.Count) {
            Warnings.Add("texture " + textureIndex + " has no image source");
            return null;
        }

        byte[]? data = ReadImageBytes(images[imageIndex]);
        if (data is null || data.Length == 0) {
            return null;
        }

        // 用 ImageConversion 而不是 Texture2D.LoadImage：后者在 Unity 2020+ 已移走。
        // mipChain 必须开：3D 模型缩小到屏幕上几十像素高时，没有 mip 就是一片闪烁的噪点，
        // 这也是「和网页预览器差很多」最直接的一条（那边是完整 mip + 各向异性过滤）。
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true);
        if (!tex.LoadImage(data, markNonReadable: false)) {
            Warnings.Add("image " + imageIndex + " failed to decode");
            UnityEngine.Object.Destroy(tex);
            return null;
        }

        tex.name = images[imageIndex].Name ?? ("gltf_tex_" + textureIndex);
        tex.filterMode = FilterMode.Bilinear;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.anisoLevel = 4;

        // LoadImage 会按 mipChain 生成 mip，但显式补一次更保险（不同 Unity 版本行为有差异）。
        try {
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: false);
        }
        catch (Exception) {
            // 纹理不可读时 Apply 会抛；已经上传过了，不影响渲染
        }

        cache[textureIndex] = tex;
        return tex;
    }

    private byte[]? ReadImageBytes(GltfImage image)
    {
        if (image.BufferView >= 0) {
            var views = Root.BufferViews;
            if (views is null || image.BufferView >= views.Count) {
                Warnings.Add("image bufferView " + image.BufferView + " out of range");
                return null;
            }

            var view = views[image.BufferView];
            if (view.ByteOffset + view.ByteLength > Bin.Length) {
                Warnings.Add("image bufferView overruns binary chunk");
                return null;
            }

            var bytes = new byte[view.ByteLength];
            Buffer.BlockCopy(Bin, view.ByteOffset, bytes, 0, view.ByteLength);
            return bytes;
        }

        // 外部 uri：与 .gltf 同目录。glb 里不该出现，出现就当相对路径处理。
        if (!string.IsNullOrEmpty(image.Uri) && !image.Uri!.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) {
            string dir = Path.GetDirectoryName(SourcePath) ?? ".";
            string full = Path.Combine(dir, Uri.UnescapeDataString(image.Uri!));
            if (File.Exists(full)) {
                return File.ReadAllBytes(full);
            }

            Warnings.Add("image file not found: " + full);
        }

        return null;
    }

    /// <summary>给日志用的一句话摘要。</summary>
    internal string Describe()
    {
        var r = Root;
        return "gltf '" + Path.GetFileName(SourcePath) + "' gen='" + (r.Asset?.Generator ?? "?") + "'"
               + " nodes=" + (r.Nodes?.Count ?? 0)
               + " meshes=" + (r.Meshes?.Count ?? 0)
               + " skins=" + (r.Skins?.Count ?? 0)
               + " anims=" + (r.Animations?.Count ?? 0)
               + " mats=" + (r.Materials?.Count ?? 0)
               + " tex=" + (r.Textures?.Count ?? 0)
               + " bin=" + Bin.Length + "B";
    }
}
