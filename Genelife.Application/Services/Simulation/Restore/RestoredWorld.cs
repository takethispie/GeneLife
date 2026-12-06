using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// The state one restore builds as it goes: the saved documents, the registry, the plan and the
/// network-id-to-entity maps the later steps need (a household restored early is the owner of a
/// property restored later).
///
/// <para>
/// <b>Two inputs, and only one of them was saved.</b> <see cref="State"/> is the snapshot's non-entity state
/// (spec, seed, options, tick, the ten collections the load still reads); <see cref="Entities"/> is what the
/// loader built from the projection's documents and is not part of any save (P2,
/// <c>docs/plans/event-sourced-world-state.md</c> §5). Before P2 both halves arrived in the same object, which is
/// why the payload could not stop carrying a copy of the world.
/// </para>
/// </summary>
internal sealed class RestoredWorld
{
    public RestoredWorld(
        PersistedWorldState state,
        LoadedEntityState entities,
        NetworkIdRegistry networkIds,
        PersistedMapRestorePlan? plan)
    {
        State = state;
        Entities = entities;
        NetworkIds = networkIds;
        Plan = plan;
    }

    public PersistedWorldState State { get; }

    /// <summary>The entity rows the loader built from documents. Never serialised, never written by a capture.</summary>
    public LoadedEntityState Entities { get; }

    public NetworkIdRegistry NetworkIds { get; }

    public PersistedMapRestorePlan? Plan { get; }

    public Dictionary<ulong, Entity> Genoses { get; } = new();

    public Dictionary<ulong, Entity> Companies { get; } = new();

    public Dictionary<ulong, Entity> Offices { get; } = new();

    public Dictionary<ulong, Entity> Postings { get; } = new();

    public Dictionary<ulong, Entity> Schools { get; } = new();

    public Dictionary<ulong, Entity> Properties { get; } = new();

    public Dictionary<ulong, Entity> Units { get; } = new();

    public Dictionary<ulong, Entity> Households { get; } = new();

    public Dictionary<ulong, Entity> UtilityNetworks { get; } = new();
}
