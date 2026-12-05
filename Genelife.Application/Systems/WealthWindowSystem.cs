using Arch.Core;
using Genelife.Economy;

namespace Genelife.Application.Systems;

/// <summary>
/// Samples household wealth once per in-game day for the windowed Gini (GLF-67). Read-only: it touches no
/// component, emits no event, and exists so the metrics snapshot can describe a <b>period</b> rather than the
/// instant it happened to run at.
/// </summary>
public sealed class WealthWindowSystem : ISimulationSystem
{
    private readonly World world;
    private readonly EconomyContext economy;

    public WealthWindowSystem(World world, EconomyContext economy)
    {
        this.world = world;
        this.economy = economy;
    }

    public string Name => "WealthWindow";
    public int Order => 605;
    public Cadence Cadence => new(Math.Max(1, economy.Clock.TicksPerDay));

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick);

    public void Update(long tick) => economy.WealthWindow.Sample(world);
}
