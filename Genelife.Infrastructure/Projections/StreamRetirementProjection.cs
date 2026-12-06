using JasperFx.Events;
using Marten.Events.Aggregation;

namespace Genelife.Api.Projections;

/// <summary>
/// The aggregate a retired stream folds into (P3, <c>docs/plans/event-sourced-world-state.md</c> §4).
///
/// <para>
/// <b>It is a marker, not the state.</b> The state of every aggregate stream is already in a projection
/// document — the loader reads documents and never reconstitutes a stream — so a fold that rebuilt the
/// aggregate would be a second copy of a document that exists, produced by a second implementation of the
/// same projection. What this type records instead is the one fact the compaction mechanism needs and the
/// documents cannot express: that the events through <see cref="RetiredThroughVersion"/> are no longer in
/// the stream, because their state is durable in that document — or, for the streams that have no document
/// (§4.0a: the pre-P1b per-type streams, and an entity's stream after the terminal fact deleted its
/// document), because nothing reads a stream at all: the loader reads documents, so that history is history
/// nobody can load.
/// </para>
///
/// <para>
/// <b>Why the retirement needs an aggregate at all.</b> Marten 9.62 exposes no way to stamp a stream's
/// compaction watermark without one: <c>RecordCompactionWatermarkOperation</c> is internal, and
/// <c>CompactStreamAsync&lt;T&gt;</c> folds the covered events into a <c>Compacted&lt;T&gt;</c> through a
/// registered aggregation and refuses to proceed when there is no usable fold (it would otherwise delete
/// the events it could not fold). This type is that fold, and it is the smallest one that is honest: one
/// row of a few dozen bytes per stream, in place of the history the pass retires.
/// </para>
/// </summary>
/// <param name="Id">The stream this marker stands for.</param>
/// <param name="RetiredThroughVersion">
/// The stream version the retired events ended at. It is the version of the last event folded into the
/// marker, which is the same number Marten stamps as the stream's compaction watermark.
/// </param>
public sealed record StreamRetirement(Guid Id, long RetiredThroughVersion);

/// <summary>
/// The fold <c>CompactStreamAsync&lt;T&gt;</c> resolves for <see cref="StreamRetirement"/>: one arm for
/// every event, because a stream is being retired rather than summarised, and every event type can be the
/// first or the last of a stream.
///
/// <para>
/// <b>Registered <see cref="JasperFx.Events.Projections.ProjectionLifecycle.Live"/> and it must stay
/// that way.</b> A live projection is a fold and nothing else — it is never executed inline or in the
/// async daemon, so it writes no document and subscribes to nothing; Marten also skips schema generation
/// for its aggregate, so no <c>mt_doc_</c> table is created for it. Registering it any other way would
/// make it a projection that runs on every event, which is exactly the second copy of state this design
/// avoids.
/// </para>
/// </summary>
public sealed class StreamRetirementProjection : SingleStreamProjection<StreamRetirement, Guid>
{
    /// <summary>
    /// Folds any event into the marker. Overriding <c>Evolve</c> is what makes the fold total: the
    /// conventional <c>Create</c>/<c>Apply</c> form needs an arm per event type and silently leaves the
    /// aggregate null for an event it has no arm for, and a null aggregate is a stream Marten refuses to
    /// compact.
    /// </summary>
    public override StreamRetirement? Evolve(StreamRetirement? snapshot, Guid id, IEvent e) =>
        new(id, e.Version);
}
