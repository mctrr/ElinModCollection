using System;
using System.Collections.Generic;
using UnityEngine;

namespace ACS.Experimental.Gltf;

/// <summary>
/// 骨骼动画播放器：把 glTF 的 TRS 关键帧采样成每帧的 <c>Transform.localPosition/Rotation/Scale</c>。
///
/// <para>
/// <b>为什么不用 AnimationClip / Animator</b>：<c>AnimatorController</c> 是纯编辑器资产，
/// 运行时造不出来；<c>AnimationClip</c> 虽然能 <c>SetCurve</c>，但曲线只认 <c>float</c> 通道，
/// 141 根骨头 × 3 条 TRS 要拼 423 条曲线、还要按路径匹配骨骼名，出错点更多。
/// 而 glTF 的 sampler 本来就是「时间数组 + 值数组」，自己插值反而更短、更可控，
/// 并且顺带拿到了精确的 clip 时长，做状态过渡时不用猜。
/// </para>
///
/// <para>
/// <b>插值</b>：LINEAR / STEP / CUBICSPLINE 三种都实现。旋转一律走 <c>Slerp</c>，
/// 直接对四元数分量做 <c>Lerp</c> 会在相邻关键帧差异大时出现「抽筋」。
/// </para>
/// </summary>
internal sealed class GltfAnimator
{
    internal enum Path
    {
        Translation,
        Rotation,
        Scale,
    }

    internal enum Interp
    {
        Linear,
        Step,
        CubicSpline,
    }

    /// <summary>一个 clip 里的一条通道：目标骨骼 + 属性 + 关键帧。</summary>
    internal sealed class Track
    {
        internal Transform Target = null!;
        internal Path Path;
        internal Interp Mode;
        internal int Components;

        /// <summary>关键帧时间（升序）。</summary>
        internal float[] Times = Array.Empty<float>();

        /// <summary>
        /// 关键帧值，按 key 顺序摊平。CUBICSPLINE 时每个 key 占 3 段（入切线 / 值 / 出切线），
        /// 所以长度是 <c>Times.Length * Components * 3</c>。
        /// </summary>
        internal float[] Values = Array.Empty<float>();

        internal int KeyCount => Times.Length;
    }

    internal sealed class Clip
    {
        internal string Name = "";
        internal float Duration;
        internal List<Track> Tracks = new();
    }

    /// <summary>bind pose（建模时的 local TRS）。切 clip 时用来复位上一次 clip 遗留的骨骼。</summary>
    private struct BindTrs
    {
        internal Vector3 Position;
        internal Quaternion Rotation;
        internal Vector3 Scale;
    }

    private readonly GltfFile _file;
    private readonly Transform?[] _nodes;
    private readonly BindTrs[] _bind;
    private readonly List<Clip> _clips = new();
    private readonly List<string> _notes = new();

    private Clip? _current;
    private float _time;
    private bool _dirty = true;

    internal IReadOnlyList<Clip> Clips => _clips;
    internal IReadOnlyList<string> Notes => _notes;
    internal Clip? Current => _current;
    internal float Time => _time;

    internal GltfAnimator(GltfFile file, Transform?[] nodes)
    {
        _file = file;
        _nodes = nodes;

        _bind = new BindTrs[nodes.Length];
        for (int i = 0; i < nodes.Length; i++) {
            var tr = nodes[i];
            if (tr is null) {
                continue;
            }

            _bind[i] = new BindTrs
            {
                Position = tr.localPosition,
                Rotation = tr.localRotation,
                Scale = tr.localScale,
            };
        }

        Build();
    }

    // ---------------- 构建 ----------------

    private void Build()
    {
        var animations = _file.Root.Animations;
        if (animations is null) {
            return;
        }

        foreach (var anim in animations) {
            var clip = new Clip { Name = anim.Name ?? ("clip" + _clips.Count) };
            var channels = anim.Channels;
            var samplers = anim.Samplers;

            if (channels is null || samplers is null) {
                continue;
            }

            foreach (var ch in channels) {
                if (ch.Target is null || ch.Target.Node < 0 || string.IsNullOrEmpty(ch.Target.Path)) {
                    continue;
                }

                if (ch.Sampler < 0 || ch.Sampler >= samplers.Count) {
                    continue;
                }

                // weights 通道是 morph target（表情），本工程不支持 —— 记一次就够，别每条动画都刷。
                if (ch.Target.Path == "weights") {
                    continue;
                }

                int nodeIndex = ch.Target.Node;
                if (nodeIndex >= _nodes.Length || _nodes[nodeIndex] is null) {
                    continue;
                }

                Path path;
                switch (ch.Target.Path) {
                    case "translation": path = Path.Translation; break;
                    case "rotation": path = Path.Rotation; break;
                    case "scale": path = Path.Scale; break;
                    default: continue;
                }

                var sampler = samplers[ch.Sampler];
                var times = _file.ReadAccessor(sampler.Input);
                var values = _file.ReadAccessor(sampler.Output);
                if (times is null || values is null || times.Count == 0) {
                    continue;
                }

                Interp mode = sampler.Interpolation switch
                {
                    "STEP" => Interp.Step,
                    "CUBICSPLINE" => Interp.CubicSpline,
                    _ => Interp.Linear,
                };

                var track = new Track
                {
                    Target = _nodes[nodeIndex]!,
                    Path = path,
                    Mode = mode,
                    Components = values.Components,
                    Times = CopyScalar(times),
                    Values = values.Values,
                };

                // 时长的唯一来源是 input 的最后一个 key。全 0 说明导出器写坏了，跳过。
                if (track.Times.Length > 0 && track.Times[track.Times.Length - 1] > clip.Duration) {
                    clip.Duration = track.Times[track.Times.Length - 1];
                }

                clip.Tracks.Add(track);
            }

            if (clip.Tracks.Count > 0 && clip.Duration > 0.001f) {
                _clips.Add(clip);
            }
        }

        _notes.Add("clips=" + _clips.Count + " / animations=" + animations.Count);
    }

