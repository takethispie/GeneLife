using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Enums;

namespace Genelife.Application.Systems;

/// <summary>
/// System that handles action execution and need fulfillment.
/// </summary>
public class ActionSystem : ISimulationSystem
{
    private readonly World world;
    private readonly QueryDescription queryDescription;

    public ActionSystem(World world)
    {
        this.world = world;
        queryDescription = new QueryDescription().WithAll<CurrentAction, Needs>().WithNone<Dead>();
    }

    public string Name => "Action";
    public int Order => 300;
    public Cadence Cadence => Cadence.EveryTick;

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.DeltaTime);

    public void Update(float deltaTime)
    {
        world.Query(in queryDescription, (Entity entity, ref CurrentAction action, ref Needs needs) =>
            Act(world, deltaTime, entity, ref action, ref needs));
    }

    private static void Act(
        World world,
        float deltaTime,
        Entity entity,
        ref CurrentAction action,
        ref Needs needs)
    {
        if (action.Type == ActionType.Working)
        {
            // WorkScheduleSystem owns when a shift ends, so this never completes here - but the
            // countdown must move: the client renders it and the action ledger reads it as the open
            // span's expected end (a frozen value would report the shift at full length forever).
            action.TimeRemaining = MathF.Max(0f, action.TimeRemaining - deltaTime);
            return;
        }

        var modifier = world.TryGet<NeedsModifier>(entity, out var stored)
            ? stored
            : NeedsModifier.Neutral;
        var healthFactor = world.TryGet<Health>(entity, out var health)
            ? 0.6f + health.Value / 250f
            : 1f;

        action.TimeRemaining -= deltaTime;

        var canFulfill = CanFulfill(world, entity, action.Type);

        // Apply action effects while performing. Eating and hygiene require a
        // household purchase for genoses that have a ConsumptionState component;
        // legacy/test genoses without one keep the free-restoration behaviour.
        if (canFulfill)
        {
            switch (action.Type)
            {
                case ActionType.Sleeping:
                    needs.Energy = Math.Min(100f, needs.Energy + 5f * modifier.SleepRecovery * healthFactor * deltaTime);
                    break;
                case ActionType.Showering:
                    // Showering fills hygiene outright rather than trickling it in.
                    // The action still occupies the genos for its full duration.
                    needs.Hygiene = 100f;
                    break;
                case ActionType.Eating:
                    needs.Hunger = Math.Min(100f, needs.Hunger + 8f * healthFactor * deltaTime);
                    break;
                case ActionType.UsingToilet:
                    needs.Bladder = Math.Min(100f, needs.Bladder + 15f * deltaTime);
                    break;
                case ActionType.Idle:
                default:
                    break;
            }
        }

        // Action completed
        if (action.TimeRemaining > 0) return;

        // Fulfill the targeted need completely once the action finishes
        if (canFulfill)
        {
            switch (action.Type)
            {
                case ActionType.Sleeping:
                    needs.Energy = 100f;
                    break;
                case ActionType.Showering:
                    needs.Hygiene = 100f;
                    break;
                case ActionType.Eating:
                    needs.Hunger = 100f;
                    break;
                case ActionType.UsingToilet:
                    needs.Bladder = 100f;
                    break;
            }
        }

        action.Type = ActionType.Idle;
        action.TimeRemaining = 0;
    }

    private static bool CanFulfill(World world, Entity entity, ActionType action)
    {
        if (!world.TryGet<ConsumptionState>(entity, out var state))
            return true;

        // No monthly pass has run yet (fresh world or a newborn), so the purchase
        // flags have never been evaluated. Do not gate on them.
        if (state.LastSpendTick == 0)
            return true;

        return action switch
        {
            ActionType.Eating => state.FoodPurchased,
            ActionType.Showering => state.HygienePurchased,
            _ => true
        };
    }
}
