using System.Globalization;
using ACS.Experimental.Gltf;
using ReflexCLI.Attributes;

namespace ACS.Experimental;

/// <summary>
/// 3D 主角的控制台命令。
///
/// <para>
/// 用法：
/// <list type="bullet">
/// <item><c>ACS.Model3D</c> —— 查询状态（是否开启、加载了什么、当前 clip）</item>
/// <item><c>ACS.Model3D on</c> / <c>off</c> —— 开关（写配置）</item>
/// <item><c>ACS.Model3D load &lt;路径&gt;</c> —— 换模型文件（会重载，几秒）</item>
/// <item><c>ACS.Model3D clip &lt;idle&gt; &lt;move&gt;</c> —— 换状态对应的动画名</item>
/// <item><c>ACS.Model3D scale 1.2</c> / <c>y 0.05</c> / <c>yaw 200</c> —— 实时调参（写配置）</item>
/// <item><c>ACS.Model3D clips</c> —— 列出模型里所有动画名与时长</item>
/// </list>
/// </para>
/// </summary>
[ConsoleCommandClassCustomizer("ACS")]
internal static class Model3DCommands
{
    private const string Usage =
        " Usage: ACS.Model3D [on|off|load <path>|clip <idle> <move> [attack]|scale <n>|y <n>|yaw <deg>"
        + "|facing billboard|directional|speed <n>|walk <n>|lit on|off|light <n>|bright <n>|pitch <deg>"
        + "|halo <deg/s>|clips]";

