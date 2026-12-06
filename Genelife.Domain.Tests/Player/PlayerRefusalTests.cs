using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Genelife.Api.Commands;
using Genelife.Api.Services;
using Xunit;

namespace Genelife.UnitTests.Players;

/// <summary>
/// Freezes the closed player-action refusal vocabulary (GDD chapter 08 §8.5(1); chapter 07 §7.6
/// AC-4a, rules 2 and 3).
///
/// The wire stays a string: <c>PlayerCommandResult.Code</c> is what the shipped browser client keys
/// its message map and its notification cue off. So a rename that keeps the byte value passes a
/// byte-only test and still breaks the player's experience — this guard therefore pins the
/// <b>canonical string</b> and the member together.
///
/// Scope is deliberate: the closed set is the player-action path only. Codes produced by
/// <c>SimulationEngine</c> or the social surfaces are mapped consumer-side by wire string and are NOT
/// required to be members here.
///
/// <para><b>What used to live here, and why it is gone.</b> Two tests opened the action path's source
/// files (<c>PlayerActionService.cs</c>, <c>PlayerActionService.Actions.cs</c>,
/// <c>PlayerCommandService.cs</c>) and asserted on their text: "every member is reachable from the
/// action path" and "no <c>Reject("…")</c> string literal survives". Both scanned source files to
/// assert on code, which the owner's ruling forbids: deleted, not repointed. A behavioural version of
/// the first would drive every action path and observe each refusal come back, which is what the
/// action-path acceptance tests already do; the second is a compiler/analyzer concern, not a test's.</para>
/// </summary>
[Trait("Category", "Documentation")]
public class PlayerRefusalTests
{
    /// <summary>
    /// The closed set, hand-written on purpose: this is the freeze. Adding, removing, renaming or
    /// re-pointing a member must be a deliberate edit here as well as in the enum, so a wire string
    /// can never drift silently. Values are pinned because nothing on the wire depends on them and
    /// a shift would otherwise be invisible.
    /// </summary>
    private static readonly (PlayerRefusal Refusal, byte Value, string Code)[] Frozen =
    {
        (PlayerRefusal.GenosNotFound, 1, "genos_not_found"),
        (PlayerRefusal.NotOwner, 2, "not_owner"),
        (PlayerRefusal.NotAvailable, 3, "not_available"),
        (PlayerRefusal.OutOfRange, 4, "out_of_range"),
        (PlayerRefusal.AlreadyEmployed, 5, "already_employed"),
        (PlayerRefusal.InvalidState, 6, "invalid_state"),
        (PlayerRefusal.OfferNotFound, 7, "offer_not_found"),
        (PlayerRefusal.OfferExpired, 8, "offer_expired"),
        (PlayerRefusal.NotEmployed, 9, "not_employed"),
        (PlayerRefusal.InsufficientFunds, 10, "insufficient_funds"),
        (PlayerRefusal.NoHousehold, 11, "no_household"),
        (PlayerRefusal.OutOfStock, 12, "out_of_stock"),
        (PlayerRefusal.PantryEmpty, 13, "pantry_empty"),
        (PlayerRefusal.TargetNotFound, 14, "target_not_found"),
        (PlayerRefusal.TargetRequired, 15, "target_required"),
        (PlayerRefusal.SelfTarget, 16, "self_target"),
        (PlayerRefusal.InvalidActivity, 17, "invalid_activity"),
        (PlayerRefusal.NotInVenue, 18, "not_in_venue"),
        (PlayerRefusal.Declined, 19, "declined"),
        (PlayerRefusal.NotTarget, 20, "not_target"),
        (PlayerRefusal.NotPartner, 21, "not_partner"),
        (PlayerRefusal.NotConceived, 22, "not_conceived"),
        (PlayerRefusal.MalformedPayload, 23, "malformed_payload"),
        (PlayerRefusal.WorldNotReady, 24, "world_not_ready"),
        (PlayerRefusal.RateLimited, 25, "rate_limited"),
        (PlayerRefusal.Unauthenticated, 26, "unauthenticated"),
        (PlayerRefusal.QueueFull, 27, "queue_full"),
        (PlayerRefusal.PayloadTooLarge, 28, "payload_too_large")
    };

