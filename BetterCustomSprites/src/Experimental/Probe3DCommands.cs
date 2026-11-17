using System.Globalization;
using ReflexCLI.Attributes;
using UnityEngine;

namespace ACS.Experimental;

/// <summary>
/// 3D 探针的控制台命令。与 <see cref="TuningCommands"/> 共用 <c>ACS</c> 前缀。
///
/// <para>
/// 用法：
/// <list type="bullet">
/// <item><c>ACS.Probe3D</c> —— 查询状态（是否开启、当前材质、当前模式）</item>
/// <item><c>ACS.Probe3D on</c> / <c>off</c> —— 开关（写配置，重启后保持）</item>
/// <item><c>ACS.Probe3D slab</c> —— 薄片模式：整体 z 压到 5%，对比地板切片</item>
/// <item><c>ACS.Probe3D cube</c> —— 实体立方体模式（默认），厚度 100%</item>
/// <item><c>ACS.Probe3D size 0.4</c> —— 立方体边长（世界单位），角色身高约 1.3</item>
/// <item><c>ACS.Probe3D info</c> —— 重打一遍环境快照（相机 / 深度精度 / 可用 shader）</item>
/// </list>
/// </para>
/// </summary>
[ConsoleCommandClassCustomizer("ACS")]
internal static class Probe3DCommands
{
    private const string Usage =
        " Usage: ACS.Probe3D [on|off|slab|cube|size <n>|info]";

    [ConsoleCommand]
    public static string Probe3D(string arg = "")
    {
        string a = arg.Trim().ToLowerInvariant();

        if (a.IsEmpty()) {
            return Status() + Usage;
        }

        switch (a) {
            case "on":
            case "true":
                ACS.Experimental.Probe3D.SetEnabled(true);
                return "3D 探针 = 开。" + Status();

            case "off":
            case "false":
                ACS.Experimental.Probe3D.SetEnabled(false);
                return "3D 探针 = 关（测试对象已销毁，视觉上与本功能不存在时一致）。";

            case "slab":
                ACS.Experimental.Probe3D.SlabMode = true;
                Rebuild();
                return "模式 = 薄片（z 压到 5%）。站到墙边看立方体是否还被「切」。" + Status();

            case "cube":
                ACS.Experimental.Probe3D.SlabMode = false;
                Rebuild();
                return "模式 = 实体立方体（z 100%）。" + Status();

            case "info":
                ACS.Experimental.Probe3D.DumpEnv();
                return "环境快照已请求，下一帧主角渲染时会打进 BepInEx 日志（[BCS/probe3d] 前缀）。";

            default:
                break;
        }

        if (a.StartsWith("size", System.StringComparison.Ordinal)) {
            string raw = a.Substring(4).Trim();
            if (raw.IsEmpty()) {
                return "当前 size = " + ACS.Experimental.Probe3D.CubeSize.ToString("0.###", CultureInfo.InvariantCulture)
                       + "。用法：ACS.Probe3D size <n>";
            }

            if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float size)
                || size <= 0f || size > 4f) {
                return "size 只接受 (0, 4] 的数字，收到 '" + raw + "'。";
            }

            ACS.Experimental.Probe3D.CubeSize = size;
            Rebuild();
            return "size = " + size.ToString("0.###", CultureInfo.InvariantCulture) + "。" + Status();
        }

        return "未知参数 '" + arg + "'。" + Usage;
    }

    /// <summary>改尺寸/模式后重新生成对象：直接 Teardown，下一帧 patch 会按新参数重建。</summary>
    private static void Rebuild() => ACS.Experimental.Probe3D.Teardown();

    private static string Status()
    {
        string shape = ACS.Experimental.Probe3D.SlabMode ? "薄片(z×0.05)" : "立方体";
        var cam = Camera.main;
        string camInfo = cam != null
            ? " | cam ortho=" + cam.orthographic + " size=" + cam.orthographicSize.ToString("0.###")
              + " near=" + cam.nearClipPlane.ToString("0.####") + " far=" + cam.farClipPlane.ToString("0.####")
            : " | cam=<null>";

        return "3D 探针 = " + (ACS.Experimental.Probe3D.Enabled ? "开" : "关")
               + " | 形状 = " + shape
               + " | size = " + ACS.Experimental.Probe3D.CubeSize.ToString("0.###", CultureInfo.InvariantCulture)
               + camInfo
               + " | 紫=无光照 白=受光（日志前缀 [BCS/probe3d]）";
    }
}
