using System.Globalization;
using System.Text.Json;
using Arch.Core;
using Genelife.Api.Commands;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Consumption;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Values;
using Genelife.Application.Systems;

namespace Genelife.Api.Services;

/// <summary>
/// The action rule source: <see cref="Evaluate"/> is the ONE precondition evaluation, called by the
/// catalogue read model and by <see cref="PlayerActionService.Apply"/> alike (GDD chapter 08
/// §8.5(1); chapter 07 §7.6 AC-4a). Everything after it mutates the world with the facts the
/// evaluation resolved, so a verb the catalogue offers cannot be refused by a second, parallel list.
/// </summary>
public sealed partial class PlayerActionService
{
    /// <summary>
    /// Pure precondition evaluation for one kind. Reads the world, mutates nothing and consumes no
    /// randomness: stochastic outcomes (conception roll, NPC consent) belong to the apply phase, not
    /// to availability. Costs and durations come from domain options and the pathfinder.
    /// </summary>
    public ActionEvaluation Evaluate(Entity genos, PlayerActionKind kind, JsonElement payload, long tick)
    {
        if (world is null || !world.IsAlive(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.GenosNotFound, "Your genos is not available.");
        if (world.Has<Dead>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.GenosNotFound, "Your genos is dead.");

        return kind switch
        {
            PlayerActionKind.ApplyForJob => EvaluateApplyForJob(genos, payload, tick),
            PlayerActionKind.AcceptJobOffer => EvaluateAcceptJobOffer(genos, payload, tick),
            PlayerActionKind.QuitJob => EvaluateQuitJob(genos, payload),
            PlayerActionKind.RequestHousing => EvaluateRequestHousing(genos, payload, tick),
            PlayerActionKind.AcceptLease => EvaluateAcceptLease(genos, payload, tick),
            PlayerActionKind.MoveOut => EvaluateMoveOut(genos, payload),
            PlayerActionKind.PayArrears => EvaluatePayArrears(genos, payload),
            PlayerActionKind.BuyItem => EvaluateBuyItem(genos, payload),
            PlayerActionKind.ConsumeItem => EvaluateConsumeItem(genos, payload),
            PlayerActionKind.InvitePartner => EvaluateInvitePartner(genos, payload, tick),
            PlayerActionKind.InviteCohabit => EvaluateInviteCohabit(genos, payload, tick),
            PlayerActionKind.EndPartnership => EvaluateEndPartnership(genos, payload),
            PlayerActionKind.PerformVenueActivity => EvaluatePerformVenueActivity(genos, payload, tick),
            PlayerActionKind.RespondToInvitation => EvaluateRespondToInvitation(genos, payload, tick),
            PlayerActionKind.TryForChild => EvaluateTryForChild(genos, payload, tick),
            PlayerActionKind.NameChild => EvaluateNameChild(genos, payload),
            PlayerActionKind.ChooseContinuation => EvaluateChooseContinuation(payload),
            PlayerActionKind.GoHome => EvaluateGoHome(genos),
            PlayerActionKind.GoToWork => EvaluateGoToWork(genos),
            PlayerActionKind.WalkToBuilding => EvaluateWalkToBuilding(genos, payload),
            PlayerActionKind.EnterBuilding => EvaluateEnterBuilding(genos, payload),
            PlayerActionKind.TalkToGenos => EvaluateTalkToGenos(genos, payload),
            PlayerActionKind.Sleep => EvaluateSleep(genos, payload, tick),
            PlayerActionKind.Shower => EvaluateShower(genos, payload),
            PlayerActionKind.UseToilet => EvaluateUseToilet(genos, payload),
            _ => ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Unknown player action.")
        };
    }

    /// <summary>
    /// The catalogue read model for one player in one context. Every entry is the
    /// <see cref="Evaluate"/> result for that kind — same allowed flag, same refusalCode, same cost
    /// and duration — so the dial can never disagree with the tick. Costs/durations are domain
    /// facts; the client derives nothing.
    /// </summary>
    public ActionCatalogue BuildCatalogue(string playerId, ActionCatalogueRequest request, long tick)
    {
        var asOf = request.AsOfTick ?? tick;
        var genos = Entity.Null;
        ActionEvaluation ownerRefusal = default;
        var owned = false;

        if (world is null || !players.TryGet(playerId, out var profile) || profile.ControlledGenos == Entity.Null)
        {
            ownerRefusal = ActionEvaluation.Refuse(PlayerRefusal.WorldNotReady, "The world is not ready yet.");
        }
        else if (!world.IsAlive(profile.ControlledGenos))
        {
            ownerRefusal = ActionEvaluation.Refuse(PlayerRefusal.GenosNotFound, "Your genos is not available.");
        }
        else if (request.GenosNetworkId != 0 && NetworkIdOf(profile.ControlledGenos) != request.GenosNetworkId)
        {
            ownerRefusal = ActionEvaluation.Refuse(PlayerRefusal.NotOwner, "You do not control that genos.");
        }
        else
        {
            genos = profile.ControlledGenos;
            owned = true;
        }

        var targetSource = request.Targets ?? (owned ? DefaultCatalogueTargets(genos, asOf) : null);
        var targets = new Dictionary<PlayerActionKind, JsonElement>();
        if (targetSource is not null)
        {
            foreach (var target in targetSource)
                targets[target.Kind] = target.Payload;
        }

        var entries = new List<ActionCatalogueEntry>();
        foreach (var kind in Enum.GetValues<PlayerActionKind>().OrderBy(value => (byte)value))
        {
            var payload = targets.TryGetValue(kind, out var target) ? target : ActionCataloguePayloads.Empty(kind);
            var evaluation = owned ? Evaluate(genos, kind, payload, asOf) : ownerRefusal;

            // GLF-74: the dial cannot derive a body for BuyItem/ConsumeItem on its own, and guessing one
            // is the same lie as an inert tag — so the server publishes the body it just evaluated. Only
            // when the verb is available: the catalogue never hands the dial an argument it would refuse.
            entries.Add(new ActionCatalogueEntry(
                kind,
                evaluation.Allowed,
                evaluation.RefusalCode,
                evaluation.CostCents,
                evaluation.DurationTicks,
                evaluation.TargetHint,
                asOf,
                evaluation.Allowed ? payload : null,
                owned ? NeedAffinity(kind, genos) : null));
        }

        return new ActionCatalogue(
            playerId,
            request.GenosNetworkId != 0 ? request.GenosNetworkId : NetworkIdOf(genos),
            ActionCatalogueVocabulary.ShapeVersion,
            ActionCatalogueVocabulary.RefusalEnumVersion,
            asOf,
            entries);
    }

    /// <summary>
    /// The need a catalogue row serves, and how urgent it is (GLF-75) — from the SAME mapping the AI uses:
    /// <c>DecisionSystem.SelectNeed</c> serves hunger with Eating, energy with Sleeping, hygiene with
    /// Showering and bladder with UsingToilet. The four verbs that top those needs up are the four with an
    /// affinity; every other row has none (a purchase, a job change or a walk is not a need).
    ///
    /// <para><b>Direction.</b> Needs are <b>100 = satisfied, 0 = empty</b>, and urgency is the fraction of
    /// <c>DecisionSystem.CriticalThreshold</c> already consumed: <b>0</b> at or above the threshold, <b>1</b>
    /// at empty. That is the scale a dial can sort descending without knowing the need values.</para>
    /// </summary>
    private CatalogueNeedAffinity? NeedAffinity(PlayerActionKind kind, Entity genos)
    {
        var need = kind switch
        {
            PlayerActionKind.ConsumeItem => "hunger",
            PlayerActionKind.Sleep => "energy",
            PlayerActionKind.Shower => "hygiene",
            PlayerActionKind.UseToilet => "bladder",
            _ => null
        };
        if (need is null || !world.Has<Needs>(genos))
            return null;

        var value = kind switch
        {
            PlayerActionKind.ConsumeItem => world.Get<Needs>(genos).Hunger,
            PlayerActionKind.Sleep => world.Get<Needs>(genos).Energy,
            PlayerActionKind.Shower => world.Get<Needs>(genos).Hygiene,
            _ => world.Get<Needs>(genos).Bladder
        };
        var threshold = DecisionSystem.CriticalThreshold;
        var urgency = Math.Clamp((threshold - value) / threshold, 0f, 1f);
        return new CatalogueNeedAffinity(need, urgency);
    }

    // ---------------------------------------------------------------- evaluations

    private ActionEvaluation EvaluateApplyForJob(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.ApplyForJob>(payload, out var request, out var error))
            return RefuseMalformed(error);

        if (!TryEntity(request!.OfficeNetworkId, out var office) || !world.Has<Office>(office))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That office is not available.");
        if (!Near(genos, office))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "Walk to the office entrance first.");
        if (world.Has<Employee>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.AlreadyEmployed, "You already have a job.");

