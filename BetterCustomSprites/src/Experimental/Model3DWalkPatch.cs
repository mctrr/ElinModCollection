using HarmonyLib;

namespace ACS.Experimental;

/// <summary>
/// 3D 主角的「走慢一点」。
///
/// <para>
/// 挂 <c>Chara._Move</c> 的 postfix，而不是每帧看格子变化：原版的这一步时长
/// （<c>owner.actTime + EClass.player.renderExtraTime</c>）只在补间真正开始的那一帧
/// 被 <c>CharaRenderer.UpdatePosition</c> 读一次。晚一帧写只是「走完之后停一下」，
/// 看着一顿一顿；在 <c>_Move</c> 里写才是整体匀速走慢。
/// </para>
///
/// <para>
/// 只对主角生效，只在走动成功时加；NPC 的步速一个字节都不动。
/// </para>
/// </summary>
[HarmonyPatch]
internal static class Model3DWalkPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(Chara), nameof(Chara._Move))]
    private static void AfterMove(Chara __instance, Card.MoveResult __result)
    {
        if (__result != Card.MoveResult.Success || !Model3D.Enabled) {
            return;
        }

        // 判定主角用 HidesPc（OnPreCull 缓存的这一帧主角），不现读 EClass.pc：
        // 那个 getter 在读档 / 换场景时会抛，而且 Chara.IsPC 读的是 EClass.player.chara。
        if (!Model3D.HidesPc(__instance)) {
            return;
        }

        Model3D.OnPcMoved(__instance);
    }
}
