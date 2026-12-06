namespace Genelife.Api.Persistence;

/// <summary>
/// A saved world's tile plane did not verify. <b>Refusal, not repair</b> (P1,
/// <c>docs/plans/event-sourced-world-state.md</c> §5): the plane is the save's terrain, so a missing
/// plane, a payload whose digest moved, a plane of the wrong dimensions or a plane from another world
/// identity each <b>refuse the save</b> — nothing is regenerated and filled in, and nothing is silently
/// reset. A slow boot is a bad day; a boot that invents a different world is a bug.
/// </summary>
public sealed class MapPlaneRefusedException : InvalidOperationException
{
    /// <summary>The check that failed, as the message names it.</summary>
    public string Check { get; }

    private MapPlaneRefusedException(string check, string message) : base(message) => Check = check;

    /// <summary>
    /// The operator's action, appended to every refusal: this path only refuses, and the reset is a separate
    /// explicit action that names the thing that exists (§5.1). There is no migration and no repair.
    /// </summary>
    private const string Action =
        "The save is refused and no world was started. There is no regeneration and no migration and this " +
        "path never resets anything: to start a new world from an empty store, run the world-store reset — " +
        "`dotnet run --project Genelife.API -- --reset-world-store` drops and re-provisions every document, " +
        "every event and every table of this store — or, with the API running, POST /api/map/create with " +
        "{ \"confirm\": true }.";

    /// <summary><b>Missing</b> — the save points at a plane, and the table holds no row for it.</summary>
    public static MapPlaneRefusedException Missing(MapPlaneReference reference) => new(
        "missing plane",
        $"The saved world points at its tile plane ({reference.Identity.Describe()}) but no stored plane " +
        $"row claims that spec hash. A save without its plane is not a save: the 16 000² plane is " +
        $"{reference.DescribeDimensions()} of stored terrain, not something boot may rebuild. {Action}");

    /// <summary>
    /// <b>Missing pointer</b> — the snapshot row itself carries no plane reference. A schema-21 save
    /// always writes one, so this is a payload that was altered or written by something else.
    /// </summary>
    public static MapPlaneRefusedException MissingPointer(string specHash) => new(
        "missing plane reference",
        $"The saved world (spec hash {specHash}) carries no plane reference (map.plane is null). A save " +
        "at the current snapshot schema always carries one, so this payload was not written by this " +
        $"build. {Action}");

    /// <summary>
    /// <b>Wrong identity</b> — a row claims this spec hash but was made by another generator version or
    /// pass manifest, i.e. it is another world's plane under the same spec.
    /// </summary>
    public static MapPlaneRefusedException WrongIdentity(
        MapPlaneReference expected,
        IReadOnlyList<MapPlaneIdentity> found) => new(
        "wrong plane identity",
        $"The saved world's plane identity is {expected.Identity.Describe()}, but the stored plane(s) " +
        $"claiming that spec hash are {string.Join("; ", found.Select(identity => identity.Describe()))}. " +
        "A plane from another world identity is a different world's terrain and is never loaded under " +
        $"this one's name. {Action}");

    /// <summary>
    /// <b>Wrong dimensions</b> — the payload's header describes another extent than the save's world.
    /// </summary>
    public static MapPlaneRefusedException WrongDimensions(
        MapPlaneReference expected,
        string found) => new(
        "wrong plane dimensions",
        $"The saved world is {expected.DescribeDimensions()}, but its stored plane is {found}. A plane " +
        $"that does not cover the save's extent cannot be its terrain — no part of it is trimmed, padded " +
        $"or re-cut to fit. {Action}");

    /// <summary>
    /// <b>Bad digest</b> — the payload no longer hashes to the digest the save recorded for it.
    /// </summary>
    public static MapPlaneRefusedException BadDigest(
        MapPlaneReference expected,
        string found) => new(
        "plane digest mismatch",
        $"The saved world's plane payload hashes to {found}, but the save recorded " +
        $"{expected.Digest} for {expected.Identity.Describe()}. The stored plane is not the plane that was " +
        $"written (truncated, spliced or overwritten), and a corrupt plane is never served as terrain. {Action}");

    /// <summary>
    /// <b>Unknown encoding</b> — the payload's encoding version is not one this build reads. The encoding
    /// version is its own field so it can move independently of the snapshot schema; a build that does
    /// not know it must refuse rather than guess.
    /// </summary>
    public static MapPlaneRefusedException UnknownEncoding(int found, int current) => new(
        "plane encoding version",
        $"The stored plane is encoded at version {found}; this build reads version {current} and does not " +
        $"convert plane payloads. {Action}");
}