        Entity postingEntity;
        if (request.PostingNetworkId != 0)
        {
            if (!TryEntity(request.PostingNetworkId, out postingEntity) ||
                !world.Has<JobPosting>(postingEntity))
                return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That posting no longer exists.");
        }
        else if (!TryFirstOpenPosting(office, out postingEntity))
        {
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "There are no open postings at this office.");
        }

        var posting = world.Get<JobPosting>(postingEntity);
        if (posting.Office != office || posting.IsClosed || posting.OpenSeats <= 0)
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That posting is not open.");
        if (world.Has<Lifecycle>(genos) && world.Get<Lifecycle>(genos).Stage != LifeStage.Work)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Only working-age genoses can apply.");
        if (!MeetsRequirements(genos, posting))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "You do not meet the posting requirements.");
        if (!CompanyHiringAllowed(posting.Company, out var hiringError))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, hiringError);

        return ActionEvaluation.Allow(
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("office", NetworkIdOf(office)),
            plan: new JobApplicationPlan(office, postingEntity, posting, tick + offerLifetime));
    }

    private ActionEvaluation EvaluateAcceptJobOffer(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.AcceptJobOffer>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!world.Has<PlayerJobOffer>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.OfferNotFound, "There is no job offer to accept.");

        var offer = world.Get<PlayerJobOffer>(genos);
        if (request!.OfferId != Guid.Empty && request.OfferId != offer.OfferId)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferNotFound, "That job offer is not yours.");
        if (tick > offer.ExpiresTick)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferExpired, "The job offer has expired.");

        if (!world.IsAlive(offer.Posting) || !world.Has<JobPosting>(offer.Posting))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "The posting is no longer available.");
        var posting = world.Get<JobPosting>(offer.Posting);
        if (posting.IsClosed || posting.OpenSeats <= 0 || !HasOpenSeat(offer.Posting))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "The posting is no longer available.");
        if (!CompanyHiringAllowed(posting.Company, out var hiringError))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, hiringError);

        return ActionEvaluation.Allow(
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("posting", NetworkIdOf(offer.Posting)),
            plan: new JobOfferPlan(offer));
    }

    private ActionEvaluation EvaluateQuitJob(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.QuitJob>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!world.Has<Employee>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.NotEmployed, "You do not have a job.");

        var reason = string.IsNullOrWhiteSpace(request!.Reason) ? "player.quit" : request.Reason!.Trim();
        return ActionEvaluation.Allow(plan: new QuitJobPlan(reason));
    }

    private ActionEvaluation EvaluateRequestHousing(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.RequestHousing>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (LifeSystemHelpers.HouseholdOf(world, economy, genos) is { } existing &&
            existing != Entity.Null &&
            economy.Housing.UnitOf(existing) != Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You already have a home. Move out first.");

        if (!TryResolveVacantUnit(request!.UnitNetworkId, request.PropertyNetworkId, out var unit))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That unit is not available.");

        var data = world.Get<HousingUnit>(unit);
        var property = data.Property;
        if (!Near(genos, property))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "Walk to the property entrance first.");
        if (data.Condition < HousingCostPolicy.UninhabitableThreshold)
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That unit is uninhabitable.");

        var rent = allocator.MarketRent(unit);
        var wallet = world.Has<Wallet>(genos) ? world.Get<Wallet>(genos).Balance : Money.Zero;
        if (wallet < rent)
            return ActionEvaluation.Refuse(PlayerRefusal.InsufficientFunds, "You need at least one month's rent.");

        return ActionEvaluation.Allow(
            costCents: rent.Cents,
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("unit", NetworkIdOf(unit)),
            plan: new HousingOfferPlan(unit, property, rent, tick + offerLifetime));
    }

    private ActionEvaluation EvaluateAcceptLease(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.AcceptLease>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!world.Has<PlayerLeaseOffer>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.OfferNotFound, "There is no lease offer to accept.");

        var offer = world.Get<PlayerLeaseOffer>(genos);
        if (request!.OfferId != Guid.Empty && request.OfferId != offer.OfferId)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferNotFound, "That lease offer is not yours.");
        if (tick > offer.ExpiresTick)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferExpired, "The lease offer has expired.");

        if (!world.IsAlive(offer.Unit) || !world.Has<HousingUnit>(offer.Unit) ||
            !world.Get<HousingUnit>(offer.Unit).IsVacant)
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That unit is no longer available.");

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household != Entity.Null && economy.Housing.UnitOf(household) != Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Your household already has a home.");
        if (household != Entity.Null && economy.Housing.MemberCount(household) > 1)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Leave your shared household before renting.");

        return ActionEvaluation.Allow(
            costCents: offer.MonthlyRent.Cents,
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("unit", NetworkIdOf(offer.Unit)),
            plan: new LeaseOfferPlan(offer));
    }

    private ActionEvaluation EvaluateMoveOut(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.MoveOut>(payload, out var request, out var error))
            return RefuseMalformed(error);

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home to leave.");

        var current = economy.Housing.UnitOf(household);
        var destination = Entity.Null;
        var sheltered = false;

        if (request!.DestinationUnitNetworkId != 0)
        {
            if (!TryEntity(request.DestinationUnitNetworkId, out destination) ||
                !world.Has<HousingUnit>(destination) ||
                !world.Get<HousingUnit>(destination).IsVacant)
                return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That destination unit is not available.");
            if (!Near(genos, world.Get<HousingUnit>(destination).Property))
                return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "Walk to the destination first.");
        }
        else if (!allocator.TryFindBest(household, out destination, out sheltered, excludeUnit: current))
        {
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "There is no available destination.");
        }

        if (destination == Entity.Null || destination == current)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Choose a different destination.");

        var travel = request.DestinationUnitNetworkId != 0
            ? TravelDuration(genos, world.Get<HousingUnit>(destination).Property)
            : 0;
        return ActionEvaluation.Allow(
            durationTicks: travel,
            targetHint: Hint("unit", NetworkIdOf(destination)),
            plan: new MoveOutPlan(household, destination, sheltered));
    }

    private ActionEvaluation EvaluatePayArrears(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.PayArrears>(payload, out var request, out var error))
            return RefuseMalformed(error);

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home.");

        var data = world.Get<Household>(household);
        var total = data.RentArrears + data.UtilityArrears;
        if (!total.IsPositive)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "There are no arrears to pay.");

        var requested = request!.AmountCents > 0
            ? new Money(request.AmountCents)
            : total;
        if (request.RentOnly)
            requested = requested.Min(data.RentArrears);
        var amount = requested.Min(total);
        if (!amount.IsPositive)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "There are no rent arrears to pay.");
        if (!CanAfford(genos, amount))
            return ActionEvaluation.Refuse(PlayerRefusal.InsufficientFunds, "You cannot afford that payment.");

        var rentPaid = amount.Min(data.RentArrears);
        var utilityPaid = (amount - rentPaid).Min(data.UtilityArrears);
        return ActionEvaluation.Allow(
            costCents: amount.Cents,
            targetHint: Hint("household", NetworkIdOf(household)),
            plan: new ArrearsPlan(household, amount, rentPaid, utilityPaid));
    }

    private ActionEvaluation EvaluateBuyItem(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.BuyItem>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (request!.Quantity <= 0)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Quantity must be positive.");

        if (!TryResolveStore(request.StoreNetworkId, genos, out var store, out var seller))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "There is no store in reach.");
        if (!Near(genos, store))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "Walk to the store entrance first.");

        if (PlayerCatalog.TryGet(request.CatalogItemId, out var item))
        {
            if (request.Quantity > item.MaxQuantity)
                return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, $"Quantity must be between 1 and {item.MaxQuantity}.");

            var total = item.Price * request.Quantity;
            if (!world.Has<Wallet>(genos) || world.Get<Wallet>(genos).Balance < total)
                return ActionEvaluation.Refuse(PlayerRefusal.InsufficientFunds, "You cannot afford that purchase.");

            return ActionEvaluation.Allow(
                costCents: total.Cents,
                durationTicks: TravelDuration(genos, store),
                targetHint: Hint("store", NetworkIdOf(store)),
                plan: new BuyItemPlan(store, seller, item.Id, request.Quantity, total, Grocery: false));
        }

        if (!GroceryCatalog.TryGet(request.CatalogItemId, out var grocery))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That item is not sold here.");
        if (request.Quantity > 20)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Quantity must be between 1 and 20.");

        var index = GroceryCatalog.IndexOf(grocery.Id);
        if (!groceryStores.TryQuote(store, index, request.Quantity, out var groceryTotal))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfStock, "There is not enough stock of that item.");
        if (!CanAfford(genos, groceryTotal))
            return ActionEvaluation.Refuse(PlayerRefusal.InsufficientFunds, "You cannot afford that purchase.");

        return ActionEvaluation.Allow(
            costCents: groceryTotal.Cents,
            durationTicks: TravelDuration(genos, store),
            targetHint: Hint("store", NetworkIdOf(store)),
            plan: new BuyItemPlan(store, seller, grocery.Id, request.Quantity, groceryTotal, Grocery: true));
    }

    private ActionEvaluation EvaluateConsumeItem(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.ConsumeItem>(payload, out var request, out var error))
            return RefuseMalformed(error);

        if (PlayerCatalog.TryGet(request!.CatalogItemId, out var item))
        {
            if (request.Quantity <= 0)
                return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Quantity must be positive.");

            var pantryOwner = PantryOwner(genos);
            if (!world.Has<HouseholdPantry>(pantryOwner))
                return ActionEvaluation.Refuse(PlayerRefusal.PantryEmpty, "The pantry is empty.");

            var pantry = world.Get<HouseholdPantry>(pantryOwner);
            if (item.FoodUnits > 0 && pantry.FoodUnits < request.Quantity)
                return ActionEvaluation.Refuse(PlayerRefusal.PantryEmpty, "There is not enough food in the pantry.");
            if (item.HouseholdGoods > 0 && pantry.HouseholdGoods < request.Quantity)
                return ActionEvaluation.Refuse(PlayerRefusal.PantryEmpty, "There are not enough household goods in the pantry.");

            return ActionEvaluation.Allow(plan: new ConsumeItemPlan(item.Id, request.Quantity, Grocery: false));
        }

        // GLF-94: an id that is in neither catalogue is not a pantry fact — the old message ("That item is
        // not in the pantry.") sent the reader to the pantry when the body named something that does not
        // exist. Name the id, and say where the body should have come from.
        if (!GroceryCatalog.TryGet(request.CatalogItemId, out var grocery))
            return ActionEvaluation.Refuse(
                PlayerRefusal.NotAvailable,
                $"'{request.CatalogItemId}' is not an item in this world; send the catalogue's targetPayload for ConsumeItem verbatim.");
        if (request.Quantity <= 0)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Quantity must be positive.");

        var owner = PantryOwner(genos);
        if (!world.Has<HouseholdPantry>(owner))
            return ActionEvaluation.Refuse(PlayerRefusal.PantryEmpty, "The pantry is empty.");

        var groceryPantry = world.Get<HouseholdPantry>(owner);
        var required = grocery.PantryUnits * request.Quantity;
        if (grocery.Category != GroceryCategory.Household && groceryPantry.FoodUnits < required)
            return ActionEvaluation.Refuse(PlayerRefusal.PantryEmpty, "There is not enough food in the pantry.");

        return ActionEvaluation.Allow(plan: new ConsumeItemPlan(grocery.Id, request.Quantity, Grocery: true));
    }

    private ActionEvaluation EvaluateInvitePartner(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.InvitePartner>(payload, out var request, out var error))
            return RefuseMalformed(error);

        Entity target;
        if (!string.IsNullOrWhiteSpace(request!.TargetPlayerId))
        {
            if (!players.TryGet(request.TargetPlayerId, out var requestedProfile) ||
                requestedProfile.ControlledGenos == Entity.Null ||
                !world.IsAlive(requestedProfile.ControlledGenos))
                return ActionEvaluation.Refuse(PlayerRefusal.TargetNotFound, "That player is not available.");
            target = requestedProfile.ControlledGenos;
        }
        else if (!TryEntity(request.TargetGenosNetworkId, out target))
        {
            return ActionEvaluation.Refuse(PlayerRefusal.TargetNotFound, "That genos is not available.");
        }

        if (target == genos)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You cannot invite yourself.");
        if (world.Has<Dead>(target))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That genos is not available.");

        if (players.TryGetByGenos(target, out var targetProfile) &&
            !string.Equals(targetProfile.PlayerId, PlayerIdOf(genos), StringComparison.Ordinal))
        {
            var playerInvite = playerRelationships.EvaluateInvitePartner(PlayerIdOf(genos), targetProfile.PlayerId, tick);
            if (!playerInvite.Applied)
                return ActionEvaluation.RefuseRuntime(playerInvite.Code, playerInvite.Message ?? "Not eligible.");

            return ActionEvaluation.Allow(
                durationTicks: NoActionLengthTicks,
                targetHint: Hint("player", 0),
                plan: new InvitePartnerPlan(target, targetProfile.PlayerId, OtherPlayer: true));
        }

        var eligibility = EligibilityPolicy.Evaluate(
            world,
            relationships,
            genos,
            target,
            relationshipOptions,
            (first, second) => InConsentCooldown(second, first, tick));
        if (!eligibility.Eligible)
            return ActionEvaluation.RefuseRuntime(eligibility.Code, eligibility.Reason ?? "Not eligible.");

        if (HasPendingInvitation(genos, target))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "An invitation is already pending.");

        return ActionEvaluation.Allow(
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("genos", NetworkIdOf(target)),
            plan: new InvitePartnerPlan(target, null, OtherPlayer: false));
    }

    private ActionEvaluation EvaluateInviteCohabit(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.InviteCohabit>(payload, out var request, out var error))
            return RefuseMalformed(error);

        var targetPlayerId = request!.TargetPlayerId?.Trim();
        if (string.IsNullOrWhiteSpace(targetPlayerId))
            return ActionEvaluation.Refuse(PlayerRefusal.TargetRequired, "Choose a partner to cohabit with.");

        var playerId = PlayerIdOf(genos);
        if (string.Equals(targetPlayerId, playerId, StringComparison.Ordinal))
            return ActionEvaluation.Refuse(PlayerRefusal.SelfTarget, "You cannot invite yourself.");

        var evaluation = playerRelationships.EvaluateInviteCohabit(playerId, targetPlayerId, tick);
        if (!evaluation.Applied)
            return ActionEvaluation.RefuseRuntime(evaluation.Code, evaluation.Message ?? "Not available.");

        return ActionEvaluation.Allow(
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("player", 0),
            plan: new InviteCohabitPlan(targetPlayerId));
    }

    private ActionEvaluation EvaluateEndPartnership(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.EndPartnership>(payload, out var request, out var error))
            return RefuseMalformed(error);

        var partnerPlayerId = request!.PartnerPlayerId?.Trim();
        if (string.IsNullOrWhiteSpace(partnerPlayerId))
            return ActionEvaluation.Refuse(PlayerRefusal.TargetRequired, "Choose the partner to end the partnership with.");

        var evaluation = playerRelationships.EvaluateEndPartnership(PlayerIdOf(genos), partnerPlayerId);
        if (!evaluation.Applied)
            return ActionEvaluation.RefuseRuntime(evaluation.Code, evaluation.Message ?? "Not available.");

        return ActionEvaluation.Allow(plan: new EndPartnershipPlan(partnerPlayerId, request.SplitHousehold));
    }

    private ActionEvaluation EvaluatePerformVenueActivity(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.PerformVenueActivity>(payload, out var request, out var error))
            return RefuseMalformed(error);

        if (!Enum.TryParse<VenueActivity>(request!.Activity, ignoreCase: true, out var activity))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidActivity, "Unknown venue activity.");

        var playerId = PlayerIdOf(genos);
        var venue = venues.VenueOf(playerId);
        if (venue == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.NotInVenue, "Enter a social venue first.");

        var evaluation = venueActivities.Evaluate(playerId, venue, activity, tick);
        if (!evaluation.Applied)
            return ActionEvaluation.RefuseRuntime(evaluation.Code, evaluation.Message ?? "Activity not allowed.");

        return ActionEvaluation.Allow(
            targetHint: Hint("venue", NetworkIdOf(venue)),
            plan: new VenueActivityPlan(venue, activity));
    }

    private ActionEvaluation EvaluateRespondToInvitation(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.RespondToInvitation>(payload, out var request, out var error))
            return RefuseMalformed(error);

        if (TryFindInvitation(request!.InvitationId, out var entity))
        {
            var invitation = world.Get<FamilyInvitation>(entity);
            if (invitation.To != genos)
                return ActionEvaluation.Refuse(PlayerRefusal.NotTarget, "That invitation was not sent to you.");
            if (invitation.Status != FamilyInvitationStatus.Pending)
                return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "That invitation is no longer pending.");
            if (tick > invitation.ExpiresTick)
                return ActionEvaluation.Refuse(PlayerRefusal.OfferExpired, "That invitation has expired.");

            var carrying = Entity.Null;
            var other = Entity.Null;
            if (request.Accept)
            {
                if (invitation.Kind == FamilyInvitationKind.Conception)
                {
                    carrying = ChooseCarryingParent(invitation.From, invitation.To);
                    if (carrying == Entity.Null)
                        return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "This pair cannot conceive under the current policy.");
                    other = carrying == invitation.From ? invitation.To : invitation.From;
                    if (!CanConceive(carrying, other, tick, out var reason))
                        return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, reason);
                }
                else if (invitation.Kind != FamilyInvitationKind.Partnership)
                {
                    return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That invitation kind is not supported yet.");
                }
            }

            return ActionEvaluation.Allow(
                durationTicks: NoActionLengthTicks,
                targetHint: Hint("invitation", 0),
                plan: new RespondToInvitationPlan(entity, null, request.Accept, carrying, other));
        }

        var playerInvitation = playerRelationships.FindInvitation(request.InvitationId, tick);
        if (playerInvitation is null)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferNotFound, "That invitation no longer exists.");
        if (!string.Equals(playerInvitation.ToPlayerId, PlayerIdOf(genos), StringComparison.Ordinal))
            return ActionEvaluation.Refuse(PlayerRefusal.NotTarget, "That invitation was not sent to you.");
        if (playerInvitation.Status == FamilyInvitationStatus.Expired)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferExpired, "That invitation has expired.");
        if (playerInvitation.Status != FamilyInvitationStatus.Pending)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "That invitation is no longer pending.");
        if (tick > playerInvitation.ExpiresTick)
            return ActionEvaluation.Refuse(PlayerRefusal.OfferExpired, "That invitation has expired.");

        return ActionEvaluation.Allow(
            durationTicks: NoActionLengthTicks,
            targetHint: Hint("invitation", 0),
            plan: new RespondToInvitationPlan(Entity.Null, playerInvitation, request.Accept, Entity.Null, Entity.Null));
    }

    private ActionEvaluation EvaluateTryForChild(Entity genos, JsonElement payload, long tick)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.TryForChild>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!TryEntity(request!.PartnerGenosNetworkId, out var partner))
            return ActionEvaluation.Refuse(PlayerRefusal.TargetNotFound, "That genos is not available.");
        if (!relationships.PartnersOf(genos).Contains(partner) || !relationships.PartnersOf(partner).Contains(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.NotPartner, "You need an active partnership first.");

        var playerId = PlayerIdOf(genos);
        var partnerIsOtherPlayer = players.TryGetByGenos(partner, out var partnerProfile) &&
                                   !string.Equals(partnerProfile.PlayerId, playerId, StringComparison.Ordinal);
        if (partnerIsOtherPlayer)
        {
            if (HasPendingInvitation(genos, partner, FamilyInvitationKind.Conception))
                return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "A conception invitation is already pending.");

            return ActionEvaluation.Allow(
                durationTicks: NoActionLengthTicks,
                targetHint: Hint("genos", NetworkIdOf(partner)),
                plan: new TryForChildPlan(partner, Entity.Null, Entity.Null, OtherPlayer: true));
        }

        var carrying = ChooseCarryingParent(genos, partner);
        if (carrying == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "This pair cannot conceive under the current policy.");
        var other = carrying == genos ? partner : genos;
        if (!CanConceive(carrying, other, tick, out var reason))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, reason);

        return ActionEvaluation.Allow(
            targetHint: Hint("genos", NetworkIdOf(partner)),
            plan: new TryForChildPlan(partner, carrying, other, OtherPlayer: false));
    }

    private ActionEvaluation EvaluateNameChild(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.NameChild>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!TryEntity(request!.ChildNetworkId, out var child) || !world.Has<GenName>(child))
            return ActionEvaluation.Refuse(PlayerRefusal.TargetNotFound, "That child is not available.");
        if (world.Has<Dead>(child))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "That child is not available.");

        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 40)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "A name between 1 and 40 characters is required.");

        var isParent = relationships.IsParentOf(genos, child);
        var household = LifeSystemHelpers.HouseholdOf(world, economy, child);
        var sameHousehold = household != Entity.Null &&
                            LifeSystemHelpers.HouseholdOf(world, economy, genos) == household;
        if (!isParent && !sameHousehold)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You can only name your own child.");

        return ActionEvaluation.Allow(
            targetHint: Hint("genos", NetworkIdOf(child)),
            plan: new NameChildPlan(child, name));
    }

    private ActionEvaluation EvaluateChooseContinuation(JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.ChooseContinuation>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (!Enum.TryParse<PlayerContinuationPolicy>(request!.Policy, ignoreCase: true, out var policy))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Unknown continuation policy.");

        return ActionEvaluation.Allow(plan: new ContinuationPlan(policy));
    }

    // ---------------------------------------------------------------- apply phase

    private PlayerActionResult ApplyForJob(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (JobApplicationPlan)evaluation.Plan!;
        var offer = new PlayerJobOffer
        {
            OfferId = Guid.NewGuid(),
            Posting = plan.Posting,
            Office = plan.Office,
            Position = plan.PostingData.Position,
            SalaryPerCycle = plan.PostingData.SalaryPerCycle,
            CreatedTick = tick,
            ExpiresTick = plan.ExpiresTick
        };

        if (world.Has<PlayerJobOffer>(genos))
            world.Get<PlayerJobOffer>(genos) = offer;
        else
            world.Add(genos, offer);

        return PlayerActionResult.Success("Job offer created.", new
        {
            offer.OfferId,
            offer.Position,
            SalaryCents = offer.SalaryPerCycle.Cents,
            offer.ExpiresTick
        });
    }

    private PlayerActionResult ApplyJobOffer(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var offer = ((JobOfferPlan)evaluation.Plan!).Offer;
        // GLF-86: a PLAYER life applying for work may take a seat in the arrival reserve — the reserve is
        // reserved from the town's own population, not from the player.
        if (!hiring.TryHireApplicant(genos, offer.Posting, tick, out var hireError, mayTakeHeldSeat: true))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, hireError ?? "The posting is no longer available.");

        world.Remove<PlayerJobOffer>(genos);
        if (!world.Has<PlayerEmployment>(genos))
            world.Add(genos, new PlayerEmployment(offer.Office, tick, PlayerEmploymentSource.PlayerAcceptedOffer));
        else
            world.Get<PlayerEmployment>(genos) = new PlayerEmployment(offer.Office, tick, PlayerEmploymentSource.PlayerAcceptedOffer);

        LifeSystemHelpers.EnsureWallet(world, genos);

        economy.Emit(new PlayerHired(
            PlayerIdOf(genos),
            NetworkIdOf(genos),
            NetworkIdOf(world.Get<Employee>(genos).Company),
            NetworkIdOf(offer.Office),
            offer.Position,
            offer.SalaryPerCycle.Cents,
            tick));

        return PlayerActionResult.Success("You accepted the job.", new
        {
            offer.Position,
            SalaryCents = offer.SalaryPerCycle.Cents
        });
    }

    private PlayerActionResult ApplyQuitJob(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (QuitJobPlan)evaluation.Plan!;
        var employee = world.Get<Employee>(genos);
        LifeSystemHelpers.RemoveEmployment(world, economy.Employment, economy, genos, tick);
        if (world.Has<PlayerEmployment>(genos))
            world.Remove<PlayerEmployment>(genos);
        if (world.Has<PlayerJobOffer>(genos))
            world.Remove<PlayerJobOffer>(genos);

        economy.Emit(new PlayerQuitJob(PlayerIdOf(genos), NetworkIdOf(genos), NetworkIdOf(employee.Company), plan.Reason, tick));
        return PlayerActionResult.Success("You quit your job.");
    }

    private PlayerActionResult ApplyRequestHousing(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (HousingOfferPlan)evaluation.Plan!;
        var offer = new PlayerLeaseOffer
        {
            OfferId = Guid.NewGuid(),
            Unit = plan.Unit,
            Property = plan.Property,
            MonthlyRent = plan.Rent,
            CreatedTick = tick,
            ExpiresTick = plan.ExpiresTick
        };
        if (world.Has<PlayerLeaseOffer>(genos))
            world.Get<PlayerLeaseOffer>(genos) = offer;
        else
            world.Add(genos, offer);

        return PlayerActionResult.Success("Lease offer created.", new
        {
            offer.OfferId,
            UnitNetworkId = NetworkIdOf(plan.Unit),
            RentCents = plan.Rent.Cents,
            offer.ExpiresTick
        });
    }

    private PlayerActionResult ApplyAcceptLease(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var offer = ((LeaseOfferPlan)evaluation.Plan!).Offer;
        var unit = offer.Unit;

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
        {
            var householdId = households.Create(NetworkIdOf(genos), tick);
            if (!households.TryGet(householdId, out household))
                return PlayerActionResult.Reject(PlayerRefusal.InvalidState, "A household could not be created.");
        }

        if (!allocator.TryAssign(household, unit, Tenure.Renter, tick, rentOverride: offer.MonthlyRent))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "The unit could not be assigned.");

        world.Remove<PlayerLeaseOffer>(genos);
        var lease = new PlayerHousing(household, unit, tick, Money.Zero);
        if (world.Has<PlayerHousing>(genos))
            world.Get<PlayerHousing>(genos) = lease;
        else
            world.Add(genos, lease);

        EnsurePantry(household);
        economy.Emit(new PlayerLeaseStarted(
            playerId,
            NetworkIdOf(genos),
            NetworkIdOf(household),
            NetworkIdOf(unit),
            offer.MonthlyRent.Cents,
            tick));

        return PlayerActionResult.Success("You moved in.", new
        {
            UnitNetworkId = NetworkIdOf(unit),
            HouseholdNetworkId = NetworkIdOf(household),
            RentCents = offer.MonthlyRent.Cents
        });
    }

    private PlayerActionResult ApplyMoveOut(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (MoveOutPlan)evaluation.Plan!;
        var household = plan.Household;
        var current = economy.Housing.UnitOf(household);
        var destination = plan.Destination;
        var tenure = plan.Sheltered ? Tenure.Sheltered : Tenure.Renter;
        if (!allocator.TryAssign(household, destination, tenure, tick, reference: "housing.move"))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "The move could not be completed.");

        if (world.Has<PlayerHousing>(genos))
        {
            var lease = world.Get<PlayerHousing>(genos);
            lease.Household = household;
            lease.Unit = destination;
            lease.LeaseStartTick = tick;
            lease.LeaseActive = true;
            world.Get<PlayerHousing>(genos) = lease;
        }

        economy.Emit(new PlayerMoved(
            PlayerIdOf(genos),
            NetworkIdOf(genos),
            NetworkIdOf(household),
            NetworkIdOf(current),
            NetworkIdOf(destination),
            tick));
        return PlayerActionResult.Success("You moved.", new
        {
            UnitNetworkId = NetworkIdOf(destination),
            RentCents = world.Get<Household>(household).MonthlyRent.Cents
        });
    }

    private PlayerActionResult ApplyPayArrears(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (ArrearsPlan)evaluation.Plan!;
        var household = plan.Household;

        if (!TryDebitPlayer(genos, plan.Amount, LedgerKind.RentArrears, tick, "player.arrears"))
            return PlayerActionResult.Reject(PlayerRefusal.InsufficientFunds, "You cannot afford that payment.");

        var data = world.Get<Household>(household);
        data.RentArrears -= plan.RentPaid;
        data.UtilityArrears -= plan.UtilityPaid;
        data.NoUtilities = data.UtilityArrears.IsPositive;
        if (data.RentArrears.IsZero)
        {
            data.ArrearsCycles = 0;
            data.NoticeStage = 0;
            data.NoticeStartedTick = 0;
            data.CureDeadlineTick = 0;
        }
        world.Get<Household>(household) = data;

        CreditLandlord(household, plan.RentPaid, tick);
        economy.Government.Balance += plan.UtilityPaid;

        economy.Emit(new PlayerArrearsPaid(
            NetworkIdOf(genos),
            NetworkIdOf(household),
            plan.Amount.Cents,
            tick,
            // P1d: the two pots the payment was split across — what the household's arrears fold needs, and
            // what the total alone cannot say.
            plan.RentPaid.Cents,
            plan.UtilityPaid.Cents));
        return PlayerActionResult.Success("Arrears paid.", new { AmountCents = plan.Amount.Cents });
    }

    private PlayerActionResult ApplyBuyItem(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (BuyItemPlan)evaluation.Plan!;
        if (plan.Grocery)
            return ApplyBuyGroceryItem(genos, plan, tick);

        if (!PlayerCatalog.TryGet(plan.ItemId, out var item))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "That item is not sold here.");

        if (!TryDebitPlayer(genos, plan.Total, LedgerKind.ConsumerSpending, tick, "player.shop"))
            return PlayerActionResult.Reject(PlayerRefusal.InsufficientFunds, "You cannot afford that purchase.");

        CreditSeller(plan.Seller, plan.Store, plan.Total, "Grocery", tick);

        var pantryOwner = PantryOwner(genos);
        var pantry = world.Has<HouseholdPantry>(pantryOwner)
            ? world.Get<HouseholdPantry>(pantryOwner)
            : new HouseholdPantry();
        pantry.FoodUnits += item.FoodUnits * plan.Quantity;
        pantry.HouseholdGoods += item.HouseholdGoods * plan.Quantity;
        pantry.LastPurchaseTick = tick;
        StorePantry(pantryOwner, pantry);

        var state = world.Has<ConsumptionState>(genos) ? world.Get<ConsumptionState>(genos) : new ConsumptionState();
        if (item.FoodUnits > 0)
            state.FoodPurchased = true;
        if (item.HouseholdGoods > 0)
            state.HygienePurchased = true;
        if (world.Has<ConsumptionState>(genos))
            world.Get<ConsumptionState>(genos) = state;
        else
            world.Add(genos, state);

        economy.Emit(new PlayerBoughtItem(
            NetworkIdOf(genos),
            NetworkIdOf(plan.Store),
            item.Id,
            plan.Quantity,
            plan.Total.Cents,
            tick));

        return PlayerActionResult.Success("Purchase complete.", new
        {
            item.Id,
            plan.Quantity,
            AmountCents = plan.Total.Cents,
            pantry.FoodUnits,
            pantry.HouseholdGoods
        });
    }

    private PlayerActionResult ApplyBuyGroceryItem(Entity genos, BuyItemPlan plan, long tick)
    {
        groceryStores.EnsureInventory(plan.Store, tick);
        var index = GroceryCatalog.IndexOf(plan.ItemId);
        if (!groceryStores.TrySell(plan.Store, index, plan.Quantity, out var total))
            return PlayerActionResult.Reject(PlayerRefusal.OutOfStock, "There is not enough stock of that item.");

        if (!TryDebitPlayer(genos, total, LedgerKind.ConsumerSpending, tick, "player.grocery", NetworkIdOf(plan.Store)))
            return PlayerActionResult.Reject(PlayerRefusal.InsufficientFunds, "You cannot afford that purchase.");

        CreditSeller(plan.Seller, plan.Store, total, "Grocery", tick);

        var pantryOwner = PantryOwner(genos);
        var pantry = world.Has<HouseholdPantry>(pantryOwner)
            ? world.Get<HouseholdPantry>(pantryOwner)
            : new HouseholdPantry();
        var item = GroceryCatalog.Items[index];
        pantry.FoodUnits += item.PantryUnits * plan.Quantity;
        pantry.LastPurchaseTick = tick;
        StorePantry(pantryOwner, pantry);

        var state = world.Has<ConsumptionState>(genos) ? world.Get<ConsumptionState>(genos) : new ConsumptionState();
        state.FoodPurchased = true;
        if (world.Has<ConsumptionState>(genos))
            world.Get<ConsumptionState>(genos) = state;
        else
            world.Add(genos, state);

        var nutrition = world.Has<NutritionState>(genos) ? world.Get<NutritionState>(genos) : new NutritionState();
        nutrition.Balance = Math.Clamp(nutrition.Balance + item.Nutrition * plan.Quantity * 2, -100, 100);
        nutrition.LastMealTick = tick;
        if (world.Has<NutritionState>(genos))
            world.Get<NutritionState>(genos) = nutrition;
        else
            world.Add(genos, nutrition);

        economy.Emit(new PlayerBoughtItem(
            NetworkIdOf(genos),
            NetworkIdOf(plan.Store),
            item.Id,
            plan.Quantity,
            total.Cents,
            tick));
        economy.Emit(new GroceryPurchase(
            NetworkIdOf(PantryOwner(genos)),
            NetworkIdOf(plan.Store),
            item.Id,
            plan.Quantity,
            total.Cents,
            tick));

        return PlayerActionResult.Success("Purchase complete.", new
        {
            item.Id,
            plan.Quantity,
            AmountCents = total.Cents,
            pantry.FoodUnits
        });
    }

    private PlayerActionResult ApplyConsumeItem(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (ConsumeItemPlan)evaluation.Plan!;
        return plan.Grocery
            ? ApplyConsumeGroceryItem(genos, plan, tick)
            : ApplyConsumeCatalogItem(genos, plan, tick);
    }

    private PlayerActionResult ApplyConsumeCatalogItem(Entity genos, ConsumeItemPlan plan, long tick)
    {
        if (!PlayerCatalog.TryGet(plan.ItemId, out var item))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "That item is not in the pantry.");

        var pantryOwner = PantryOwner(genos);
        var pantry = world.Get<HouseholdPantry>(pantryOwner);
        pantry.FoodUnits = Math.Max(0, pantry.FoodUnits - item.FoodUnits * plan.Quantity);
        pantry.HouseholdGoods = Math.Max(0, pantry.HouseholdGoods - item.HouseholdGoods * plan.Quantity);
        StorePantry(pantryOwner, pantry);

        if (world.Has<Needs>(genos))
        {
            var needs = world.Get<Needs>(genos);
            needs.Hunger = Math.Min(100f, needs.Hunger + item.Hunger * plan.Quantity);
            needs.Hygiene = Math.Min(100f, needs.Hygiene + item.Hygiene * plan.Quantity);
            world.Get<Needs>(genos) = needs;
        }

        economy.Emit(new PlayerConsumedItem(NetworkIdOf(genos), item.Id, plan.Quantity, tick));
        return PlayerActionResult.Success("Item consumed.", new { item.Id, plan.Quantity });
    }

    private PlayerActionResult ApplyConsumeGroceryItem(Entity genos, ConsumeItemPlan plan, long tick)
    {
        if (!GroceryCatalog.TryGet(plan.ItemId, out var item))
            return PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "That item is not in the pantry.");

        var pantryOwner = PantryOwner(genos);
        var pantry = world.Get<HouseholdPantry>(pantryOwner);
        var required = item.PantryUnits * plan.Quantity;
        if (item.Category != GroceryCategory.Household)
            pantry.FoodUnits = Math.Max(0, pantry.FoodUnits - required);
        StorePantry(pantryOwner, pantry);

        if (world.Has<Needs>(genos))
        {
            var needs = world.Get<Needs>(genos);
            needs.Hunger = Math.Min(100f, needs.Hunger + item.Nutrition * 8f * plan.Quantity);
            if (item.Category == GroceryCategory.Household)
                needs.Hygiene = Math.Min(100f, needs.Hygiene + 25f * plan.Quantity);
            world.Get<Needs>(genos) = needs;
        }

        var nutrition = world.Has<NutritionState>(genos) ? world.Get<NutritionState>(genos) : new NutritionState();
        var balanced = item.Category is GroceryCategory.Staple or GroceryCategory.Produce or GroceryCategory.Protein;
        nutrition.Balance = Math.Clamp(nutrition.Balance + (balanced ? 8 : 2) * plan.Quantity, -100, 100);
        nutrition.LastMealTick = tick;
        if (nutrition.Balance < 0) nutrition.ConsecutivePoorDays++;
        else nutrition.ConsecutivePoorDays = 0;
        if (world.Has<NutritionState>(genos))
            world.Get<NutritionState>(genos) = nutrition;
        else
            world.Add(genos, nutrition);

        economy.Emit(new PlayerConsumedItem(NetworkIdOf(genos), item.Id, plan.Quantity, tick));
        return PlayerActionResult.Success("Item consumed.", new { item.Id, plan.Quantity });
    }

    private PlayerActionResult ApplyInvitePartner(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (InvitePartnerPlan)evaluation.Plan!;
        if (plan.OtherPlayer)
            return MapRelationshipResult(playerRelationships.InvitePartner(playerId, plan.TargetPlayerId!, tick));

        var target = plan.Target;
        var invitation = CreateInvitation(genos, target, FamilyInvitationKind.Partnership, tick);
        var invitationId = world.Get<FamilyInvitation>(invitation).Id;
        // P1n: the entity's network id, so this fact's invitation is told from the player-keyed one (which has none).
        economy.Emit(new PlayerInvited(
            NetworkIdOf(genos),
            NetworkIdOf(target),
            invitationId,
            FamilyInvitationKind.Partnership.ToString(),
            world.Get<FamilyInvitation>(invitation).ExpiresTick,
            tick,
            NetworkIdOf(invitation)));

        var consent = EvaluateNpcConsent(genos, target, tick);
        var data = world.Get<FamilyInvitation>(invitation);
        if (consent.Accepted)
        {
            data.Status = FamilyInvitationStatus.Accepted;
            world.Get<FamilyInvitation>(invitation) = data;
            AcceptPartnership(genos, target, tick, consent.Score);
            economy.Emit(new PlayerInvitationResponded(
                NetworkIdOf(genos), NetworkIdOf(target), invitationId,
                FamilyInvitationKind.Partnership.ToString(), true, null, tick));
            return PlayerActionResult.Success("Your invitation was accepted.", new { invitationId, accepted = true });
        }

        data.Status = FamilyInvitationStatus.Declined;
        world.Get<FamilyInvitation>(invitation) = data;
        SetConsentCooldown(target, genos, tick);
        economy.Emit(new PlayerInvitationResponded(
            NetworkIdOf(genos), NetworkIdOf(target), invitationId,
            FamilyInvitationKind.Partnership.ToString(), false, consent.Code, tick));
        return PlayerActionResult.Reject(PlayerRefusal.Declined, consent.Message);
    }

    private PlayerActionResult ApplyInviteCohabit(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (InviteCohabitPlan)evaluation.Plan!;
        return MapRelationshipResult(playerRelationships.InviteCohabit(playerId, plan.TargetPlayerId, tick));
    }

    private PlayerActionResult ApplyEndPartnership(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (EndPartnershipPlan)evaluation.Plan!;
        return MapRelationshipResult(playerRelationships.EndPartnership(
            playerId,
            plan.PartnerPlayerId,
            tick,
            plan.SplitHousehold));
    }

    private PlayerActionResult ApplyPerformVenueActivity(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (VenueActivityPlan)evaluation.Plan!;
        var result = venueActivities.TryPerform(playerId, plan.Venue, plan.Activity, tick);
        if (!result.Applied)
            return RejectRuntimeCode(result.Code, result.Message, "Activity not allowed.");

        return PlayerActionResult.Success(
            "Activity performed.",
            new
            {
                venueNetworkId = NetworkIdOf(plan.Venue),
                activity = plan.Activity.ToString(),
                recipients = result.Recipients
            });
    }

    private PlayerActionResult ApplyRespondToInvitation(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (RespondToInvitationPlan)evaluation.Plan!;
        if (plan.PlayerInvitation is not null)
        {
            return MapRelationshipResult(playerRelationships.Respond(
                playerId,
                plan.PlayerInvitation.Id,
                plan.Accept,
                tick));
        }

        var entity = plan.InvitationEntity;
        var invitation = world.Get<FamilyInvitation>(entity);
        if (!plan.Accept)
        {
            invitation.Status = FamilyInvitationStatus.Declined;
            world.Get<FamilyInvitation>(entity) = invitation;
            SetConsentCooldown(invitation.From, invitation.To, tick);
            economy.Emit(new PlayerInvitationResponded(
                NetworkIdOf(invitation.From), NetworkIdOf(invitation.To), invitation.Id,
                invitation.Kind.ToString(), false, "declined", tick));
            return PlayerActionResult.Success("Invitation declined.");
        }

        if (invitation.Kind == FamilyInvitationKind.Conception)
        {
            var conception = TryConceiveAfterEvaluation(plan.Carrying, plan.Other, tick);
            if (!conception.Applied)
                return conception;
        }
        else if (!AcceptPartnership(invitation.From, invitation.To, tick, 0))
        {
            return PlayerActionResult.Reject(PlayerRefusal.InvalidState, "The partnership could not be formed.");
        }

        invitation.Status = FamilyInvitationStatus.Accepted;
        world.Get<FamilyInvitation>(entity) = invitation;
        economy.Emit(new PlayerInvitationResponded(
            NetworkIdOf(invitation.From), NetworkIdOf(invitation.To), invitation.Id,
            invitation.Kind.ToString(), true, null, tick));
        return PlayerActionResult.Success("Invitation accepted.");
    }

    private PlayerActionResult ApplyTryForChild(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (TryForChildPlan)evaluation.Plan!;
        if (!plan.OtherPlayer)
            return TryConceiveAfterEvaluation(plan.Carrying, plan.Other, tick);

        var partner = plan.Partner;
        var invitation = CreateInvitation(genos, partner, FamilyInvitationKind.Conception, tick);
        var id = world.Get<FamilyInvitation>(invitation).Id;
        economy.Emit(new PlayerInvited(
            NetworkIdOf(genos),
            NetworkIdOf(partner),
            id,
            FamilyInvitationKind.Conception.ToString(),
            world.Get<FamilyInvitation>(invitation).ExpiresTick,
            tick,
            NetworkIdOf(invitation)));
        return PlayerActionResult.Success("Consent requested.", new { invitationId = id, pendingConsent = true });
    }

    private PlayerActionResult ApplyNameChild(Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (NameChildPlan)evaluation.Plan!;
        world.Get<GenName>(plan.Child) = new GenName(plan.Name);
        economy.Emit(new PlayerChildNamed(NetworkIdOf(genos), NetworkIdOf(plan.Child), plan.Name, tick));
        return PlayerActionResult.Success("Child named.", new { name = plan.Name });
    }

    private PlayerActionResult ApplyChooseContinuation(string playerId, Entity genos, ActionEvaluation evaluation, long tick)
    {
        var plan = (ContinuationPlan)evaluation.Plan!;
        var profile = players.GetOrCreate(playerId, genos, tick);
        profile.ContinuationPolicy = plan.Policy;
        profile.LastActionTick = tick;
        return PlayerActionResult.Success("Continuation preference saved.", new { policy = plan.Policy.ToString() });
    }

    // ---------------------------------------------------------------- plans

    private readonly record struct JobApplicationPlan(
        Entity Office,
        Entity Posting,
        JobPosting PostingData,
        long ExpiresTick);

    private readonly record struct JobOfferPlan(PlayerJobOffer Offer);

    private readonly record struct QuitJobPlan(string Reason);

    private readonly record struct HousingOfferPlan(
        Entity Unit,
        Entity Property,
        Money Rent,
        long ExpiresTick);

    private readonly record struct LeaseOfferPlan(PlayerLeaseOffer Offer);

    private readonly record struct MoveOutPlan(Entity Household, Entity Destination, bool Sheltered);

    /// <summary>A movement verb: the building whose entrance the genos should walk to.</summary>
    private readonly record struct WalkPlan(Entity Building);

    /// <summary>An entry verb: the building the genos is standing at and may use.</summary>
    private readonly record struct EnterBuildingPlan(Entity Building);

    /// <summary>A talk verb: the resident the span is spent with.</summary>
    private readonly record struct TalkPlan(Entity Target);

    /// <summary>A home verb: the property the span is spent at, and the action it becomes.</summary>
    private readonly record struct HomeActionPlan(Entity Property, ActionType Action);

    private readonly record struct ArrearsPlan(
        Entity Household,
        Money Amount,
        Money RentPaid,
        Money UtilityPaid);

    private readonly record struct BuyItemPlan(
        Entity Store,
        Entity Seller,
        string ItemId,
        int Quantity,
        Money Total,
        bool Grocery);

    private readonly record struct ConsumeItemPlan(string ItemId, int Quantity, bool Grocery);

    private readonly record struct InvitePartnerPlan(Entity Target, string? TargetPlayerId, bool OtherPlayer);

    private readonly record struct InviteCohabitPlan(string TargetPlayerId);

    private readonly record struct EndPartnershipPlan(string PartnerPlayerId, bool SplitHousehold);

    private readonly record struct VenueActivityPlan(Entity Venue, VenueActivity Activity);

    private readonly record struct RespondToInvitationPlan(
        Entity InvitationEntity,
        PlayerRelationshipInvitation? PlayerInvitation,
        bool Accept,
        Entity Carrying,
        Entity Other);

    private readonly record struct TryForChildPlan(Entity Partner, Entity Carrying, Entity Other, bool OtherPlayer);

    private readonly record struct NameChildPlan(Entity Child, string Name);

    private readonly record struct ContinuationPlan(PlayerContinuationPolicy Policy);

    // ---------------------------------------------------------------- evaluation helpers

    private static ActionEvaluation RefuseMalformed(string? error) =>
        ActionEvaluation.Refuse(PlayerRefusal.MalformedPayload, error ?? "The payload could not be read.");

    private bool CanAfford(Entity genos, Money amount)
    {
        var wallet = world.Has<Wallet>(genos) ? world.Get<Wallet>(genos).Balance : Money.Zero;
        var savings = world.Has<SavingsAccount>(genos) ? world.Get<SavingsAccount>(genos).Balance : Money.Zero;
        return wallet + savings >= amount;
    }

    private bool HasOpenSeat(Entity posting)
    {
        var found = false;
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition open) =>
            {
                if (!found && open.Posting == posting)
                    found = true;
            });
        return found;
    }

    private ActionEvaluation EvaluateGoHome(Entity genos)
    {
        if (!world.Has<TilePosition>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.WorldNotReady, "Your position is not known yet.");

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home to go to.");

        var unit = economy.Housing.UnitOf(household);
        if (unit == Entity.Null || !world.Has<HousingUnit>(unit))
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home to go to.");

        var property = world.Get<HousingUnit>(unit).Property;
        if (!world.IsAlive(property) || !world.Has<Placement>(property))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "Your home has no entrance to walk to.");

        if (Near(genos, property))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You are already home.");
        if (!CanWalkTo(genos, world.Get<Placement>(property).Entry))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "There is no way to walk there.");

        return ActionEvaluation.Allow(
            durationTicks: TravelDuration(genos, property),
            targetHint: Hint("building", NetworkIdOf(property)),
            plan: new WalkPlan(property));
    }

    private ActionEvaluation EvaluateGoToWork(Entity genos)
    {
        if (!world.Has<TilePosition>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.WorldNotReady, "Your position is not known yet.");
        if (!world.Has<Employee>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.NotEmployed, "You do not have a job to go to.");

        var office = world.Get<Employee>(genos).Office;
        if (office == Entity.Null || !world.IsAlive(office) || !world.Has<Placement>(office))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "Your workplace has no entrance to walk to.");

        if (Near(genos, office))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You are already at work.");
        if (!CanWalkTo(genos, world.Get<Placement>(office).Entry))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "There is no way to walk there.");

        return ActionEvaluation.Allow(
            durationTicks: TravelDuration(genos, office),
            targetHint: Hint("building", NetworkIdOf(office)),
            plan: new WalkPlan(office));
    }

    /// <summary>
    /// Walk to a building the player names (GLF-85). The same route machinery as <see cref="EvaluateGoToWork"/>
    /// and the same refusal vocabulary — this is a movement verb, not a second movement mechanism: the apply
    /// half is the shared <c>ApplyWalk</c> (the walk a <c>MoveIntent</c> would start), which is why
    /// <see cref="PlayerActionKind.WalkToBuilding"/> is grouped with GoHome/GoToWork in the apply switch.
    /// </summary>
    private ActionEvaluation EvaluateWalkToBuilding(Entity genos, JsonElement payload)
    {
        if (!world.Has<TilePosition>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.WorldNotReady, "Your position is not known yet.");
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.WalkToBuilding>(payload, out var request, out var error))
            return RefuseMalformed(error);
        if (request!.BuildingNetworkId == 0)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Choose a building to walk to.");
        // A gone building is invalid_state, not target_not_found: that code means a lapsed offer
        // (docs/action-catalogue-values.md §4), and reusing it here would make the dial read "expired".
        if (!TryEntity(request.BuildingNetworkId, out var building) || !world.Has<Placement>(building))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "That building no longer exists.");

        if (Near(genos, building))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You are already there.");
        if (!CanWalkTo(genos, world.Get<Placement>(building).Entry))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "There is no way to walk there.");

        return ActionEvaluation.Allow(
            durationTicks: TravelDuration(genos, building),
            targetHint: Hint("building", NetworkIdOf(building)),
            plan: new WalkPlan(building));
    }

    private ActionEvaluation EvaluateEnterBuilding(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.EnterBuilding>(payload, out var request, out var error))
            return RefuseMalformed(error);
        // Trap 4 (docs/action-catalogue-values.md §4): target_required reads as not_yours and
        // target_not_found as expired — neither is true of "choose a building" or "that building is gone".
        // Both are invalid_state -> not_ready, so the line is true and carries no affordance.
        if (request!.BuildingNetworkId == 0)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Choose a building to enter.");
        if (!TryEntity(request.BuildingNetworkId, out var building) || !world.Has<Placement>(building))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "That building no longer exists.");
        if (!CanUseBuilding(genos, building))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "You cannot use this building.");
        if (!Near(genos, building))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "Walk to the entrance first.");

        return ActionEvaluation.Allow(
            durationTicks: 0,
            targetHint: Hint("building", request.BuildingNetworkId),
            plan: new EnterBuildingPlan(building));
    }

    /// <summary>
    /// Talk to another resident (GLF-24). Deliberately narrow: a real cost, duration and refusal, no
    /// relationship model, no social need, no dialogue and no NPC reply generation behind it — the outcome
    /// is the committed span on the ribbon (docs/action-catalogue-values.md §3.5).
    ///
    /// <para>
    /// Refusals follow the designer's traps: an absent or vanished resident is <c>invalid_state</c>
    /// (not an offer, so never <c>target_not_found</c>), and being out of reach is <c>out_of_range</c>.
    /// <c>declined</c> is in the vocabulary but nothing here produces it: a resident refusing needs a
    /// relationship or consent model, which is out of scope by ruling. Reported, not faked.
    /// </para>
    /// </summary>
    private ActionEvaluation EvaluateTalkToGenos(Entity genos, JsonElement payload)
    {
        if (!PlayerActionPayloads.TryParse<PlayerActionPayloads.TalkToGenos>(payload, out var request, out var error))
            return RefuseMalformed(error);

        if (request!.TargetGenosNetworkId == 0)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "Choose a resident to talk to.");

        if (!TryEntity(request.TargetGenosNetworkId, out var target) || !world.IsAlive(target) || world.Has<Dead>(target))
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "That resident is not here.");

        if (target == genos)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You cannot talk to yourself.");

        if (!NearEnoughToTalk(genos, target))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "You are not near enough to talk.");

        return ActionEvaluation.Allow(
            costCents: 0,
            durationTicks: TalkDurationTicks,
            targetHint: Hint("genos", request.TargetGenosNetworkId),
            plan: new TalkPlan(target));
    }

    /// <summary>
    /// Sleep at home until 06:30 (GLF-18). The duration is the designer's fixed arithmetic — the day is
    /// 9,600 ticks and 06:30 is tick 2,600, so the remainder is <c>(2600 − asOfTick mod 9600 + 9600) mod 9600</c>
    /// and a zero remainder means a full day (9,600), never "no end declared" (docs/action-catalogue-values.md §1, §3.1).
    /// </summary>
    private ActionEvaluation EvaluateSleep(Entity genos, JsonElement payload, long tick)
    {
        var refusal = RefuseAtHome<PlayerActionPayloads.Sleep>(genos, payload, ActionType.Sleeping, out var property);
        if (refusal is { } refused)
            return refused;

        return ActionEvaluation.Allow(
            durationTicks: SleepTicks(tick),
            targetHint: Hint("building", NetworkIdOf(property)),
            plan: new HomeActionPlan(property, ActionType.Sleeping));
    }

    /// <summary>
    /// Sleep's declared length in ticks: to 06:30, or a whole day when the clock already stands at 06:30.
    /// </summary>
    internal static long SleepTicks(long asOfTick)
    {
        const long ticksPerDay = 9600;
        const long morningTick = 2600;

        var remaining = SleepMod(morningTick - SleepMod(asOfTick, ticksPerDay), ticksPerDay);
        return remaining == 0 ? ticksPerDay : remaining;
    }

    private static long SleepMod(long value, long modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    /// <summary>Shower at home: 100 ticks = 15 in-game minutes (GLF-18).</summary>
    private ActionEvaluation EvaluateShower(Entity genos, JsonElement payload)
    {
        var refusal = RefuseAtHome<PlayerActionPayloads.Shower>(genos, payload, ActionType.Showering, out var property);
        if (refusal is { } refused)
            return refused;

        return ActionEvaluation.Allow(
            durationTicks: 100,
            targetHint: Hint("building", NetworkIdOf(property)),
            plan: new HomeActionPlan(property, ActionType.Showering));
    }

    /// <summary>Use the toilet at home: 33 ticks = 5 in-game minutes (GLF-18).</summary>
    private ActionEvaluation EvaluateUseToilet(Entity genos, JsonElement payload)
    {
        var refusal = RefuseAtHome<PlayerActionPayloads.UseToilet>(genos, payload, ActionType.UsingToilet, out var property);
        if (refusal is { } refused)
            return refused;

        return ActionEvaluation.Allow(
            durationTicks: 33,
            targetHint: Hint("building", NetworkIdOf(property)),
            plan: new HomeActionPlan(property, ActionType.UsingToilet));
    }

    /// <summary>
    /// The shared half of the three home verbs: parse, find the household's home, refuse <c>no_household</c>
    /// when there is none, <c>out_of_range</c> when the genos is not at the entrance, and <c>invalid_state</c>
    /// when it is already doing that (docs/action-catalogue-values.md §4 trap 2). Returns null and the property
    /// when the verb may be committed.
    /// </summary>
    private ActionEvaluation? RefuseAtHome<TPayload>(
        Entity genos,
        JsonElement payload,
        ActionType action,
        out Entity property) where TPayload : class
    {
        property = Entity.Null;

        if (!PlayerActionPayloads.TryParse<TPayload>(payload, out _, out var error))
            return RefuseMalformed(error);

        if (world.Has<CurrentAction>(genos) && world.Get<CurrentAction>(genos).Type == action)
            return ActionEvaluation.Refuse(PlayerRefusal.InvalidState, "You are already doing that.");

        if (!world.Has<TilePosition>(genos))
            return ActionEvaluation.Refuse(PlayerRefusal.WorldNotReady, "Your position is not known yet.");

        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home.");

        var unit = economy.Housing.UnitOf(household);
        if (unit == Entity.Null || !world.Has<HousingUnit>(unit))
            return ActionEvaluation.Refuse(PlayerRefusal.NoHousehold, "You do not have a home.");

        property = world.Get<HousingUnit>(unit).Property;
        if (!world.IsAlive(property) || !world.Has<Placement>(property))
            return ActionEvaluation.Refuse(PlayerRefusal.NotAvailable, "Your home has no usable entrance.");

        if (!Near(genos, property))
            return ActionEvaluation.Refuse(PlayerRefusal.OutOfRange, "You need to be at home.");

        return null;
    }

    /// <summary>The declared talk span (GLF-25 table: 100 ticks = 15 in-game minutes).</summary>
    private const long TalkDurationTicks = 100;

    /// <summary>
    /// How close two residents must be to talk. The table names the refusal (<c>out_of_range</c>) but no
    /// radius, so this is the implementer's row: three tiles, a room or a kerb apart — declared in the PR
    /// rather than reverse-engineered later.
    /// </summary>
    private const int TalkRadiusTiles = 3;

    private bool NearEnoughToTalk(Entity genos, Entity target)
    {
        if (!world.Has<TilePosition>(genos) || !world.Has<TilePosition>(target))
            return true;

        return world.Get<TilePosition>(genos).Tile
            .ChebyshevDistanceTo(world.Get<TilePosition>(target).Tile) <= TalkRadiusTiles;
    }

    /// <summary>
    /// The buildings whose entry the genos may use — the same role rule the use-building intent applies
    /// (venue, own home, own office, school), evaluated here so the dial can explain why a building is not
    /// enterable before the player walks to it.
    /// </summary>
    private bool CanUseBuilding(Entity genos, Entity building)
    {
        if (world.Has<SocialVenue>(building) || world.Has<Property>(building) || world.Has<School>(building))
            return true;

        return world.Has<Office>(building)
            && world.Has<Employee>(genos)
            && world.Get<Employee>(genos).Office == building;
    }

    /// <summary>
    /// The action length of the offer and invitation kinds: none (GLF-27).
    ///
    /// <para>
    /// <c>durationTicks</c> is the action's length, and the dial renders it as "how long this takes". An
    /// offer's expiry is a different fact — the window in which it stands — and it already travels on the
    /// surface that carries the offer id (<c>PlayerJobOfferStatus.ExpiresTick</c>,
    /// <c>PlayerLeaseOfferStatus.ExpiresTick</c>, <c>SocialRelationshipStatus.ExpiresTick</c>), so nothing a
    /// player can see is lost by saying "no action length" here. <c>0</c> is the catalogue's word for it and
    /// the ribbon already reads it as "no end declared".
    /// </para>
    /// </summary>
    private const long NoActionLengthTicks = 0;

    private static string Hint(string kind, ulong networkId) =>
        networkId == 0
            ? kind
            : string.Create(CultureInfo.InvariantCulture, $"{kind}:{networkId}");

    /// <summary>
    /// Travel time from the pathfinder, in simulation ticks: path length divided by the player's
    /// tiles-per-tick speed. A world without a map (tests, headless fixtures) reports no travel.
    /// </summary>
    private long TravelDuration(Entity genos, Entity building)
    {
        if (map is null || !world.IsAlive(genos) || !world.Has<TilePosition>(genos) || !world.Has<Placement>(building))
            return 0;

        var start = world.Get<TilePosition>(genos).Tile;
        var target = world.Get<Placement>(building).Entry;
        var path = TilePathfinder.FindPath(map, start, target, 4096, out _);
        if (path is null)
            return 0;

        var tilesPerTick = MovementOptions.Default.PlayerSpeedTilesPerSecond / SimulationLoop.TicksPerSecond;
        return tilesPerTick <= 0
            ? 0
            : (long)Math.Ceiling(path.Count / (double)tilesPerTick);
    }

    private static readonly JsonSerializerOptions CatalogueJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// The server's own context: what it already knows about this player. The dial may always send
    /// richer targets (the listing it is looking at, the item it offers); without them the catalogue
    /// still evaluates the player's own offers, invitations and partner rather than withholding a
    /// verb for lack of a body.
    /// </summary>
    private IReadOnlyList<ActionCatalogueTarget> DefaultCatalogueTargets(Entity genos, long tick)
    {
        var targets = new List<ActionCatalogueTarget>();

        void Add(PlayerActionKind kind, object payload) =>
            targets.Add(new ActionCatalogueTarget(
                kind,
                JsonSerializer.SerializeToElement(payload, payload.GetType(), CatalogueJsonOptions)));

        var playerId = PlayerIdOf(genos);

        if (world.Has<PlayerJobOffer>(genos))
            Add(PlayerActionKind.AcceptJobOffer, new PlayerActionPayloads.AcceptJobOffer(world.Get<PlayerJobOffer>(genos).OfferId));
        if (world.Has<PlayerLeaseOffer>(genos))
            Add(PlayerActionKind.AcceptLease, new PlayerActionPayloads.AcceptLease(world.Get<PlayerLeaseOffer>(genos).OfferId));

        Add(PlayerActionKind.MoveOut, new PlayerActionPayloads.MoveOut(0));
        Add(PlayerActionKind.PayArrears, new PlayerActionPayloads.PayArrears(0, false));

        var invitationId = PendingInvitationIdFor(genos, playerId, tick);
        if (invitationId is { } id)
            Add(PlayerActionKind.RespondToInvitation, new PlayerActionPayloads.RespondToInvitation(id, true));

        var partner = relationships.PartnersOf(genos).FirstOrDefault();
        if (partner != Entity.Null)
        {
            Add(PlayerActionKind.TryForChild, new PlayerActionPayloads.TryForChild(NetworkIdOf(partner)));
            Add(PlayerActionKind.InvitePartner, new PlayerActionPayloads.InvitePartner(NetworkIdOf(partner), null));
            if (players.TryGetByGenos(partner, out var partnerProfile))
            {
                Add(PlayerActionKind.InviteCohabit, new PlayerActionPayloads.InviteCohabit(partnerProfile.PlayerId));
                Add(PlayerActionKind.EndPartnership, new PlayerActionPayloads.EndPartnership(partnerProfile.PlayerId, true));
            }
        }

        if (players.TryGet(playerId, out var profile))
            Add(PlayerActionKind.ChooseContinuation, new PlayerActionPayloads.ChooseContinuation(profile.ContinuationPolicy.ToString()));

        var venue = venues.VenueOf(playerId);
        if (venue != Entity.Null)
            Add(PlayerActionKind.PerformVenueActivity, new PlayerActionPayloads.PerformVenueActivity(VenueActivity.Talk.ToString()));

        if (world.Has<TilePosition>(genos))
        {
            var office = NearestOffice(genos);
            if (office != Entity.Null)
                Add(PlayerActionKind.ApplyForJob, new PlayerActionPayloads.ApplyForJob(0, NetworkIdOf(office)));

            // GLF-85: the dial can walk to the shop it is told about. The nearest office is the same store
            // BuyItem resolves (any non-closed office can sell), so the walk and the buy name one building.
            var walkTo = NearestOffice(genos);
            if (walkTo != Entity.Null && NetworkIdOf(walkTo) != 0)
                Add(PlayerActionKind.WalkToBuilding, new PlayerActionPayloads.WalkToBuilding(NetworkIdOf(walkTo)));

            // GLF-74: a body with store id 0 would read as "any store" — a real argument the dial did not
            // choose. Only an office we can actually name is published; otherwise the row stays unavailable.
            var store = NearestOffice(genos);
            if (store != Entity.Null && NetworkIdOf(store) != 0)
                Add(PlayerActionKind.BuyItem, new PlayerActionPayloads.BuyItem(NetworkIdOf(store), PlayerCatalog.FoodId, 1));
        }

        // GLF-74, the eat half: the pantry names the food, so a dial can press "eat" without inventing
        // an item. The first shelf item the pantry can serve wins (catalogue order = deterministic).
        var pantryOwner = PantryOwner(genos);
        if (world.Has<HouseholdPantry>(pantryOwner))
        {
            var pantry = world.Get<HouseholdPantry>(pantryOwner);
            foreach (var grocery in GroceryCatalog.Items)
            {
                if (grocery.Category == GroceryCategory.Household || grocery.PantryUnits <= 0) continue;
                if (pantry.FoodUnits < grocery.PantryUnits) continue;
                Add(PlayerActionKind.ConsumeItem, new PlayerActionPayloads.ConsumeItem(grocery.Id, 1));
                break;
            }
        }

        return targets;
    }

    private Guid? PendingInvitationIdFor(Entity genos, string playerId, long tick)
    {
        var family = Guid.Empty;
        world.Query(in new QueryDescription().WithAll<FamilyInvitation>(),
            (ref FamilyInvitation invitation) =>
            {
                if (family != Guid.Empty || invitation.To != genos ||
                    invitation.Status != FamilyInvitationStatus.Pending || tick > invitation.ExpiresTick)
                    return;
                family = invitation.Id;
            });
        if (family != Guid.Empty)
            return family;

        var player = playerRelationships.PendingInvitations(playerId, tick)
            .FirstOrDefault(invitation =>
                string.Equals(invitation.ToPlayerId, playerId, StringComparison.Ordinal) &&
                invitation.Status == FamilyInvitationStatus.Pending);
        return player?.Id;
    }

    private Entity NearestOffice(Entity genos)
    {
        if (!world.Has<TilePosition>(genos))
            return Entity.Null;

        var origin = world.Get<TilePosition>(genos).Tile;
        var best = Entity.Null;
        var bestDistance = int.MaxValue;
        world.Query(in new QueryDescription().WithAll<Office, Placement>(),
            (Entity entity, ref Office _, ref Placement placement) =>
            {
                var distance = origin.ChebyshevDistanceTo(placement.Entry);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = entity;
                }
            });
        return best;
    }
}