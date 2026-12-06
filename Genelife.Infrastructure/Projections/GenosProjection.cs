using Genelife.Api.Models;
using Genelife.Life;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

public partial class GenosProjection : EventProjection
{
    /// <summary>
    /// A genos comes into being. Since P1c the creation fact also states the trait set the genos was
    /// generated with, and this is the only event that can: no later fact carries <c>Sex</c>,
    /// <c>Temperament</c>, <c>Aptitude</c>, <c>Morphotype</c>, <c>Handedness</c>, <c>HeightPotential</c> or
    /// the colour genes. A creation fact written before P1c carries none, so the document keeps
    /// <c>TraitsMigrated = false</c> and the restore derives them deterministically from the world seed
    /// (its existing migration path), rather than loading zeroed traits.
    /// </summary>
    public GenosDocument Create(GenosCreated e)
    {
        var document = new GenosDocument
        {
            Id = DocumentIds.ForNetworkId(e.NetworkId),
            NetworkId = (long)e.NetworkId,
            Name = e.Name,
            Age = e.Age,
            Stage = LifecycleClassifier.Classify(e.Age).ToString(),
            // The creation-time volatile state (see the newborn path): a genos younger than one checkpoint
            // cadence has no checkpoint rows, and these are the values creation gives it.
            Hunger = 100f,
            Energy = 100f,
            Hygiene = 100f,
            Bladder = 100f,
            CurrentAction = "Idle",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        if (e.Traits is { } traits)
        {
            document.TraitsMigrated = true;
            document.AppearanceMigrated = true;
            document.Sex = traits.Sex;
            document.Temperament = traits.Temperament;
            document.Aptitude = traits.Aptitude;
            document.Morphotype = traits.Morphotype;
            document.Handedness = traits.Handedness;
            document.HeightPotential = traits.HeightPotential;
            document.EyeColorTrait = traits.EyeColor;
            document.HairColorTrait = traits.HairColor;
            document.SkinToneTrait = traits.SkinTone;
            document.FaceShapeTrait = traits.FaceShape;
            document.AppearanceVersion = (byte)Math.Clamp(traits.AppearanceVersion, 1, byte.MaxValue);
        }

        return document;
    }

    public async Task Project(GenosActionStarted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.NetworkId, doc =>
        {
            doc.CurrentAction = e.ActionType;
            doc.ActionTimeRemaining = e.Duration;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(GenosActionCompleted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.NetworkId, doc =>
        {
            doc.CurrentAction = "Idle";
            doc.ActionTimeRemaining = 0f;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(GenosNeedsChanged e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.NetworkId, doc =>
        {
            doc.Hunger = e.Hunger;
            doc.Energy = e.Energy;
            doc.Hygiene = e.Hygiene;
            doc.Bladder = e.Bladder;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// Folds the 600-tick checkpoint onto the documents (P1b,
    /// <c>docs/plans/event-sourced-world-state.md</c> §3.1 and §3.2). This is the projection's only source
    /// for the volatile components - needs, action and remaining time, world position, tile and sub-tile
    /// position, move state - because they are recomputed every tick and no fact states them.
    ///
    /// <para>
    /// <b>Update only, never create.</b> A checkpoint is state about entities that already exist: a genos
    /// document is created by <see cref="Create(GenosCreated)"/> and deleted by <see cref="Project(GenosDeleted, IDocumentOperations)"/>.
    /// Creating one here would resurrect a genos the log says is gone, and would build a document out of
    /// a checkpoint that carries no name, age or appearance.
    /// </para>
    /// </summary>
    public async Task Project(WorldCheckpoint e, IDocumentOperations ops)
    {
        foreach (var checkpoint in e.Genoses)
        {
            var documentId = DocumentIds.ForNetworkId(checkpoint.NetworkId);
            var doc = await ops.LoadAsync<GenosDocument>(documentId);
            if (doc is null)
                continue;

            doc.Hunger = checkpoint.Hunger;
            doc.Energy = checkpoint.Energy;
            doc.Hygiene = checkpoint.Hygiene;
            doc.Bladder = checkpoint.Bladder;
            doc.CurrentAction = checkpoint.ActionType;
            doc.ActionTimeRemaining = checkpoint.ActionTimeRemaining;
            doc.X = checkpoint.X;
            doc.Y = checkpoint.Y;
            doc.HasTilePosition = checkpoint.HasTilePosition;
            doc.TileX = checkpoint.TileX;
            doc.TileY = checkpoint.TileY;
            doc.SubTileX = checkpoint.SubTileX;
            doc.SubTileY = checkpoint.SubTileY;
            doc.HasMoveTarget = checkpoint.HasMoveTarget;
            doc.MoveTargetX = checkpoint.MoveTargetX;
            doc.MoveTargetY = checkpoint.MoveTargetY;
            doc.MoveFromX = checkpoint.MoveFromX;
            doc.MoveFromY = checkpoint.MoveFromY;
            doc.MoveToX = checkpoint.MoveToX;
            doc.MoveToY = checkpoint.MoveToY;
            doc.MoveProgress = checkpoint.MoveProgress;
            doc.IsMoving = checkpoint.IsMoving;
            // The open shift (P1c): ShiftStarted/ShiftEnded are deliberately never persisted, so a
            // checkpoint is the only carrier WorkSchedule's live state can have.
            doc.IsAtWork = checkpoint.IsAtWork;
            doc.ShiftTicksRemaining = checkpoint.ShiftTicksRemaining;
            doc.LastShiftStartTick = checkpoint.LastShiftStartTick;
            doc.LastShiftEndTick = checkpoint.LastShiftEndTick;
            doc.WagePaidDay = checkpoint.WagePaidDay;
            doc.CheckpointTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
            ops.Store(doc);
        }
    }

    public async Task Project(GenosAged e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Age = e.Age;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// The lifecycle's stage edge (P1c): the stage, the tick it was entered at, and the cause — the three
    /// values <c>Lifecycle</c> carries that no other fact states. The parser tolerates an unknown cause, so
    /// a cause string added to the enum later still loads.
    /// </summary>
    public async Task Project(LifeStageChanged e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Stage = e.To;
            doc.StageEnteredTick = e.Tick;
            if (!string.IsNullOrWhiteSpace(e.Cause))
                doc.StageCause = e.Cause;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(HealthDeclined e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Health = e.Health;
            doc.HealthDeclineRate = e.DeclineRate;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(CareNeeded e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Health = e.Health;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// A graduate: the education stage ends and the job search starts, at the salary the fact states. P1c
    /// folds the second half, because <c>JobSeeker</c> is an ECS component the loader must produce and no
    /// other fact states that a search began.
    /// </summary>
    public async Task Project(StudentGraduated e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Stage = "Work";
            doc.IsLookingForWork = true;
            if (e.DesiredSalaryCents > 0)
                doc.DesiredSalaryCents = e.DesiredSalaryCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(PromotionGranted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Seniority = e.To;
            if (e.SalaryCents > 0)
                doc.SalaryCents = e.SalaryCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(DemotionApplied e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Seniority = e.To;
            if (e.SalaryCents > 0)
                doc.SalaryCents = e.SalaryCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(AppearanceMigrated e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.SkinTone = (byte)e.SkinTone;
            doc.FaceShape = (byte)e.FaceShape;
            doc.AppearanceVersion = e.AppearanceVersion;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(AppearanceVersionChanged e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.AppearanceVersion = e.ToVersion;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(GenosDeleted e, IDocumentOperations ops)
    {
        var doc = await FindByNetworkId(ops, e.NetworkId);
        if (doc != null)
            ops.Delete<GenosDocument>(doc.Id);
    }

    private static async Task<GenosDocument?> FindByNetworkId(IDocumentOperations ops, ulong networkId)
    {
        var documentId = DocumentIds.ForNetworkId(networkId);
        var pending = await ops.LoadAsync<GenosDocument>(documentId);
        if (pending is not null)
            return pending;

        return await ops.Query<GenosDocument>().FirstOrDefaultAsync(x => x.NetworkId == (long)networkId);
    }

    private static async Task UpdateByNetworkId(IDocumentOperations ops, ulong networkId, Action<GenosDocument> update)
    {
        var doc = await FindByNetworkId(ops, networkId);
        if (doc != null)
        {
            update(doc);
            ops.Store(doc);
        }
    }
}