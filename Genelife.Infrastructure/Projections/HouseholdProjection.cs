using Genelife.Api.Models;
using Genelife.Enums;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The household family's fold (P1d, <c>docs/plans/event-sourced-world-state.md</c> §5): every fact that
/// changes a household's state, its tenancy, its arrears and notice ladder, its debt and its membership list,
/// folded onto <see cref="HouseholdDocument"/>. The columns it writes are exactly what
/// <c>WorldRestoreService</c> reads to build the <c>Household</c>, <c>HouseholdMember</c> and <c>Residence</c>
/// components without the world snapshot.
///
/// <para>
/// <b>The rule these handlers follow (the same one P1c's genos residuals follow).</b> A fact that states a
/// transition sets the value or applies its delta; nothing is written here that no fact states. Where a
/// value cannot be a delta it is carried as an <b>after-value</b> on the fact that changed it
/// (<c>rent_paid.ArrearsCents</c>, <c>utility_bill_paid.ArrearsCents</c>, <c>tenant_evicted.DebtCents</c>),
/// because the simulation settles a household's money out of <i>pooled</i> cash — which member could pay
/// decides what is left over, and no replay of the input amounts reproduces that.
/// </para>
///
/// <para>
/// <b>Update only, never create — except the creation fact.</b> A household document is created by
/// <see cref="Create(HouseholdFormed)"/> and deleted by <see cref="Project(HouseholdDissolved, IDocumentOperations)"/>.
/// Every other handler skips a household it has no document for, so a fact that arrives for a household the
/// log never formed cannot resurrect one out of a fragment of itself.
/// </para>
/// </summary>
public sealed partial class HouseholdProjection : EventProjection
{
    // ---- identity -----------------------------------------------------------------------------------

    public HouseholdDocument Create(HouseholdFormed e)
    {
        var document = new HouseholdDocument
        {
            Id = DocumentIds.ForNetworkId(e.HouseholdId),
            NetworkId = (long)e.HouseholdId,
            FormedTick = e.Tick,
            HeadNetworkId = (long)e.HeadId,
            Tenure = Tenure.Renter.ToString(),
            MoveInTick = e.Tick,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        // A household is formed with its head as its only member (HouseholdRepository.Create adds that
        // membership as its own fact, so this is the entry for a stream that only carried household_formed —
        // the generator and inflow paths emit both, and the duplicate is a no-op).
        if (e.HeadId != 0)
            document.Members.Add(new HouseholdMemberDocument
            {
                GenosNetworkId = (long)e.HeadId,
                Role = HouseholdRole.Head.ToString(),
                JoinedTick = e.Tick
            });

        RecomputeMemberCount(document);
        return document;
    }

    public async Task Project(HouseholdDissolved e, IDocumentOperations ops)
    {
        var document = await ops.LoadAsync<HouseholdDocument>(DocumentIds.ForNetworkId(e.HouseholdId));
        if (document is not null)
            ops.Delete<HouseholdDocument>(document.Id);
    }

    // ---- heads and members --------------------------------------------------------------------------

    /// <summary>
    /// A membership edge. The role is the fact's, and the head is set when the fact names a head
    /// (<c>HouseholdRepository.AddMember</c> promotes the first member to head).
    /// </summary>
    public Task Project(HouseholdMemberJoined e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            UpsertMember(document, e.GenosId, e.Role, e.Tick);
            if (e.Role == nameof(HouseholdRole.Head) || document.HeadNetworkId == 0)
                document.HeadNetworkId = (long)e.GenosId;
        });

