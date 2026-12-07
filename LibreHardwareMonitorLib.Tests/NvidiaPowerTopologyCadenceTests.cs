using LibreHardwareMonitor.Hardware.Gpu;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public class NvidiaPowerTopologyCadenceTests
{
    [Fact]
    public void Reads_on_the_first_update_then_once_per_interval()
    {
        long? last = null;

        Assert.True(NvidiaGpu.PowerTopologyDue(ref last, 1_000));
        Assert.False(NvidiaGpu.PowerTopologyDue(ref last, 1_990));
        Assert.False(NvidiaGpu.PowerTopologyDue(ref last, 1_000 + NvidiaGpu.PowerTopologyIntervalMs - 1));
        Assert.True(NvidiaGpu.PowerTopologyDue(ref last, 1_000 + NvidiaGpu.PowerTopologyIntervalMs));
        Assert.Equal(1_000 + NvidiaGpu.PowerTopologyIntervalMs, last);
    }

    [Fact]
    public void A_negative_tick_count_still_reads_first()
    {
        long? last = null;

        Assert.True(NvidiaGpu.PowerTopologyDue(ref last, -5_000));
        Assert.False(NvidiaGpu.PowerTopologyDue(ref last, -1_000));
    }
}
