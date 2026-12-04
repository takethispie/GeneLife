/**
 * The `/api/social/admin/overview` payload the social spec serves.
 *
 * It lives here, exported, rather than inside the spec so
 * `scripts/check-admin-fixtures.mjs` can compare it to `SocialAdminOverviewDto`
 * and the DTOs it nests. A spec file cannot be imported outside the Playwright
 * runner (`@playwright/test` rejects a `test()` call there), and a private
 * constant cannot be checked at all — that is how this family went unguarded.
 */
export const socialAdminOverview = {
  tick: 42,
  online: [
    {
      playerId: "alice",
      displayName: "Alice",
      genosNetworkId: 101,
      tileX: 10,
      tileY: 10,
      buildingNetworkId: 900,
      state: "InVenue",
      // Nullable on PlayerPresenceDto and not rendered by the Social page: the
      // key is here so the presence payload is the DTO's shape, not a subset.
      appearance: null,
      lastSeenTick: 42
    }
  ],
  venues: [
    {
      venueNetworkId: 900,
      name: "Central Cafe",
      kind: "Cafe",
      occupancy: 1,
      capacity: 8,
      isOpen: true,
      isClosed: false
    }
  ],
  reports: [
    {
      id: "11111111-1111-1111-1111-111111111111",
      reporterPlayerId: "bob",
      targetPlayerId: "alice",
      reason: "Harassment",
      messageId: null,
      evidence: "evidenced message",
      createdTick: 40,
      status: "Open"
    }
  ],
  edges: [
    {
      fromPlayerId: "alice",
      toPlayerId: "bob",
      kind: "Friend",
      sinceTick: 1,
      source: "Request"
    }
  ],
  requests: [
    {
      id: "22222222-2222-2222-2222-222222222222",
      fromPlayerId: "carol",
      toPlayerId: "alice",
      kind: "Friend",
      status: "Pending",
      createdTick: 30,
      expiresTick: 130
    }
  ],
  partnershipInvitations: [
    {
      id: "33333333-3333-3333-3333-333333333333",
      fromPlayerId: "alice",
      toPlayerId: "bob",
      kind: "Cohabitation",
      status: "Pending",
      createdTick: 35,
      expiresTick: 135
    }
  ],
  moderationActions: [
    {
      id: "44444444-4444-4444-4444-444444444444",
      reportId: "11111111-1111-1111-1111-111111111111",
      reversesActionId: null,
      moderatorId: "admin-1",
      targetPlayerId: "alice",
      counterpartyPlayerId: "bob",
      kind: "Warn",
      durationTicks: 0,
      createdTick: 41,
      endsTick: null,
      reason: "first warning",
      evidence: "evidenced message",
      messageId: null,
      venueNetworkId: null
    }
  ],
  privacy: [
    {
      playerId: "alice",
      showDisplayName: true,
      allowNearbyForNonFriends: false,
      friendsOnlyMessages: true
    }
  ],
  chatRetention: {
    retainedMessages: 12,
    deletedMessages: 1,
    oldestRetained: "2026-01-01T00:00:00+00:00",
    checkedAt: "2026-01-02T00:00:00+00:00",
    retentionDays: 30
  }
};