    public Task Project(HouseholdMemberLeft e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.Members.RemoveAll(member => member.GenosNetworkId == (long)e.GenosId);
            if (document.HeadNetworkId == (long)e.GenosId)
                document.HeadNetworkId = 0; // household_head_changed names the successor, when there is one
            // Every path that empties a household in the simulation also moves it out of its unit
            // (HousingRegistry.MoveOut on a zero member count), so an empty household holds no unit here either.
            if (document.Members.Count == 0)
                document.UnitNetworkId = 0;
            RecomputeMemberCount(document);
        });

    /// <summary>
    /// A newborn joins its guardian's household (<c>ChildBorn.HouseholdNetworkId</c>) as a child. Every birth
    /// path emits this fact — the birth system, the player's respawn child and the admin path — so no separate
    /// join is emitted for it.
    /// </summary>
    public Task Project(ChildBorn e, IDocumentOperations ops) =>
        e.HouseholdNetworkId == 0
            ? Task.CompletedTask
            : Update(ops, e.HouseholdNetworkId, document =>
                UpsertMember(document, e.ChildNetworkId, nameof(HouseholdRole.Child), e.Tick));

    /// <summary>
    /// A member's role inside the household changed (an adult child staying at home becomes a
    /// <c>Relative</c>). No head edge moves, so the head is untouched.
    /// </summary>
    public Task Project(HouseholdMemberRoleChanged e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            var member = document.Members.FirstOrDefault(entry => entry.GenosNetworkId == (long)e.GenosId);
            if (member is null)
            {
                // The membership is stated by the role fact for a member the fold has not seen yet.
                UpsertMember(document, e.GenosId, e.Role, e.Tick);
                return;
            }

            member.Role = e.Role;
        });

    /// <summary>
    /// The head edge: the fact names the successor, and the successor holds the head role — the same two
    /// things the simulation stores (<c>Household.Head</c> and the promoted member's <c>Role</c>).
    /// </summary>
    public Task Project(HouseholdHeadChanged e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.HeadNetworkId = (long)e.HeadId;
            if (e.HeadId == 0)
                return;

            var member = document.Members.FirstOrDefault(m => m.GenosNetworkId == (long)e.HeadId);
            if (member is not null)
            {
                member.Role = HouseholdRole.Head.ToString();
            }
            else
            {
                // A head the member list does not carry yet: the promotion fact states the membership too.
                UpsertMember(document, e.HeadId, nameof(HouseholdRole.Head), e.Tick);
            }
        });

    // ---- the tenancy --------------------------------------------------------------------------------

    /// <summary>
    /// A tenancy: the unit, the tenure, the lease rent and the move-in tick. <c>TryAssign</c> also resets the
    /// notice ladder and the overburden counter unconditionally, and the arrears only when the fact says so
    /// (<see cref="TenancyStarted.ResetArrears"/>) — a voluntary move keeps them.
    /// </summary>
    public Task Project(TenancyStarted e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.UnitNetworkId = (long)e.UnitId;
            document.Tenure = e.Tenure;
            document.MonthlyRentCents = e.MonthlyRentCents;
            document.MoveInTick = e.Tick;
            document.LastRentTick = e.Tick;
            document.LastUtilityTick = e.Tick;
            ResetNotice(document);
            document.OverburdenMonths = 0;

            if (e.ResetArrears == true)
            {
                document.RentArrearsCents = 0;
                document.UtilityArrearsCents = 0;
                document.ArrearsCycles = 0;
                document.NoUtilities = false;
            }
        });

    /// <summary>The rent the lease is charged from, re-priced at the year boundary (<see cref="HouseholdRentAdjusted"/>).</summary>
    public Task Project(HouseholdRentAdjusted e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.MonthlyRentCents = e.MonthlyRentCents;
            if (e.UnitId != 0)
                document.UnitNetworkId = (long)e.UnitId;
        });

    /// <summary>
    /// The move itself, as <c>HousingAllocator.TryAssign</c> emits it alongside the tenancy fact — including the
    /// homeless case, where the target unit is 0.
    /// </summary>
    public Task Project(HouseholdRelocated e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document => document.UnitNetworkId = (long)e.ToUnitId);

    /// <summary>
    /// A voluntary move: <c>HousingMoveSystem</c> sets the cooldown marker and clears the overburden counter on
    /// top of the assignment the tenancy fact already folded.
    /// </summary>
    public Task Project(HouseholdMoved e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.UnitNetworkId = (long)e.ToUnitId;
            document.LastMoveTick = e.Tick;
            document.OverburdenMonths = 0;
        });

    public Task Project(HouseholdHomeless e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, ClearUnit);

    /// <summary>
    /// The rent-burden counter, emitted only when its value changes (including back to zero).
    /// </summary>
    public Task Project(HouseholdOverburdenRecorded e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document => document.OverburdenMonths = e.OverburdenMonths);

    // ---- rent and utility arrears -------------------------------------------------------------------

    /// <summary>
    /// Rent posted and paid: the tick, and — when the fact carries it — the arrears the posting left. Arrears
    /// reaching zero ends the ladder, which is what <c>RentSystem</c> stores alongside it.
    /// </summary>
    public Task Project(RentPaid e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.LastRentTick = e.Tick;
            if (e.ArrearsCents is not { } arrears)
                return;

            document.RentArrearsCents = arrears;
            if (arrears == 0)
                ResetNotice(document);
        });

    /// <summary>
    /// A missed posting: the arrears grow by what could not be paid, and <c>ArrearsCycles</c> is the fact's own
    /// "months behind" (the rent system derives it from the arrears, so it is not a count of misses).
    /// </summary>
    public Task Project(RentMissed e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.LastRentTick = e.Tick;
            document.RentArrearsCents += Math.Max(0, e.DueCents - e.PaidCents);
            document.ArrearsCycles = Math.Max(document.ArrearsCycles, e.ArrearsCycles);
        });

    public Task Project(LateFeeApplied e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.RentArrearsCents += e.FeeCents;
            document.ArrearsCycles = Math.Max(document.ArrearsCycles, e.ArrearsCycles);
        });

    public Task Project(RentArrearsCleared e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.RentArrearsCents = 0;
            ResetNotice(document);
        });

    public Task Project(UtilityBillPaid e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.LastUtilityTick = e.Tick;
            if (e.ArrearsCents is { } arrears)
                SetUtilityArrears(document, arrears);
        });

    public Task Project(UtilityArrearsRecorded e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.LastUtilityTick = e.Tick;
            SetUtilityArrears(document, e.ArrearsCents);
        });

    /// <summary>
    /// The eviction-notice ladder. Stage 3 is the formal notice with a cure window; stages 1 and 2 are the
    /// warning and the late step and carry no cure window (0). All three are the same fact because the fact
    /// already carries the stage and the deadline, and a stage the ladder reached with no fact was a hole in
    /// this event rather than a missing concept.
    /// </summary>
    public Task Project(TenantNoticeIssued e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.NoticeStage = e.Stage;
            document.NoticeStartedTick = e.Tick;
            document.CureDeadlineTick = e.CureDeadlineTick;
        });

    /// <summary>
    /// A player paid arrears by hand: the fact's split decrements the two pots, and clearing the rent arrears
    /// ends the ladder — exactly what <c>PlayerActionService.ApplyPayArrears</c> writes.
    /// </summary>
    public Task Project(PlayerArrearsPaid e, IDocumentOperations ops) =>
        e.HouseholdNetworkId == 0
            ? Task.CompletedTask
            : Update(ops, e.HouseholdNetworkId, document =>
            {
                var rent = e.RentCents;
                var utility = e.UtilityCents;
                if (rent is null && utility is null)
                {
                    // A payment written before P1d states no split. The ledger leg it left is a single
                    // arrears debit, so the split is not recoverable from any other fact; the load's
                    // household arrears are then behind by this one payment (bounded, stated, no default).
                    return;
                }

                document.RentArrearsCents = Math.Max(0, document.RentArrearsCents - (rent ?? 0));
                SetUtilityArrears(document, Math.Max(0, document.UtilityArrearsCents - (utility ?? 0)));
                if (document.RentArrearsCents == 0)
                    ResetNotice(document);
            });

    /// <summary>An estate settled part of the household's arrears (<see cref="HouseholdArrearsSettled"/>).</summary>
    public Task Project(HouseholdArrearsSettled e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.RentArrearsCents = Math.Max(0, document.RentArrearsCents - e.RentCents);
            SetUtilityArrears(document, Math.Max(0, document.UtilityArrearsCents - e.UtilityCents));
            if (document.RentArrearsCents == 0)
                ResetNotice(document);
        });

    // ---- eviction -----------------------------------------------------------------------------------

    /// <summary>
    /// The eviction: the unit is lost, the arrears and the ladder are wiped, the overburden counter is cleared,
    /// and the moving fee the pooled cash could not cover becomes household debt.
    /// </summary>
    public Task Project(TenantEvicted e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            ClearUnit(document);
            document.RentArrearsCents = 0;
            document.UtilityArrearsCents = 0;
            document.ArrearsCycles = 0;
            document.NoUtilities = false;
            document.OverburdenMonths = 0;
            ResetNotice(document);

            if (e.DebtCents is { } debt)
                document.DebtCents = debt;
        });

    // ---- helpers ------------------------------------------------------------------------------------

    private static void ClearUnit(HouseholdDocument document)
    {
        // The unit is the only thing MoveOut takes: the tenure and the lease rent stay on the record until the
        // next tenancy states them, exactly as HousingRegistry.MoveOut leaves them.
        document.UnitNetworkId = 0;
    }

    private static void ResetNotice(HouseholdDocument document)
    {
        document.ArrearsCycles = 0;
        document.NoticeStage = 0;
        document.NoticeStartedTick = 0;
        document.CureDeadlineTick = 0;
    }

    private static void SetUtilityArrears(HouseholdDocument document, long arrears)
    {
        document.UtilityArrearsCents = arrears;
        // UtilityConsumptionSystem keeps this in step with the meter's service levels; until P1e owns the
        // meter, the utility facts are what a load has, and an arrears-free household is back on supply.
        document.NoUtilities = arrears > 0;
    }

    private static void UpsertMember(HouseholdDocument document, ulong genosNetworkId, string role, long tick)
    {
        if (genosNetworkId == 0)
            return;

        var id = (long)genosNetworkId;
        var member = document.Members.FirstOrDefault(entry => entry.GenosNetworkId == id);
        if (member is null)
        {
            document.Members.Add(new HouseholdMemberDocument
            {
                GenosNetworkId = id,
                Role = string.IsNullOrWhiteSpace(role) ? HouseholdRole.Other.ToString() : role,
                JoinedTick = tick
            });
        }
        else if (!string.IsNullOrWhiteSpace(role))
        {
            member.Role = role;
        }

        RecomputeMemberCount(document);
    }

    private static void RecomputeMemberCount(HouseholdDocument document) =>
        document.MemberCount = document.Members.Count;

    private static async Task Update(
        IDocumentOperations ops,
        ulong householdNetworkId,
        Action<HouseholdDocument> update)
    {
        if (householdNetworkId == 0)
            return;

        var document = await ops.LoadAsync<HouseholdDocument>(DocumentIds.ForNetworkId(householdNetworkId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
