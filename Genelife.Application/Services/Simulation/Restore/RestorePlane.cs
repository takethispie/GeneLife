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

/// <summary>Rehydrates the immutable terrain and the chunk store from the saved spec.</summary>
internal sealed class RestorePlane : RestoreStep
{
    public RestorePlane(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var plan = Restored.Plan;

        // Schema v17+ persists the world as its spec; the map is rebuilt on restore. From v19 on,
        // the save also carries the store's edits, which are rehydrated on top of that base. From v21
        // (P1) the base is the world's STORED plane, decoded by MapPlaneCodec.Resolve before anything
        // was built — so no bootstrap plane is generated here or anywhere else.
        if (plan is not null)
        {
            // The map Initialize built (validated above: the generator identity, the field-by-field
            // options and the signature's own digests; and, for the plane, its identity, digest and
            // dimensions), so the tiles are the ones this world's save describes — no second run, no
            // second generator, and no regeneration to fill a missing plane.
            var generated = mapContext!.Generated;

            if (plan.HasEdits)
            {
                var store = generated.ChunkStore
                    ?? throw new InvalidOperationException(
                        "The persisted world carries edits, but the regenerated map has no chunk store to apply them to.");

                // Baked records + journal deltas + revisions, with no materialisation. The grid may
                // have cached base chunks while spawning; those predate the edits and must go.
                store.Rehydrate(plan.Store);
                generated.Tiles.InvalidateAll();
            }

            mapContext.LoadRestored(generated, plan.LayoutVersion);
        }
    }
}