    [ConsoleCommand]
    public static string Model3D(string arg = "")
    {
        string trimmed = arg.Trim();
        string head = trimmed;
        string tail = "";
        int space = trimmed.IndexOf(' ');
        if (space > 0) {
            head = trimmed.Substring(0, space);
            tail = trimmed.Substring(space + 1).Trim();
        }

        switch (head.ToLowerInvariant()) {
            case "":
                return ACS.Experimental.Model3D.Describe() + Usage;

            case "on":
            case "true":
                ACS.Experimental.Model3D.SetEnabled(true);
                return "3D 主角 = 开。\n" + ACS.Experimental.Model3D.Describe();

            case "off":
            case "false":
                ACS.Experimental.Model3D.SetEnabled(false);
                return "3D 主角 = 关（模型已销毁，主角恢复贴图皮肤）。";

            case "load":
                if (tail.IsEmpty()) {
                    return "用法：ACS.Model3D load <路径>（当前 " + ACS.Experimental.Model3D.Describe() + "）";
                }

                return ACS.Experimental.Model3D.LoadFile(tail);

            case "clip": {
                string[] parts = tail.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) {
                    return "用法：ACS.Model3D clip <idle动画名> <move动画名> [攻击动画名]";
                }

                ACS.Experimental.Model3D.IdleClipName = parts[0];
                ACS.Experimental.Model3D.MoveClipName = parts[1];
                if (parts.Length >= 3) {
                    ACS.Experimental.Model3D.AttackClipName = parts[2];
                }

                return "idle='" + parts[0] + "' move='" + parts[1] + "' attack='"
                       + ACS.Experimental.Model3D.AttackClipName + "'";
            }

            case "scale":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float scale)
                    || scale <= 0f) {
                    return "scale 只接受正数，收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetScale(scale);
                return "缩放×" + scale.ToString("0.###", CultureInfo.InvariantCulture);

            case "y":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float y)) {
                    return "y 接受数字（世界单位），收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetYOffset(y);
                return "Y 偏移 = " + y.ToString("0.###", CultureInfo.InvariantCulture);

            case "yaw":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float yaw)) {
                    return "yaw 接受角度（0~360），收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetYaw(yaw);
                return "朝向 = " + yaw.ToString("0.#", CultureInfo.InvariantCulture) + "°";

            case "clips":
                return ListClips();

            case "facing":
                if (tail.IsEmpty()) {
                    return "当前朝向 = " + (ACS.Experimental.Model3D.FacingMode == ACS.Experimental.Model3D.Facing.Directional
                        ? "随移动方向转身"
                        : "正面朝向相机")
                        + "。用法：ACS.Model3D facing billboard|directional";
                }

                if (tail.StartsWith("d", System.StringComparison.OrdinalIgnoreCase)
                    || tail.StartsWith("转", System.StringComparison.Ordinal)) {
                    ACS.Experimental.Model3D.SetDirectional(true);
                    return "朝向 = 随移动方向转身（真 3D：右走看侧面、上走看背面）。";
                }

                ACS.Experimental.Model3D.SetDirectional(false);
                return "朝向 = 正面朝向相机（立绘手感，和原版 2D 皮肤观感一致）。";

            case "speed":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float speed)
                    || speed <= 0f || speed > 4f) {
                    return "speed 只接受 (0, 4] 的数字，收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetAnimeSpeed(speed);
                return "动画速度×" + speed.ToString("0.###", CultureInfo.InvariantCulture)
                       + "（只影响动画，不影响地图移动速度）。";

            case "walk":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float walk)
                    || walk < 1f || walk > 4f) {
                    return "walk 只接受 [1, 4] 的倍率（1 = 原版步速，2 = 慢一倍），收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetWalkSlow(walk);
                return "移动减速×" + walk.ToString("0.###", CultureInfo.InvariantCulture)
                       + "（真的走慢：一格补间被拉长，期间世界暂停）。";

            case "lit":
                if (tail.IsEmpty()) {
                    return "当前材质 = " + (ACS.Experimental.Gltf.GltfLoader.LitMode ? "受光（有明暗）" : "平光（扁平，颜色准确）")
                           + "。用法：ACS.Model3D lit on|off（会重载模型，几秒）";
                }

                bool on = tail.StartsWith("on", System.StringComparison.OrdinalIgnoreCase)
                          || tail == "1" || tail.StartsWith("受", System.StringComparison.Ordinal);
                ACS.Experimental.Model3D.SetLit(on);
                return "材质 = " + (on ? "受光（有明暗，接近网页预览器的体积感）" : "平光（贴图原色直出）")
                       + "，正在重载模型…";

            case "light":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float intensity)
                    || intensity < 0f || intensity > 3f) {
                    return "light 只接受 [0, 3] 的强度，收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetLightIntensity(intensity);
                return "光照强度 = " + intensity.ToString("0.##", CultureInfo.InvariantCulture)
                       + "（只在受光模式有用）。";

            case "bright":
            case "brightness":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float bright)
                    || bright < 0.1f || bright > 1.5f) {
                    return "bright 只接受 [0.1, 1.5]，收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetBrightness(bright);
                return "亮度 = " + bright.ToString("0.##", CultureInfo.InvariantCulture)
                       + "（1.0 = 贴图原色；白发白裙可能被泛光烧白，0.85 左右一般最好看）。";

            case "halo":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float halo)
                    || halo < -360f || halo > 360f) {
                    return "halo 只接受 [-360, 360] 的角速度（度/秒，0 = 停），收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.HaloSpinSpeed = halo;
                return "光环自转 = " + halo.ToString("0", CultureInfo.InvariantCulture)
                       + "°/s（0 = 停；只改运行时，不写配置）。";

            case "pitch":
                if (!float.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out float pitch)
                    || pitch < -60f || pitch > 45f) {
                    return "pitch 只接受 [-60, 45] 的角度，收到 '" + tail + "'";
                }

                ACS.Experimental.Model3D.SetPitch(pitch);
                return "视角俯仰 = " + pitch.ToString("0.#", CultureInfo.InvariantCulture)
                       + "°（负数 = 俯视（-30 左右最像地图角度）；0 = 完全立正；正数 = 从下往上看）。";

            default:
                return "未知参数 '" + arg + "'。" + Usage;
        }
    }

    private static string ListClips()
    {
        try {
            var animator = FindAnimator();
            if (animator is null) {
                return "还没有加载模型。先 ACS.Model3D on（或在配置页填模型路径）。";
            }

            var sb = new System.Text.StringBuilder();
            sb.Append("共 ").Append(animator.Clips.Count).Append(" 条动画：");
            foreach (var clip in animator.Clips) {
                sb.Append("\n  ").Append(clip.Name)
                  .Append("  ").Append(clip.Duration.ToString("0.###", CultureInfo.InvariantCulture)).Append('s')
                  .Append("  tracks=").Append(clip.Tracks.Count);
            }

            return sb.ToString();
        }
        catch (System.Exception ex) {
            return "列动画失败：" + ex.Message;
        }
    }

    /// <summary>拿当前加载的动画器。字段是 private，走反射读一次，避免为命令再开一个 internal 属性。</summary>
    private static GltfAnimator? FindAnimator()
    {
        var field = typeof(ACS.Experimental.Model3D).GetField(
            "_animator",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return field?.GetValue(null) as GltfAnimator;
    }
}
