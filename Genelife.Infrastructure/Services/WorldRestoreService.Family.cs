using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Genelife.Components.Family;
using Genelife.Components.Gen;

namespace Genelife.Api.Services;

/// <summary>
/// The estate/family half of the load (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): pregnancies, trusts,
/// state-care placements, family invitations, the estate queue and the player profiles, each built from its documents
/// alone. The snapshot supplies nothing here except the set of ids it thinks exist — an entity the blob lists and the
/// projection has no document for is a <b>refusal</b>, the contract P1d–P1g established.
///
/// <para>
/// <b>The family, per component and per fact:</b> a pregnancy's identity, parents, dates and health at conception come
/// from <c>pregnancy_started</c> and its risk, care money, months and complications from
/// <c>pregnancy_progressed</c>'s after-values, with the three resolutions stated by <c>pregnancy_lost</c> /
/// <c>pregnancy_cancelled</c> / <c>birth_recorded</c>; a trust's identity, beneficiary, guardian, release age and source
/// estate from <c>trust_opened</c>, its guardian's replacement from <c>trust_guardian_reassigned</c>, and its
/// <b>balance from the ledger legs it is a party to</b> (see <see cref="TrustDocument"/>); a state-care placement's
/// since-tick and monthly cost from <c>state_care_opened</c>; an invitation's parties, kind, lifetime and status from
/// <c>player_invited</c> / <c>player_invitation_responded</c>; the estate queue's entry from
/// <c>estate_settlement_requested</c>; and the player profiles from the players' own documents.
/// </para>
///
/// <para>
/// <b>Two things this load derives rather than reads, and both are stated:</b> a pregnancy's <c>ReadyToBirth</c> status
/// is the comparison <c>PregnancyStatus is Active &amp;&amp; tick &gt;= DueTick</c> that <c>PregnancySystem</c> sets it with
/// and <c>BirthSystem</c> births it on, and a player profile's <c>LastGenosTraits</c> is the dead genos's own trait
/// payload, read off that genos's <see cref="GenosDocument"/> rather than stored a second time.
/// </para>
/// <para>
/// <b>One thing this load does not carry at all:</b> the mortality log. It is world-scoped <i>history</i>, not entity
/// state and not a per-entity document — every field of a record is restated by <c>genos_died</c>, so it could be a fold
/// of the death facts, but it is read at load today (it feeds the population metrics' ages at death and cause counts and
/// <c>/api/simulation/lifecycle</c>), so it stays in the snapshot's non-entity half and is named as a P2 debt rather
/// than silently dropped.
/// </para>
/// </summary>
public sealed partial class WorldRestoreService
{
    /// <summary>
    /// Builds the pregnancies from <see cref="PregnancyDocument"/> alone. An <b>unresolved</b> pregnancy naming a parent
    /// the world cannot build is a refusal: the reproduction invariants run on every tick and a live pregnancy with a
    /// parent that is not there is exactly the state they exist to prevent. A <b>resolved</b> one — completed, lost or
    /// cancelled — is history whose parent may legitimately be gone, so it is counted and dropped, which is what the
    /// restore did before P1n (with a raw exception on the live case, now the coverage guard's).
    /// </summary>
    private static (List<PersistedPregnancy> Pregnancies, int DroppedResolved) BuildPregnancies(
        PersistedWorldState snapshot,
        IReadOnlyList<PregnancyDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var pregnancies = new List<PersistedPregnancy>(documents.Count);
        var seen = new HashSet<long>(documents.Count);
        var dropped = 0;

        foreach (var document in documents.OrderBy(document => document.PregnancyNetworkId))
        {
            var entity = $"#{document.PregnancyNetworkId}";

            if (document.PregnancyNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "pregnancy", entity, "NetworkId", "its projection document carries no network id");
            }

            seen.Add(document.PregnancyNetworkId);

            if (!Enum.TryParse<PregnancyStatus>(document.Status, out var status))
            {
                throw new WorldLoadCoverageException(
                    "pregnancy", entity, "Pregnancy.Status",
                    $"its status '{document.Status}' is not a PregnancyStatus, and every resolution states one");
            }

            if (!Enum.TryParse<PregnancySource>(document.Source, out var source))
            {
                throw new WorldLoadCoverageException(
                    "pregnancy", entity, "Pregnancy.Source",
                    $"its source '{document.Source}' is not a PregnancySource, and pregnancy_started always states one");
            }

            var unresolved = status is PregnancyStatus.Active or PregnancyStatus.ReadyToBirth;
            var hasCarrying = genoses.ContainsKey(document.CarryingParentNetworkId);
            var hasOther = genoses.ContainsKey(document.OtherParentNetworkId);

            if (unresolved && (!hasCarrying || !hasOther))
            {
                throw new WorldLoadCoverageException(
                    "pregnancy",
                    entity,
                    "Pregnancy.CarryingParent / Pregnancy.OtherParent",
                    $"it is unresolved and names parents #{document.CarryingParentNetworkId} and " +
                    $"#{document.OtherParentNetworkId}, and the projection has no GenosDocument for " +
                    $"{(hasCarrying ? "the other one" : hasOther ? "the carrying one" : "either of them")} — a live " +
                    "pregnancy cannot outlive a parent, so the entities its two references need cannot be built");
            }

            if (!unresolved && (!hasCarrying || !hasOther))
            {
                dropped++;
                continue;
            }

            pregnancies.Add(new PersistedPregnancy
            {
                NetworkId = (ulong)document.PregnancyNetworkId,
                CarryingParentNetworkId = (ulong)document.CarryingParentNetworkId,
                OtherParentNetworkId = (ulong)document.OtherParentNetworkId,
                ConceivedTick = document.ConceivedTick,
                DueTick = document.DueTick,
                RiskBasisPoints = document.RiskBasisPoints,
                HealthAtConception = document.HealthAtConception,
                // derived on purpose: the comparison PregnancySystem sets ReadyToBirth with and BirthSystem births on
                Status = status == PregnancyStatus.Active && snapshot.Tick >= document.DueTick
                    ? nameof(PregnancyStatus.ReadyToBirth)
                    : document.Status,
                Source = document.Source,
                LastProgressTick = document.LastProgressTick,
                ChildrenExpected = 1,
                Complications = document.Complications,
                CarePaidCents = document.CarePaidCents,
                CareArrearsCents = document.CareArrearsCents,
                CareMonths = document.CareMonths,
                MissedCareMonths = document.MissedCareMonths,
                ResolvedTick = document.ResolvedTick
            });
        }

