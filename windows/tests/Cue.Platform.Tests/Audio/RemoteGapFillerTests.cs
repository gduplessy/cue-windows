using Cue.Platform.Windows.Audio;

namespace Cue.Platform.Tests.Audio;

public class RemoteGapFillerTests
{
    private const long Start = 1_000_000_000; // arbitrary QPC origin (100 ns units)
    private const long PacketTicks = 100_000; // 10 ms
    private const int PacketFrames = 480;

    [Fact]
    public void NoFillForContiguousPackets()
    {
        var filler = new RemoteGapFiller(Start);
        var inserted = 0;
        for (var i = 0; i < 500; i++)
        {
            inserted += filler.OnPacket(Start + (i * PacketTicks), PacketFrames);
        }

        Assert.Equal(0, inserted);
        Assert.Equal(Start + (500 * PacketTicks), filler.ExpectedPosition);
    }

    [Fact]
    public void FillsQpcGapWithZeros()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(0, filler.OnPacket(Start, PacketFrames));

        // A 0.8 s jump before the next packet (spike row-6 shortfall).
        var next = Start + PacketTicks + 8_000_000;
        Assert.Equal(38_400, filler.OnPacket(next, PacketFrames));
        Assert.Equal(0, filler.OnPacket(next + PacketTicks, PacketFrames));
        Assert.Equal(38_400, filler.TotalFilledFrames);
    }

    [Fact]
    public void FillsOnWaitTimeout()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(0, filler.OnPacket(Start, PacketFrames));

        // No packets for 100 ms after the last packet ended.
        Assert.Equal(4_800, filler.OnWaitTimeout(Start + PacketTicks + 1_000_000));
        Assert.Equal(Start + PacketTicks + 1_000_000, filler.ExpectedPosition);

        // The next packet lands right where the fill ended: no double fill.
        Assert.Equal(0, filler.OnPacket(Start + PacketTicks + 1_000_000, PacketFrames));
    }

    [Fact]
    public void FillsOnWaitTimeoutBeforeAnyPacket()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(4_800, filler.OnWaitTimeout(Start + 1_000_000));
    }

    [Fact]
    public void CapsSingleFillAtFiveSeconds()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(0, filler.OnPacket(Start, PacketFrames));
        Assert.Equal(5 * 48_000, filler.OnPacket(Start + PacketTicks + (60 * RemoteGapFiller.TicksPerSecond), PacketFrames));

        var other = new RemoteGapFiller(Start);
        Assert.Equal(5 * 48_000, other.OnWaitTimeout(Start + (30 * RemoteGapFiller.TicksPerSecond)));
    }

    [Fact]
    public void ResetsAfterReactivation()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(0, filler.OnPacket(Start, PacketFrames));
        filler.ResetAfterReactivation();

        // First packet of the new client 2 s later: the re-activation gap is filled once...
        var first = Start + PacketTicks + (2 * RemoteGapFiller.TicksPerSecond);
        Assert.Equal(96_000, filler.OnPacket(first, PacketFrames));

        // ...and contiguous packets afterwards fill nothing.
        Assert.Equal(0, filler.OnPacket(first + PacketTicks, PacketFrames));
        Assert.Equal(0, filler.OnPacket(first + (2 * PacketTicks), PacketFrames));
    }

    [Fact]
    public void OverlapAfterTimeoutFillReanchorsWithoutFill()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(4_800, filler.OnWaitTimeout(Start + 1_000_000));

        // Packet stamped 20 ms before the filled position (engine latency): no fill, re-anchor to the packet.
        var late = Start + 800_000;
        Assert.Equal(0, filler.OnPacket(late, PacketFrames));
        Assert.Equal(late + PacketTicks, filler.ExpectedPosition);
    }

    [Fact]
    public void TimestampErrorPacketsCountAsContiguous()
    {
        var filler = new RemoteGapFiller(Start);
        Assert.Equal(0, filler.OnPacket(Start, PacketFrames));
        Assert.Equal(0, filler.OnPacket(0, PacketFrames, timestampReliable: false));
        Assert.Equal(Start + (2 * PacketTicks), filler.ExpectedPosition);
    }
}
