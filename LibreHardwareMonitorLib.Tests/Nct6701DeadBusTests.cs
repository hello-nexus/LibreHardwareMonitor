using LibreHardwareMonitor.Hardware.Motherboard.Lpc;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public class Nct6701DeadBusTests
{
    [Theory]
    [InlineData(0x00)]
    [InlineData(0xA0)]
    [InlineData(0x7E)]
    [InlineData(0x7F)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public void Decode_treats_idle_and_marker_values_as_missing(byte raw)
    {
        Assert.Null(Nct677X.DecodeNct6701Temperature(raw));
    }

    [Theory]
    [InlineData(0x01, 1f)]
    [InlineData(0x2D, 45f)]
    [InlineData(0x7D, 125f)]
    [InlineData(0xFE, -2f)]
    [InlineData(0x81, -127f)]
    public void Decode_keeps_real_readings(byte raw, float expected)
    {
        Assert.Equal(expected, Nct677X.DecodeNct6701Temperature(raw));
    }

    [Fact]
    public void Sweep_of_only_0xFF_reads_is_dead()
    {
        var tally = new DeadSweepTally();
        tally.Begin();
        for (int i = 0; i < 20; i++)
            tally.Record(0xFF);

        Assert.True(tally.End());
        Assert.Equal(1, tally.Consecutive);
    }

    [Fact]
    public void One_live_read_makes_the_sweep_healthy_and_clears_the_count()
    {
        var tally = new DeadSweepTally();
        for (int sweep = 0; sweep < 2; sweep++)
        {
            tally.Begin();
            tally.Record(0xFF);
            tally.Record(0xFF);
            tally.End();
        }

        Assert.Equal(2, tally.Consecutive);

        tally.Begin();
        tally.Record(0xFF);
        tally.Record(0x5C);
        Assert.False(tally.End());
        Assert.Equal(0, tally.Consecutive);
    }

    [Fact]
    public void Sweep_without_reads_proves_nothing()
    {
        var tally = new DeadSweepTally();
        tally.Begin();

        Assert.False(tally.End());
        Assert.Equal(0, tally.Consecutive);
    }

    [Fact]
    public void Reads_outside_a_sweep_are_not_counted()
    {
        var tally = new DeadSweepTally();
        tally.Record(0xFF);
        tally.Begin();
        tally.Record(0x10);

        Assert.False(tally.End());
    }

    [Fact]
    public void Reset_clears_the_count()
    {
        var tally = new DeadSweepTally();
        tally.Begin();
        tally.Record(0xFF);
        tally.End();

        tally.Reset();

        Assert.Equal(0, tally.Consecutive);
    }
}
