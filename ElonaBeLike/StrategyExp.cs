using HarmonyLib;

namespace ElonaBeLike;

/// <summary>
/// 命令战略经验：被命令的队友（守住 / 巡逻）在交战时，按原版自动战斗的数值与节奏给 PC 加战略技能经验。
///
/// 原版出处 Elin/GoalCombat.cs，Run() 的战斗循环里：
///     if (this is GoalAutoCombat)
///     {
///         if (owner.IsPC) { ActionMode.Adv.SetTurbo(...); }
///         owner.ModExp(135, 20f);     // SKILL.strategy = 135（2026-11-30 本体签名由 int 改为 float）
///     }
/// 也就是说「自动战斗每回合 +20 战略经验」是原版里战略经验的唯一来源，而且它只在
/// PC 自己跑 GoalAutoCombat 时触发。队友作战跑的是普通 GoalCombat（this is GoalAutoCombat 为 false），
/// 所以被命令的队友打得再凶，PC 的战略技能也一分不涨。
///
/// 这里把断掉的那一段接上：PC 每回合检查一次「有没有被命令的队友正在交战」，有就照原版发同样的 20 点。
/// 挂在 Chara.Tick 上而不是队友身上，是为了让收益有上界——无论派出几个队友，
/// PC 每回合最多只拿一次，和原版 PC 自己自动战斗时的速率一致。
/// </summary>
[HarmonyPatch]
internal static class CommandStrategyExp
{
    /// <summary>
    /// 照搬 GoalCombat.Run 里自动战斗那一行的数值，不做额外放大。
    /// 2026-11-30 本体更新把 <c>Card.ModExp</c> 第二参数从 int 改成 float。旧编译产物绑定的是
    /// (int,int) 的 token，进游戏后在 Chara.Tick postfix 处抛 MissingMethodException（红字）。
    /// 所以这里必须写 float 字面量（20f），让编译器绑定到新签名 (int,float)；
    /// <c>ElementContainer.ModExp(int,float,bool)</c> 签名没变，别一起改。
    /// </summary>
    private const float StrategyExpPerTurn = 20f;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(Chara), nameof(Chara.Tick))]
    private static void PcTurnPostfix(Chara __instance)
    {
        if (!__instance.IsPC || !__instance.IsAliveInCurrentZone)
        {
            return;
        }

        // PC 自己开着自动战斗时，原版那一行已经在发这 20 点，不重复发。
        if (__instance.ai is GoalAutoCombat)
        {
            return;
        }

        if (!CommandRegistry.AnyCommandedInCombat())
        {
            return;
        }

        // 下沉调用到 ElementContainer.ModExp(int,float,bool)：该签名在稳定版/夜间版完全一致，
        // 绕开 Card.ModExp 在 2026-11-30 由 (int,int) 改为 (int,float) 的本体签名变化，一个 DLL 两版通吃。
        // Chara.isChara 恒 true，Card.ModExp 里那句守卫原本就恒通过，语义等价。
        __instance.elements.ModExp(SKILL.strategy, StrategyExpPerTurn);
        Plugin.LogDebug($"命令交战 -> PC 战略经验 +{StrategyExpPerTurn}");
    }
}