    private static float[] CopyScalar(AccessorData data)
    {
        var result = new float[data.Count];
        for (int i = 0; i < data.Count; i++) {
            result[i] = data.Get(i, 0);
        }

        return result;
    }

    // ---------------- 播放 ----------------

    internal Clip? Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) {
            return null;
        }

        foreach (var clip in _clips) {
            if (string.Equals(clip.Name, name, StringComparison.OrdinalIgnoreCase)) {
                return clip;
            }
        }

        // 退一步做子串匹配：素材名的前后缀常常带导出器加的路径。
        foreach (var clip in _clips) {
            if (clip.Name.IndexOf(name!, StringComparison.OrdinalIgnoreCase) >= 0) {
                return clip;
            }
        }

        return null;
    }

    /// <summary>切 clip。同名重复调用是空操作（不会把动画重头播）。</summary>
    internal bool Play(Clip? clip, bool restart = false)
    {
        if (clip is null) {
            return false;
        }

        if (ReferenceEquals(_current, clip) && !restart) {
            return false;
        }

        // 上一次 clip 动过、这一次没动的骨骼，必须回 bind pose，
        // 否则会残留上一套姿态（比如走路停下后某根手指还停在走路的位置）。
        if (_current is not null) {
            foreach (var track in _current.Tracks) {
                RestoreBind(track.Target);
            }
        }

        _current = clip;
        _time = 0f;
        _dirty = true;
        return true;
    }

    internal void Stop()
    {
        if (_current is null) {
            return;
        }

        foreach (var track in _current.Tracks) {
            RestoreBind(track.Target);
        }

        _current = null;
        _time = 0f;
    }

    private void RestoreBind(Transform target)
    {
        for (int i = 0; i < _nodes.Length; i++) {
            if (!ReferenceEquals(_nodes[i], target)) {
                continue;
            }

            var b = _bind[i];
            target.localPosition = b.Position;
            target.localRotation = b.Rotation;
            target.localScale = b.Scale;
            return;
        }
    }

    /// <summary>推进时间并写骨骼。由宿主每帧调一次；<paramref name="delta"/> 用非缩放时间
    /// （游戏暂停时动画也该停，所以传 <c>Time.deltaTime</c> 的等价物由调用方决定）。</summary>
    internal void Tick(float delta)
    {
        var clip = _current;
        if (clip is null) {
            return;
        }

        _time += delta;
        if (clip.Duration > 0.001f) {
            _time %= clip.Duration;
            if (_time < 0f) {
                _time += clip.Duration;
            }
        }
        else {
            _time = 0f;
        }

        Sample(clip, _time);
        _dirty = false;
    }

    /// <summary>不改时间，按当前 <see cref="Time"/> 重写一遍（切 clip 后第一帧用）。</summary>
    internal void ApplyCurrent()
    {
        if (_current is not null && _dirty) {
            Sample(_current, _time);
            _dirty = false;
        }
    }

    private void Sample(Clip clip, float t)
    {
        foreach (var track in clip.Tracks) {
            SampleTrack(track, t);
        }
    }

    private void SampleTrack(Track track, float t)
    {
        var times = track.Times;
        if (times.Length == 0) {
            return;
        }

        if (times.Length == 1) {
            Write(track, 0);
            return;
        }

        // 二分找区间：clip 内 key 数最多几十，线性扫也不会慢，但二分不用管「上一帧索引」状态。
        int lo = 0;
        int hi = times.Length - 1;
        if (t <= times[0]) {
            Write(track, 0);
            return;
        }

        if (t >= times[hi]) {
            Write(track, hi);
            return;
        }

        while (hi - lo > 1) {
            int mid = (lo + hi) >> 1;
            if (times[mid] <= t) {
                lo = mid;
            }
            else {
                hi = mid;
            }
        }

        float span = times[hi] - times[lo];
        float u = span > 1e-6f ? (t - times[lo]) / span : 0f;

        switch (track.Mode) {
            case Interp.Step:
                Write(track, lo);
                return;

            case Interp.CubicSpline:
                WriteCubic(track, lo, hi, u, span);
                return;

            default:
                WriteLerp(track, lo, hi, u);
                return;
        }
    }

    private const int CubicStride = 3;

    private void WriteLerp(Track track, int a, int b, float u)
    {
        var target = track.Target;
        switch (track.Path) {
            case Path.Translation:
                target.localPosition = Vector3.Lerp(Vec(track, a), Vec(track, b), u);
                break;

            case Path.Scale:
                target.localScale = Vector3.Lerp(Vec(track, a), Vec(track, b), u);
                break;

            default:
                // 四元数必须走 Slerp；分量 Lerp 再归一化在大角度差时会出现转速不均。
                target.localRotation = Quaternion.Slerp(Quat(track, a), Quat(track, b), u);
                break;
        }
    }

    /// <summary>
    /// CUBICSPLINE 的 Hermite 插值。glTF 规定每个 key 存三个值：入切线、值、出切线，
    /// 切线已按「每单位时间」缩放，所以公式里直接乘 span，不用再除。
    /// </summary>
    private void WriteCubic(Track track, int a, int b, float u, float span)
    {
        var target = track.Target;
        float u2 = u * u;
        float u3 = u2 * u;

        // Hermite 基函数
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;

        int c = track.Components;
        var values = track.Values;

        float Elem(int key, int which, int comp)
        {
            int baseIndex = (key * CubicStride + which) * c;
            int at = baseIndex + comp;
            return at >= 0 && at < values.Length ? values[at] : 0f;
        }

        switch (track.Path) {
            case Path.Rotation:
                // 四元数的 Hermite 结果不是单位四元数，也不能直接当旋转用。
                // 这里退化成 Slerp：曲线信息丢掉，但姿态正确、不会抽筋。
                target.localRotation = Quaternion.Slerp(Quat(track, a), Quat(track, b), u);
                break;

            case Path.Translation:
            case Path.Scale: {
                var v = new Vector3();
                for (int comp = 0; comp < 3; comp++) {
                    float pa = Elem(a, 1, comp);
                    float pb = Elem(b, 1, comp);
                    float ta = Elem(a, 2, comp) * span;
                    float tb = Elem(b, 0, comp) * span;
                    v[comp] = h00 * pa + h10 * ta + h01 * pb + h11 * tb;
                }

                if (track.Path == Path.Translation) {
                    target.localPosition = v;
                }
                else {
                    target.localScale = v;
                }

                break;
            }
        }
    }

    private void Write(Track track, int key)
    {
        var target = track.Target;
        switch (track.Path) {
            case Path.Translation:
                target.localPosition = Vec(track, key);
                break;

            case Path.Scale:
                target.localScale = Vec(track, key);
                break;

            default:
                target.localRotation = Quat(track, key);
                break;
        }
    }

    /// <summary>
    /// 第 key 个关键帧的值在 <c>Values</c> 里的起始下标。
    /// CUBICSPLINE 每个 key 存三段（入切线 / 值 / 出切线），真正的值在中间那段。
    /// </summary>
    private static int ValueOffset(Track track, int key)
    {
        int c = track.Components;
        return track.Mode == Interp.CubicSpline ? (key * CubicStride + 1) * c : key * c;
    }

    private static Vector3 Vec(Track track, int key)
    {
        int c = track.Components;
        int at = ValueOffset(track, key);
        var v = track.Values;
        if (at + 2 >= v.Length) {
            return Vector3.zero;
        }

        return new Vector3(v[at], v[at + 1], v[at + 2]);
    }

    private static Quaternion Quat(Track track, int key)
    {
        int c = track.Components;
        int at = ValueOffset(track, key);
        var v = track.Values;
        if (at + 3 >= v.Length) {
            return Quaternion.identity;
        }

        var q = new Quaternion(v[at], v[at + 1], v[at + 2], v[at + 3]);
        // 数值退化时归一化会出 NaN，兜一手。
        float mag = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        return mag > 1e-8f ? q : Quaternion.identity;
    }

    internal string Describe()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("animator clips=").Append(_clips.Count);
        for (int i = 0; i < _clips.Count && i < 6; i++) {
            sb.Append(" [").Append(_clips[i].Name).Append(' ').Append(_clips[i].Duration.ToString("0.##")).Append("s x")
              .Append(_clips[i].Tracks.Count).Append(']');
        }

        if (_clips.Count > 6) {
            sb.Append(" ...");
        }

        return sb.ToString();
    }
}
