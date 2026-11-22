using HarmonyLib;

namespace ACS.Experimental;

/// <summary>
/// 3D 主角开着时，跳过原版对这个主角的<b>绘制</b>（不是关 GameObject）。
///
/// <para>
/// <b>为什么不能关 GameObject</b>（源码核过，不是猜）：
/// <c>CardRenderer.Draw</c> 每帧先 <c>actor.SetActive(true)</c>，<c>CardActor.OnRender</c>
/// 第一行自己又 <c>this.SetActive(true)</c>。所以 <c>SetActive(false)</c> 只在两次绘制之间
/// 生效一瞬间，下一帧就被打回来 —— 表现就是闪、半透明、和模型叠在一起。
/// </para>
///
/// <para>
/// <b>为什么要跳 OnRender 而不只关 sr</b>：PCC 的身体确实是 actor 上的 SpriteRenderer，
/// 但武器 / 装备 tile 是原版方法体里直接 <c>RenderData.Draw(p)</c>，
/// BCS 自己的皮肤覆盖也是挂在这个方法的 postfix 上。跳过整个方法最干净：
/// 身体、武器、皮肤一起没有，而且不用去动 <c>pcc.data.temp</c>。
/// SpriteRenderer 本身还会被 Unity 每帧画（与 OnRender 无关），所以
/// <see cref="Model3D"/> 那边另外每帧把 sr / sr2 关掉。
/// </para>
///
/// <para>
/// <b>帽子单独处理</b>：<c>CharaRenderer.DrawHat</c> 由 <c>CharaRenderer.Draw</c> 调用，
/// 与 OnRender 无关，得单独跳。
/// </para>
/// </summary>
[HarmonyPatch]
internal static class Model3DHidePatch
{
    [HarmonyPrefix]
    [HarmonyPatch(typeof(CharaActorPCC), nameof(CharaActorPCC.OnRender))]
    private static bool SkipPccRender(CharaActorPCC __instance)
    {
        return !Model3D.HidesPc(__instance.owner);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(CharaRenderer), nameof(CharaRenderer.DrawHat))]
    private static bool SkipHat(CharaRenderer __instance)
    {
        return !Model3D.HidesPc(__instance.owner);
    }

    // 原版手持物（CharaRenderer.Draw 里 owner.IsPC 那条分支）也是立即绘制。
    // BCS 自己的 DrawHeldInFront 走的是 thing.renderer.Draw，不走这里，互不影响。
    [HarmonyPrefix]
    [HarmonyPatch(typeof(CharaRenderer), nameof(CharaRenderer.DrawHeld))]
    private static bool SkipHeld(CharaRenderer __instance)
    {
        return !Model3D.HidesPc(__instance.owner);
    }

    /// <summary>
    /// 主角自己的影子：本作的影子 pass 实测 <c>queue=4600, ZWrite=0, ZTest=Always</c>，
    /// 后画且无条件通过深度测试 —— 模型 z 挪多靠前都会被它整块盖住（「影子浮在身上」）。
    /// <para>
    /// 所以只能从源头不让主角这一步影子加入。<c>drawShadow</c> 在 <c>CardRenderer.Draw</c>
    /// 里只控制这个 RenderObject 自己的影子（物件 dummy 那条分支对角色不成立），
    /// 置 false 不影响其他角色、家具或地板的影子。
    /// </para>
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(CardRenderer), nameof(CardRenderer.Draw))]
    private static void SkipPcShadow(CardRenderer __instance, ref bool drawShadow)
    {
        if (Model3D.HidesPc(__instance.owner)) {
            drawShadow = false;
        }
    }
}
