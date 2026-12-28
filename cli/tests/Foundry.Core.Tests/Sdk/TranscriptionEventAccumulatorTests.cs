// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class TranscriptionEventAccumulatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Text_RepeatedReadsAfterMaterialization_AllocateZeroBytes(bool isFinal)
    {
        var accumulator = new TranscriptionEventAccumulator();
        var segmentText = new string('x', 2048);
        for (var sequence = 1; sequence <= 16; sequence++)
        {
            accumulator.Add(Identified(segmentText, sequence, isFinal));
        }

        var materialized = accumulator.Text;
        Assert.Equal(32768, materialized.Length);
        Assert.Equal(!isFinal, accumulator.HasUnfinishedSegments);

        const int reads = 64;
        long checksum = 0;
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var read = 0; read < reads; read++)
        {
            var text = accumulator.Text;
            checksum += text.Length + text[0] + text[^1];
        }
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal((long)reads * (materialized.Length + materialized[0] + materialized[^1]), checksum);
        Assert.Equal(0L, allocatedBytes);
    }

    [Fact]
    public void Add_UnchangedPartialBecomesFinal_RetainsMaterializedText()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("hello ", 1, true));
        accumulator.Add(Identified("world", 2, false));
        var materialized = accumulator.Text;
        Assert.Equal("hello world", materialized);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("world", 2, true));
        var finalized = accumulator.Text;

        Assert.Equal("hello world", finalized);
        Assert.False(accumulator.HasUnfinishedSegments);
        Assert.Same(materialized, finalized);
    }

    [Fact]
    public void Add_EarlierSequenceAfterLaterFinals_InsertsInSortedOrder()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("middle ", 20, true));
        accumulator.Add(Identified("last", 30, true));
        Assert.Equal("middle last", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("first ", 10, false));

        Assert.Equal("first middle last", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("first ", 10, true));

        Assert.Equal("first middle last", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Add_EarlierPartialRevisionsWithLaterFinals_ReplaceOnlyEarlierText()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("a ", 1, false));
        accumulator.Add(Identified("middle ", 2, true));
        accumulator.Add(Identified("last", 3, true));
        Assert.Equal("a middle last", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("a much longer beginning ", 1, false));

        Assert.Equal("a much longer beginning middle last", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("short ", 1, false));

        Assert.Equal("short middle last", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("first ", 1, true));

        Assert.Equal("first middle last", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Add_KnownSegmentIdWithChangedSequence_PreservesIdentityAndIgnoresDuplicateFinal()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("hel", 1, false));
        accumulator.Add(Identified("world", 2, true));
        Assert.Equal("helworld", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(new TranscriptionEvent
        {
            Text = "hello ",
            IsFinal = true,
            SegmentId = "segment:1",
            Sequence = 30,
        });
        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(new TranscriptionEvent
        {
            Text = "ignored",
            IsFinal = true,
            SegmentId = "segment:1",
            Sequence = 40,
        });

        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Add_InterleavedEarlierRevision_PreservesCurrentTail()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("hel", 1, false));
        accumulator.Add(Identified("wor", 2, false));
        Assert.Equal("helwor", accumulator.Text);

        accumulator.Add(Identified("hello ", 1, false));
        accumulator.Add(Identified("world", 2, true));

        Assert.Equal("hello world", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("hello ", 1, true));
        accumulator.Add(Identified("ignored", 2, true));

        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Reset_ReusedSegmentIdWithNewSequence_PreservesNewOrder()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(new TranscriptionEvent { Text = "old", SegmentId = "reused", Sequence = 100, IsFinal = true });
        Assert.Equal("old", accumulator.Text);
        accumulator.Reset();

        accumulator.Add(new TranscriptionEvent { Text = "first ", SegmentId = "reused", Sequence = 1, IsFinal = true });
        accumulator.Add(Identified("second", 2, true));

        Assert.Equal("first second", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Add_AggregateOverridesMaterializedTextAndUnfinishedState()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Identified("done ", 1, true));
        accumulator.Add(Identified("pending", 2, false));
        Assert.Equal("done pending", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(new TranscriptionEvent { Text = "  authoritative transcript  ", IsAggregate = true });

        Assert.Equal("authoritative transcript", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("ignored", 2, true));
        accumulator.Add(Identified("also ignored", 3, false));

        Assert.Equal("authoritative transcript", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(new TranscriptionEvent { Text = " replacement aggregate ", IsAggregate = true });

        Assert.Equal("replacement aggregate", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Reset();

        Assert.Equal(string.Empty, accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("new partial", 1, false));

        Assert.Equal("new partial", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Reset_ClearsMaterializedSegmentsIdentitiesAndUnfinishedState()
    {
        var accumulator = new TranscriptionEventAccumulator();
        var legacyFinal = Final("legacy ", 0, 1);
        accumulator.Add(Identified("done ", 10, true));
        accumulator.Add(Identified("pending ", 1, false));
        accumulator.Add(legacyFinal);
        Assert.Equal("pending done legacy ", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Reset();

        Assert.Equal(string.Empty, accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);

        accumulator.Add(Identified("fresh ", 1, true));
        accumulator.Add(legacyFinal);
        accumulator.Add(new TranscriptionEvent { Text = "pending", IsFinal = false });

        Assert.Equal("fresh legacy pending", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Final("complete", 1, 1));

        Assert.Equal("fresh legacy complete", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Add_LegacyRepeatedFinal_DoesNotConsumeNextPartial()
    {
        var accumulator = new TranscriptionEventAccumulator();
        var first = Final("hello ", 0, 1);
        accumulator.Add(new TranscriptionEvent { Text = "hel", IsFinal = false });
        accumulator.Add(first);
        accumulator.Add(new TranscriptionEvent { Text = "wor", IsFinal = false });
        accumulator.Add(first);

        Assert.Equal("hello wor", accumulator.Text);
        Assert.True(accumulator.HasUnfinishedSegments);

        accumulator.Add(Final("world", 1, 1));
        accumulator.Add(first);

        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Theory]
    [InlineData(0d, 1d)]
    [InlineData(0d, null)]
    public void Add_LegacyRepeatedFinal_WithOffset_IsIgnored(double? offset, double? duration)
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Final("yes ", offset, duration));
        accumulator.Add(Final("yes ", offset, duration));

        Assert.Equal("yes ", accumulator.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Add_LegacyDurationOnlyFinals_PreserveRepeatedSpeech(bool includePartial)
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Final("yes ", null, 0.5));
        if (includePartial)
        {
            accumulator.Add(new TranscriptionEvent { Text = "ye", IsFinal = false });
        }
        accumulator.Add(Final("yes ", null, 0.5));

        Assert.Equal("yes yes ", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Theory]
    [InlineData("yes ", 1, 1)]
    [InlineData("yes ", 0, 2)]
    [InlineData("no ", 0, 1)]
    public void Add_LegacyDistinctFinal_IsPreserved(string text, double offset, double duration)
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Final("yes ", 0, 1));
        accumulator.Add(Final(text, offset, duration));

        Assert.Equal("yes " + text, accumulator.Text);
    }

    [Fact]
    public void Add_UntimedLegacyFinals_AreNotDeduplicatedByText()
    {
        var accumulator = new TranscriptionEventAccumulator();
        accumulator.Add(Final("yes ", null, null));
        accumulator.Add(Final("yes ", null, null));

        Assert.Equal("yes yes ", accumulator.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Add_IdentifiedFinals_DoNotUseLegacyTimingFallback(bool useSegmentId)
    {
        var accumulator = new TranscriptionEventAccumulator();
        for (var i = 1; i <= 2; i++)
        {
            accumulator.Add(new TranscriptionEvent
            {
                Text = "yes ",
                IsFinal = true,
                OffsetSeconds = 0,
                DurationSeconds = 1,
                SegmentId = useSegmentId ? $"segment:{i}" : null,
                Sequence = useSegmentId ? null : i,
            });
        }

        Assert.Equal("yes yes ", accumulator.Text);
    }

    [Fact]
    public void Reset_ClearsLegacyFinalIdentities()
    {
        var accumulator = new TranscriptionEventAccumulator();
        var final = Final("hello", 0, 1);
        accumulator.Add(final);
        accumulator.Reset();
        accumulator.Add(final);

        Assert.Equal("hello", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    private static TranscriptionEvent Identified(string text, long sequence, bool isFinal) => new()
    {
        Text = text,
        IsFinal = isFinal,
        SegmentId = $"segment:{sequence}",
        Sequence = sequence,
    };

    private static TranscriptionEvent Final(string text, double? offset, double? duration) => new()
    {
        Text = text,
        IsFinal = true,
        OffsetSeconds = offset,
        DurationSeconds = duration,
    };
}
