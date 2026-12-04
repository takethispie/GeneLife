using System.Text.Json.Serialization;

namespace Genelife.Api.DTOs;

public class GenosStatus
{
    public ulong NetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public bool IsPlayerControlled { get; set; }
    public float Hunger { get; set; }
    public float Energy { get; set; }
    public float Hygiene { get; set; }
    public float Bladder { get; set; }
    public string CurrentAction { get; set; } = string.Empty;
    public float TimeRemaining { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }
    public bool HasMoveTarget { get; set; }
    public int MoveTargetX { get; set; }
    public int MoveTargetY { get; set; }
    /// <summary>
    /// This genos' money, in the world currency. <b>Absent on the wire for a player</b> (GLF-72, PO ruling
    /// 2026-12-04: needs are public, per-genos money is operator-only), which is why the type is nullable
    /// and the field is omitted rather than sent as <c>0</c> — <b>a <c>0</c> is a real balance</b>, and a
    /// player cannot tell "broke" from "not yours to see" if we send it. An admin receives the number.
    /// Read the player's own money from the endpoints that resolve identity server-side
    /// (<c>/api/player/me</c>, <c>/api/causes/me</c>), never from this town read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? WalletBalance { get; set; }

    /// <summary>As <see cref="WalletBalance"/>: absent for a player, a number for an operator.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SavingsBalance { get; set; }
    public decimal UnmetDemand { get; set; }
    public ulong? HouseholdNetworkId { get; set; }
    public ulong? HousingUnitNetworkId { get; set; }
    public ulong? HousingBuildingNetworkId { get; set; }
    public ulong? WorkplaceBuildingNetworkId { get; set; }
    public string? HousingUnitNumber { get; set; }
    public string? JobPosition { get; set; }
    public string Tenure { get; set; } = string.Empty;
    public string HousingTier { get; set; } = string.Empty;
    public bool Homeless { get; set; }
    public string Stage { get; set; } = string.Empty;
    public decimal Health { get; set; }
    public string TopSkill { get; set; } = string.Empty;
    public string Seniority { get; set; } = string.Empty;
    public bool IsDead { get; set; }
    public AppearanceDto? Appearance { get; set; }

    /// <summary>
    /// A copy of this row with the per-genos money removed — the shape a <c>Player</c> caller receives.
    /// A copy, never an edit: the same <see cref="GenosStatus"/> instances are shared by the cached town
    /// payload that admins read, and nulling them in place would empty the operator's view (GLF-72).
    /// </summary>
    public GenosStatus WithoutMoney()
    {
        var copy = (GenosStatus)MemberwiseClone();
        copy.WalletBalance = null;
        copy.SavingsBalance = null;
        return copy;
    }
}
