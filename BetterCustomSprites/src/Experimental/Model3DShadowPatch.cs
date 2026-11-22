using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ACS.Experimental;

/// <summary>
/// 主角自己的影子抑制，单独一个类。
///
/// <para>
/// <b>为什么单独</b>：<c>CardRenderer.Draw</c> 有两个重载
/// （<c>Draw(RenderParam)</c> / <c>Draw(RenderParam, ref Vector3, bool)</c>）。
/// 把影子补丁写进 <see cref="Model3DHidePatch"/> 时用了 <c>nameof(CardRenderer.Draw)</c>，
/// Harmony 抛 <c>AmbiguousMatchException</c> —— 而且不是只丢这一个补丁，
/// 是<b>整类四个补丁全部不注册</b>（实测 23.362 日志：PCC 身体 / 帽子 / 手持 / 影子一起没了）。
/// 单独成类 + <c>HarmonyTargetMethod</c> 精确选带 <c>bool drawShadow</c> 的重载。
/// </para>
///
/// <para>
/// <b>为什么必须拦绘制而不是挪深度</b>：影子 pass 实测 <c>queue=4600, ZWrite=0, ZTest=Always</c>，
/// 它后画且无条件通过深度测试 —— 模型 z 挪多靠前都会被整块盖在身上。
/// <c>drawShadow</c> 只控制这个 RenderObject 自己的一步影子的加入，
/// 置 false 不影响其他角色、家具或地板的影子。
/// </para>
/// </summary>
[HarmonyPatch]
internal static class Model3DShadowPatch
{
    /// <summary>精确选 <c>Draw(RenderParam, ref Vector3, bool)</c>，避开无参重载。</summary>
    [HarmonyTargetMethod]
    private static MethodBase TargetDraw()
    {
        return AccessTools.Method(
            typeof(CardRenderer),
            "Draw",
            new[] { typeof(RenderParam), typeof(Vector3).MakeByRefType(), typeof(bool) })
               ?? throw new MissingMethodException("CardRenderer.Draw(RenderParam, ref Vector3, bool) not found");
    }

    [HarmonyPrefix]
    private static void SkipPcShadow(CardRenderer __instance, ref bool drawShadow)
    {
        if (Model3D.HidesPc(__instance.owner)) {
            drawShadow = false;
        }
    }
}
