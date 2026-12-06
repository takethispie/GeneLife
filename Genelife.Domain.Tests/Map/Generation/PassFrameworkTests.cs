using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// The pass framework's own contracts, asserted without building a world: a chunk
/// buffer refuses a write outside its chunk, and a pipeline refuses pass ids that
/// are not strictly ascending, two writers for one layer, or an empty pass list.
///
/// <para>
/// The world-rendering tests that used to live here (the pinned 256×256 pipeline
/// digest, the 256² legacy-frontage check, chunk-size and pass-order determinism,
/// the own-chunk failure at the write, and the 8² shared-layer run) are gone with
/// the map-generating coverage; what is left is the part of the framework that is
/// decided by the pass list and the buffer bounds alone.
/// </para>
/// </summary>
public class PassFrameworkTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_buffer_rejects_a_write_outside_the_chunk()
    {
        var buffer = new ChunkBuffer(LayerIds.Tiles, new MapBounds(0, 0, 31, 31));

        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[32, 0] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[-1, 0] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[0, 32] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[0, -1] = 1);

        // The corner is inside; this must not throw.
        buffer[31, 31] = 1;
        Assert.Equal(1, buffer[31, 31]);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_out_of_order_pass_ids()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new PassPipeline([new RecordingPass(new PassId(9), LayerIds.Tiles), new RecordingPass(new PassId(3), new LayerId(2))]));

        Assert.Contains("strictly ascending", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_two_writers_for_one_layer()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new PassPipeline([new RecordingPass(new PassId(3), LayerIds.Tiles), new RecordingPass(new PassId(9), LayerIds.Tiles)]));

        Assert.Contains("more than one writer", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_an_empty_pass_list()
    {
        Assert.Throws<ArgumentException>(() => new PassPipeline([]));
    }

    /// <summary>A well-behaved pass that records what the pipeline did, used for contract assertions.</summary>
    public sealed class RecordingPass : IChunkPass
    {
        private readonly byte fill;
        private readonly LayerId? readLayer;

        public RecordingPass(PassId id, LayerId output, byte fill = 1, LayerId? readLayer = null)
        {
            Id = id;
            Output = output;
            this.fill = fill;
            this.readLayer = readLayer;
        }

        public PassId Id { get; }
        public int Version => 1;
        public int ReadRadius => 0;
        public LayerId Output { get; }
        public bool Executed { get; private set; }
        public bool ReadSucceeded { get; private set; }

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var dst = layers.GetOrAdd(Output);
            dst.Fill(fill);
            Executed = true;

            if (readLayer is { } layer)
            {
                var source = layers.Read(layer);
                ReadSucceeded = source[0, 0] == 7;
            }
        }
    }
}