    /// <summary>An independent copy of the version hash, so the guard does not pass by tautology.</summary>
    private static string Hash(IEnumerable<string> codes)
    {
        var payload = string.Join('\n', codes.OrderBy(code => code, StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()[..16];
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_closed_set_is_exactly_the_frozen_vocabulary()
    {
        var declared = Enum.GetValues<PlayerRefusal>().ToHashSet();
        var frozen = Frozen.Select(entry => entry.Refusal).ToHashSet();

        Assert.Equal(
            frozen.OrderBy(value => (byte)value).ToArray(),
            declared.OrderBy(value => (byte)value).ToArray());

        Assert.All(Frozen, entry =>
        {
            Assert.Equal(entry.Value, (byte)entry.Refusal);
            Assert.Equal(entry.Code, entry.Refusal.WireCode());
            Assert.Matches("^[a-z][a-z0-9_]*$", entry.Code);
        });

        Assert.Equal(Frozen.Length, Frozen.Select(entry => entry.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Frozen.Length, Frozen.Select(entry => entry.Value).Distinct().Count());
        Assert.Equal(Frozen.Length, PlayerRefusalVocabulary.All.Count);
        Assert.False(PlayerRefusalVocabulary.IsDefined(default), "zero must not be a member — it is what an unset value looks like");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Canonical_strings_round_trip_and_the_set_is_closed()
    {
        Assert.All(Frozen, entry =>
        {
            Assert.True(PlayerRefusalVocabulary.TryParse(entry.Code, out var parsed));
            Assert.Equal(entry.Refusal, parsed);
        });

        Assert.False(PlayerRefusalVocabulary.TryParse("not_a_refusal", out _));
        Assert.False(PlayerRefusalVocabulary.TryParse("NOT_AVAILABLE", out _));
        Assert.False(PlayerRefusalVocabulary.TryParse(null, out _));
        Assert.False(PlayerRefusalVocabulary.TryParse("", out _));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void RefusalEnumVersion_is_derived_from_the_canonical_strings()
    {
        var canonical = PlayerRefusalVocabulary.All.Select(refusal => refusal.WireCode()).ToArray();
        var version = PlayerRefusalVocabulary.RefusalEnumVersion;

        Assert.Matches("^[0-9a-f]{16}$", version);
        Assert.Equal(Hash(canonical), version);
        Assert.Equal(version, PlayerRefusalVocabulary.RefusalEnumVersion);

        // Derivation is order-independent: reordering the enum must not move the version.
        Assert.Equal(version, Hash(canonical.Reverse()));

        // ...but it DOES move when the set moves, which is the whole point of deriving it.
        var renamed = canonical.Select(code => code == "not_available" ? "not_available_v2" : code);
        Assert.NotEqual(version, Hash(renamed));

        var extended = canonical.Append("brand_new_refusal");
        Assert.NotEqual(version, Hash(extended));

        var removed = canonical.Where(code => code != "declined");
        Assert.NotEqual(version, Hash(removed));
    }

    /// <summary>Both result types carry the canonical string on the wire; the enum is only the source.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_result_types_put_the_canonical_string_on_the_wire()
    {
        var action = PlayerActionResult.Reject(PlayerRefusal.NotAvailable, "nope");
        Assert.False(action.Applied);
        Assert.Equal("not_available", action.Code);
        Assert.Equal("nope", action.Message);

        var admission = PlayerCommandAdmission.Reject(PlayerRefusal.RateLimited, "slow down");
        Assert.False(admission.Accepted);
        Assert.Equal(Guid.Empty, admission.CommandId);
        Assert.Equal("rate_limited", admission.Code);
        Assert.Equal("slow down", admission.Message);
    }
}
