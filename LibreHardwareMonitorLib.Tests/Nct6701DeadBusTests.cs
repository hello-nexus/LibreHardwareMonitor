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

    [Fact]
    public void Dead_then_live_without_a_repair_flags_a_control_replay()
    {
        var tally = new DeadSweepTally();
        tally.Begin();
        tally.Record(0xFF);
        tally.End();
        Assert.False(tally.ReplayNeeded);

        tally.Begin();
        tally.Record(0x5C);
        tally.End();

        Assert.True(tally.ReplayNeeded);
        tally.ClearReplay();
        Assert.False(tally.ReplayNeeded);
    }

    [Fact]
    public void A_chip_that_stays_live_never_flags_a_replay()
    {
        var tally = new DeadSweepTally();
        for (int i = 0; i < 3; i++)
        {
            tally.Begin();
            tally.Record(0x5C);
            tally.End();
        }

        Assert.False(tally.ReplayNeeded);
    }

    [Fact]
    public void Reset_after_a_repair_and_a_dropped_write_both_flag_a_replay()
    {
        var repaired = new DeadSweepTally();
        repaired.Begin();
        repaired.Record(0xFF);
        repaired.End();
        repaired.Reset();
        Assert.True(repaired.ReplayNeeded);

        var dropped = new DeadSweepTally();
        dropped.RequestReplay();
        Assert.True(dropped.ReplayNeeded);
    }

    [Theory]
    [InlineData(0xFF, false, false)]
    [InlineData(0xFF, true, true)]
    [InlineData(0x00, false, true)]
    [InlineData(0x10, true, true)]
    public void A_mode_register_reading_idle_is_refused_only_when_the_rest_of_the_chip_is_idle_too(byte mode, bool otherRegistersAnswer, bool capturable)
    {
        Assert.Equal(capturable, Nct677X.IsCapturableDefaultMode(mode, otherRegistersAnswer));
    }
}
