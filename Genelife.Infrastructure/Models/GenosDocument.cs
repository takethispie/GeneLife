using Genelife.Api.DTOs;

namespace Genelife.Api.Models;

public class GenosDocument
{
    public Guid Id { get; set; }
    public long NetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public float Hunger { get; set; }
    public float Energy { get; set; }
    public float Hygiene { get; set; }
    public float Bladder { get; set; }
    public string CurrentAction { get; set; } = string.Empty;
    public float ActionTimeRemaining { get; set; }
    public bool IsPlayerControlled { get; set; }
    public string? PlayerId { get; set; }
    public string Stage { get; set; } = string.Empty;
    public float Health { get; set; } = 100f;
    public float SkillTotal { get; set; }
    public string Seniority { get; set; } = string.Empty;
    public byte? SkinTone { get; set; }
    public byte? FaceShape { get; set; }
    public byte? HairColor { get; set; }
    public byte? HairStyle { get; set; }
    public byte? EyeColor { get; set; }
    public byte? BodyFrame { get; set; }
    public byte? HeightScale { get; set; }
    public byte? AgeBand { get; set; }
    public byte? Expression { get; set; }
    public byte? AppearanceVersion { get; set; }
    public long HouseholdNetworkId { get; set; }
    public long HousingUnitNetworkId { get; set; }
    public string Tenure { get; set; } = string.Empty;
    public string HousingTier { get; set; } = string.Empty;
    public long HousingBuildingNetworkId { get; set; }
    public long WorkplaceBuildingNetworkId { get; set; }
    public string? JobPosition { get; set; }
    public string? HousingUnitNumber { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }

    // ---- the 600-tick checkpoint's volatile components (P1b) -------------------------------------
    // Folded from WorldCheckpoint, which is the ONLY carrier of these values: they are recomputed every
    // tick, so no fact states them and no replay can derive them. A document is current to within 600
    // ticks (docs/plans/event-sourced-world-state.md §3.3), and CheckpointTick is the tick it is current
    // as of - the loader uses it to tell a document with checkpointed values from one without.

    /// <summary>True when the genos has a <c>TilePosition</c>; false means "no tile", not "tile 0,0".</summary>
    public bool HasTilePosition { get; set; }

    /// <summary>The interpolated point between the move's from-tile and to-tile, or 0 when not moving.</summary>
    public float SubTileX { get; set; }
    public float SubTileY { get; set; }

    public bool HasMoveTarget { get; set; }
    public int MoveTargetX { get; set; }
    public int MoveTargetY { get; set; }
    public int MoveFromX { get; set; }
    public int MoveFromY { get; set; }
    public int MoveToX { get; set; }
    public int MoveToY { get; set; }
    public float MoveProgress { get; set; }
    public bool IsMoving { get; set; }

    /// <summary>The tick of the last <c>WorldCheckpoint</c> folded onto this document; 0 means never.</summary>
    public long CheckpointTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public GenosStatus ToGenosStatus()
    {
        return new GenosStatus
        {
            NetworkId = (ulong)NetworkId,
            Name = Name,
            Age = Age,
            IsPlayerControlled = IsPlayerControlled,
            Hunger = MathF.Round(Hunger, 1),
            Energy = MathF.Round(Energy, 1),
            Hygiene = MathF.Round(Hygiene, 1),
            Bladder = MathF.Round(Bladder, 1),
            CurrentAction = CurrentAction,
            TimeRemaining = MathF.Round(ActionTimeRemaining, 2),
            X = X,
            Y = Y,
            TileX = TileX,
            TileY = TileY,
            HouseholdNetworkId = HouseholdNetworkId == 0 ? null : (ulong)HouseholdNetworkId,
            HousingUnitNetworkId = HousingUnitNetworkId == 0 ? null : (ulong)HousingUnitNetworkId,
            HousingBuildingNetworkId = HousingBuildingNetworkId == 0 ? null : (ulong)HousingBuildingNetworkId,
            WorkplaceBuildingNetworkId = WorkplaceBuildingNetworkId == 0 ? null : (ulong)WorkplaceBuildingNetworkId,
            JobPosition = JobPosition,
            HousingUnitNumber = HousingUnitNumber,
            Tenure = Tenure,
            HousingTier = HousingTier,
            Homeless = HousingUnitNetworkId == 0,
            Stage = Stage,
            Health = (decimal)MathF.Round(Health, 1),
            TopSkill = string.Empty,
            Seniority = Seniority,
            Appearance = SkinTone is null ? null : new AppearanceDto
            {
                SkinTone = SkinTone.Value,
                FaceShape = FaceShape ?? 0,
                HairColor = HairColor ?? 0,
                HairStyle = HairStyle ?? 0,
                EyeColor = EyeColor ?? 0,
                BodyFrame = BodyFrame ?? 0,
                HeightScale = HeightScale ?? 0,
                AgeBand = AgeBand ?? 0,
                Expression = Expression ?? 0,
                AppearanceVersion = AppearanceVersion ?? 1
            }
        };
    }
}