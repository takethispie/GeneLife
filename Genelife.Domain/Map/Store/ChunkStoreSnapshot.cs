namespace Genelife.Map.Store;

/// <summary>
/// The chunk store's <b>entire mutable state</b>, captured for a save
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4).
///
/// <para>
/// <b>This is edits, not tiles.</b> It holds the baked chunks' canonical <see cref="BakedChunkRecord.Bytes"/>
/// and the un-baked journal deltas — the two layers the store already keeps — plus the two revision
/// counters. Nothing here is proportional to the world's area: an untouched world captures as an empty
/// snapshot, and a world with a hole dug in it captures one chunk.
/// </para>
///
/// <para>
/// <b>Capture is canonical.</b> Chunks are ordered by <c>(Cy, Cx)</c>, revisions by <c>(Cy, Cx)</c> and
/// journal segments by first touch, with each segment in append order. Two equal store states therefore
/// produce equal snapshots (byte-equal payloads once encoded), which is what makes "repack and reload
/// equals the pre-save store" a comparison and not a walk.
/// </para>
/// </summary>
public sealed record ChunkStoreSnapshot(
    int EditRevision,
    IReadOnlyList<ChunkRevisionEntry> ChunkRevisions,
    IReadOnlyList<BakedChunkRecord> BakedChunks,
    IReadOnlyList<JournalChunkDeltas> Journal)
{
    /// <summary>The empty state — what a world with no edits captures as.</summary>
    public static readonly ChunkStoreSnapshot Empty = new(
        0,
        Array.Empty<ChunkRevisionEntry>(),
        Array.Empty<BakedChunkRecord>(),
        Array.Empty<JournalChunkDeltas>());

    /// <summary>True when nothing has ever been written to this world.</summary>
    public bool IsEmpty => EditRevision == 0 && BakedChunks.Count == 0 && Journal.Count == 0;
}

/// <summary>One chunk's revision, present in a save only when it is non-zero.</summary>
public readonly record struct ChunkRevisionEntry(ChunkKey Chunk, int Revision);

/// <summary>
/// One baked chunk's canonical <see cref="ChunkRecord.Bytes"/> — the consolidated tiles, already
/// palette-encoded and bit-packed by <see cref="ChunkRecord.Encode"/>. P4 stores these bytes verbatim;
/// it does not invent a second chunk format.
/// </summary>
public sealed record BakedChunkRecord(ChunkKey Chunk, byte[] Bytes);

/// <summary>
/// One chunk's un-baked deltas, in append order. Grouped per chunk because the read path applies a
/// chunk's segment as one unit; the grouping carries no ordering meaning across chunks.
/// </summary>
public sealed record JournalChunkDeltas(ChunkKey Chunk, IReadOnlyList<TileDelta> Deltas);