        foreach (var record in snapshot.Pregnancies)
        {
            if (seen.Contains((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "pregnancy",
                $"#{record.NetworkId}",
                "every component",
                "the world snapshot lists this pregnancy and the projection has no PregnancyDocument for it. Since " +
                "P1n a pregnancy is loaded from its document alone — the snapshot is written but not read — so one " +
                "with no document cannot be built at all");
        }

        if (dropped > 0)
        {
            notes.Add($"pregnancies: {dropped} resolved pregnancy/pregnancies dropped (a parent was destroyed after " +
                      "the pregnancy was resolved — history the reproduction invariants no longer read)");
        }

        return (pregnancies, dropped);
    }

    /// <summary>
    /// Builds the trusts from <see cref="TrustDocument"/> alone. Both references are refused when missing: a trust
    /// without its beneficiary has nobody to release to, and one without a guardian it names has a pointer into
    /// nothing (a trust with <b>no</b> guardian is a value, 0, not a missing one).
    /// </summary>
    private static List<PersistedTrust> BuildTrusts(
        PersistedWorldState snapshot,
        IReadOnlyList<TrustDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var trusts = new List<PersistedTrust>(documents.Count);
        var seen = new HashSet<long>(documents.Count);

        foreach (var document in documents.OrderBy(document => document.TrustNetworkId))
        {
            var entity = $"#{document.TrustNetworkId}";

            if (document.TrustNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "trust", entity, "NetworkId", "its projection document carries no network id");
            }

            seen.Add(document.TrustNetworkId);

            if (!genoses.ContainsKey(document.BeneficiaryNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "trust", entity, "TrustAccount.Beneficiary",
                    $"it names beneficiary #{document.BeneficiaryNetworkId} and the projection has no GenosDocument " +
                    "for them, so the entity the trust is held for cannot be built");
            }

            if (document.GuardianNetworkId != 0 && !genoses.ContainsKey(document.GuardianNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "trust", entity, "TrustAccount.Guardian",
                    $"it names guardian #{document.GuardianNetworkId} and the projection has no GenosDocument for " +
                    "them, so the guardian the trust points at cannot be built (trust_guardian_reassigned states the " +
                    "pointer, so a dead guardian is a fold this load did not see)");
            }

            trusts.Add(new PersistedTrust
            {
                NetworkId = (ulong)document.TrustNetworkId,
                BeneficiaryNetworkId = (ulong)document.BeneficiaryNetworkId,
                GuardianNetworkId = (ulong)document.GuardianNetworkId,
                // the fold of the ledger legs the trust is a party to — TrustService is its only writer and it writes
                // a leg for every movement, so this is not a carried balance
                BalanceCents = document.BalanceCents,
                CreatedTick = document.CreatedTick,
                ReleaseAgeTicks = document.ReleaseAgeTicks,
                SourceGenosNetworkId = (ulong)document.SourceGenosNetworkId
            });
        }

        foreach (var record in snapshot.Trusts)
        {
            if (seen.Contains((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "trust",
                $"#{record.NetworkId}",
                "every component",
                "the world snapshot lists this trust and the projection has no TrustDocument for it. Since P1n a " +
                "trust is loaded from its document alone — the snapshot is written but not read — so one with no " +
                "document cannot be built at all");
        }

        if (trusts.Count > 0)
            notes.Add($"trusts: {trusts.Count} built from TrustDocument; each balance is the fold of its ledger legs");

        return trusts;
    }

    /// <summary>
    /// Builds the state-care placements from <see cref="StateCareDocument"/> alone. A placement whose child cannot be
    /// built is a refusal: the component is the <i>child's</i>, so a placement with no child has no entity to be a
    /// component of.
    /// </summary>
    private static List<PersistedStateCare> BuildStateCare(
        PersistedWorldState snapshot,
        IReadOnlyList<StateCareDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var placements = new List<PersistedStateCare>(documents.Count);
        var seen = new HashSet<long>(documents.Count);

        foreach (var document in documents.OrderBy(document => document.ChildNetworkId))
        {
            if (document.ChildNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "state care", "#0", "NetworkId", "its projection document carries no child network id");
            }

            seen.Add(document.ChildNetworkId);

            if (!genoses.ContainsKey(document.ChildNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "state care",
                    DescribeGenos(document.ChildNetworkId, string.Empty),
                    "StateCare",
                    "it names a child with no GenosDocument, so the entity the placement is a component of cannot be " +
                    "built — a state-care placement is the child's, not an entity of its own");
            }

            placements.Add(new PersistedStateCare
            {
                ChildNetworkId = (ulong)document.ChildNetworkId,
                SinceTick = document.SinceTick,
                MonthlyCostCents = document.MonthlyCostCents
            });
        }

        foreach (var record in snapshot.StateCare)
        {
            if (seen.Contains((long)record.ChildNetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "state care",
                DescribeGenos((long)record.ChildNetworkId, string.Empty),
                "StateCare",
                "the world snapshot lists this placement and the projection has no StateCareDocument for the child. " +
                "Since P1n a placement is loaded from its document alone — the snapshot is written but not read — so " +
                "one with no document cannot be built at all");
        }

        return placements;
    }

    /// <summary>
    /// Builds the family invitations from <see cref="FamilyInvitationDocument"/> alone. An invitation whose party the
    /// world cannot build is <b>not</b> a refusal: invitations are never destroyed, so a genos that died leaves its
    /// invitations behind, and the family itself assumes the party is there (a reader looks an invitation up by its
    /// target entity, and a destroyed entity matches nothing). They are counted instead of refusing — stated, not
    /// silent.
    /// </summary>
    private static (List<PersistedFamilyInvitation> Invitations, int Dropped) BuildFamilyInvitations(
        PersistedWorldState snapshot,
        IReadOnlyList<FamilyInvitationDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var invitations = new List<PersistedFamilyInvitation>(documents.Count);
        var seen = new HashSet<long>(documents.Count);
        var dropped = 0;

        foreach (var document in documents.OrderBy(document => document.CreatedTick))
        {
            if (document.Id == Guid.Empty)
            {
                throw new WorldLoadCoverageException(
                    "family invitation", "(a document with no id)", "FamilyInvitation.Id",
                    "an invitation document carries no invitation id, so no client answer could name it");
            }

            var described = $"#{document.InvitationNetworkId} ({document.Id})";

            if (document.InvitationNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "family invitation", described, "NetworkId",
                    "its projection document carries no invitation network id, so the restored entity could not keep " +
                    "the identity the client was given");
            }

            if (string.IsNullOrWhiteSpace(document.Kind) || string.IsNullOrWhiteSpace(document.Status))
            {
                throw new WorldLoadCoverageException(
                    "family invitation", described, "FamilyInvitation.Kind / Status",
                    "its projection document carries no kind or no status, and player_invited states both");
            }

            seen.Add(document.InvitationNetworkId);

            if (!genoses.ContainsKey(document.FromGenosNetworkId) || !genoses.ContainsKey(document.ToGenosNetworkId))
            {
                dropped++;
                continue;
            }

            invitations.Add(new PersistedFamilyInvitation
            {
                NetworkId = (ulong)document.InvitationNetworkId,
                Id = document.Id,
                FromGenosNetworkId = (ulong)document.FromGenosNetworkId,
                ToGenosNetworkId = (ulong)document.ToGenosNetworkId,
                Kind = document.Kind,
                // Pending / Accepted / Declined — what a fact states. Expiry is the tick > ExpiresTick comparison the
                // family makes at read and is not a status, so nothing is derived into it here.
                Status = document.Status,
                CreatedTick = document.CreatedTick,
                ExpiresTick = document.ExpiresTick
            });
        }

        foreach (var record in snapshot.FamilyInvitations)
        {
            if (seen.Contains((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "family invitation",
                $"#{record.NetworkId} ({record.Id})",
                "every component",
                "the world snapshot lists this invitation and the projection has no FamilyInvitationDocument for it. " +
                "Since P1n an invitation is loaded from its document alone — the snapshot is written but not read — so " +
                "one with no document cannot be built at all");
        }

        if (dropped > 0)
        {
            notes.Add($"family invitations: {dropped} not restored (a party is no longer in the world — invitations are " +
                      "never destroyed, and the family reads them by the entity they target)");
        }

        return (invitations, dropped);
    }

    /// <summary>
    /// Builds the estate queue from the <see cref="EstateDocument"/>s whose <c>SettlementPending</c> flag is set. The
    /// queue is not transient: <c>DeathProcessingSystem</c> fills it and <c>EstateSettlementSystem</c> settles it on a
    /// <b>monthly</b> cadence, so a death's estate can be waiting when a save is taken.
    ///
    /// <para>
    /// An estate whose deceased genos has no <see cref="GenosDocument"/> is a <b>refusal</b>: the settlement is about
    /// that genos, it reads and clears their wallet and savings, and a document for a dead genos is written by the
    /// projection and only ever deleted by <c>genos_deleted</c> — so a missing one is a projection that did not run,
    /// not history. A request whose genos document exists but whose entity the restore cannot resurrect is left to
    /// <c>RestoreLifecycle</c>, which skips it exactly as it did before P1n.
    /// </para>
    /// </summary>
    private static List<PersistedEstateRequest> BuildEstateQueue(
        PersistedWorldState snapshot,
        IReadOnlyList<EstateDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var requests = new List<PersistedEstateRequest>();
        var seen = new HashSet<long>();

        foreach (var document in documents.Where(document => document.SettlementPending)
                     .OrderBy(document => document.DeceasedNetworkId))
        {
            var entity = DescribeGenos(document.DeceasedNetworkId, document.DeceasedName);

            if (document.DeceasedNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "estate", entity, "NetworkId", "its projection document carries no deceased network id");
            }

            if (!genoses.ContainsKey(document.DeceasedNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "estate", entity, "EstateRequest.Genos",
                    $"the settlement is queued for genos #{document.DeceasedNetworkId} and the projection has no " +
                    "GenosDocument for it, so the estate's owner cannot be built — estate_settlement_requested names " +
                    "a genos the world does not have");
            }

            seen.Add(document.DeceasedNetworkId);

            requests.Add(new PersistedEstateRequest
            {
                GenosNetworkId = (ulong)document.DeceasedNetworkId,
                HouseholdNetworkId = (ulong)document.HouseholdNetworkId,
                UnitNetworkId = (ulong)document.UnitNetworkId,
                OwnedUnitNetworkId = (ulong)document.OwnedUnitNetworkId,
                Tick = document.RequestTick,
                Name = document.DeceasedName,
                Age = document.DeceasedAge,
                Cause = document.Cause,
                Heirs = document.HeirNetworkIds.Select(heir => (ulong)heir).ToList(),
                // the fact states cents, the component (and EstateSettlementSystem's arrears maths) is in units
                HouseholdRentArrears = new Genelife.Values.Money(document.HouseholdRentArrearsCents).Units,
                HouseholdUtilityArrears = new Genelife.Values.Money(document.HouseholdUtilityArrearsCents).Units
            });
        }

        foreach (var record in snapshot.EstateQueue)
        {
            if (seen.Contains((long)record.GenosNetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "estate",
                DescribeGenos((long)record.GenosNetworkId, record.Name),
                "every component",
                "the world snapshot lists this settlement and the projection has no EstateDocument with a pending " +
                "request for it. Since P1n the queue is loaded from the documents alone — the snapshot is written but " +
                "not read — so a settlement with no document cannot be replayed at all");
        }

        if (requests.Count > 0)
            notes.Add($"estates: {requests.Count} settlement(s) queued from EstateDocument (the estate queue waits a " +
                      "month, so a save can catch it waiting)");

        return requests;
    }

    /// <summary>
    /// Builds the player profiles from the players' own <see cref="PlayerDocument"/>s (P1n): <c>PersistedPlayerProfile</c>
    /// was a second row per player keyed by the player id, which is the document's identity, so it folds there.
    ///
    /// <para>
    /// <b><c>LastGenosTraits</c> is derived</b> from the last life's <see cref="GenosDocument"/>: it is the same trait
    /// payload the genos itself carries, so a second stored copy would be two answers to one question. A document
    /// whose genos predates P1c (<c>TraitsMigrated = false</c>) has no trait payload to copy and the profile's copy is
    /// left null — the continuation paths fall back to the dead genos's own <c>Traits</c> entity, which the restore
    /// derives from the world seed exactly as it always did.
    /// </para>
    /// </summary>
    private static List<PersistedPlayerProfile> BuildPlayerProfiles(
        PersistedWorldState snapshot,
        IReadOnlyList<PlayerDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes,
        out int derivedTraits)
    {
        derivedTraits = 0;

        var profiles = new List<PersistedPlayerProfile>(documents.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var document in documents.OrderBy(document => document.Id, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(document.Id))
            {
                throw new WorldLoadCoverageException(
                    "player profile", "(a document with no id)", "PlayerId",
                    "a PlayerDocument carries no player id, so the profile it holds cannot be named");
            }

            seen.Add(document.Id);

            Genelife.Components.Gen.Traits? lastTraits = null;
            if (document.LastGenosDeathTick != 0 &&
                genoses.TryGetValue((long)document.GenosNetworkId, out var last) &&
                last.TraitsMigrated)
            {
                lastTraits = new Genelife.Components.Gen.Traits
                {
                    EyeColor = (EyeColor)last.EyeColorTrait,
                    HairColor = (HairColor)last.HairColorTrait,
                    Handedness = (Handedness)last.Handedness,
                    Morphotype = (Morphotype)last.Morphotype,
                    Aptitude = (Aptitude)last.Aptitude,
                    HeightPotential = (HeightPotential)last.HeightPotential,
                    Sex = (Sex)last.Sex,
                    Temperament = (Temperament)last.Temperament,
                    SkinTone = (SkinTone)last.SkinToneTrait,
                    FaceShape = (FaceShape)last.FaceShapeTrait
                };
                derivedTraits++;
            }

            profiles.Add(new PersistedPlayerProfile
            {
                PlayerId = document.Id,
                // PlayerProfile.LastGenosNetworkId — the player's current-or-last life, which is the column the world
                // save wrote here and the one RestorePlayers binds the profile and PlayerControlled to.
                GenosNetworkId = document.GenosNetworkId,
                ContinuationPolicy = document.ContinuationPolicy,
                AwaitingContinuation = document.AwaitingContinuation,
                Observer = document.Observer,
                CreatedTick = document.CreatedTick,
                LastActionTick = document.LastActionTick,
                LastSequence = document.LastSequence,
                LastGenosName = document.LastGenosName,
                LastGenosAge = document.LastGenosAge,
                LastGenosTraits = lastTraits,
                LastGenosHouseholdNetworkId = document.LastGenosHouseholdNetworkId,
                LastGenosDeathTick = document.LastGenosDeathTick,
                PendingRespawnGenosNetworkId = document.PendingRespawnGenosNetworkId
            });
        }

        foreach (var record in snapshot.PlayerProfiles)
        {
            if (seen.Contains(record.PlayerId))
                continue;

            throw new WorldLoadCoverageException(
                "player profile",
                $"'{record.PlayerId}'",
                "every component",
                "the world snapshot lists this player and the projection has no PlayerDocument for them. Since P1n " +
                "the player's profile is a column set on that document — the snapshot is written but not read — so a " +
                "player with no document cannot be registered");
        }

        return profiles;
    }
}
