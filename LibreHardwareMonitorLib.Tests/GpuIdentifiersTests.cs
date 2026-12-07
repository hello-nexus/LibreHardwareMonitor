using System.Collections.Generic;
using LibreHardwareMonitor.Hardware.Gpu;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public class GpuIdentifiersTests
{
    [Fact]
    public void Identical_cards_get_distinct_ids_and_the_first_keeps_the_bare_one()
    {
        HashSet<string> taken = new();

        Assert.Equal("0xE211", GpuIdentifiers.Unique("0xE211", taken));
        Assert.Equal("0xE211-2", GpuIdentifiers.Unique("0xE211", taken));
        Assert.Equal("0xE20B", GpuIdentifiers.Unique("0xE20B", taken));
        Assert.Equal("0xE211-3", GpuIdentifiers.Unique("0xE211", taken));
    }

    [Fact]
    public void A_rescan_never_reuses_an_index_a_live_gpu_holds()
    {
        // Two GPUs held 0 and 1; GPU 0 dropped and came back with a new handle while GPU 1 stayed.
        Assert.Equal(0, GpuIdentifiers.FreeIndex(new[] { 1 }));
        // GPU 0 kept its handle and a new one enumerated ahead of it at NVAPI position 0.
        Assert.Equal(1, GpuIdentifiers.FreeIndex(new[] { 0 }));
        Assert.Equal(2, GpuIdentifiers.FreeIndex(new[] { 0, 1 }));
        Assert.Equal(0, GpuIdentifiers.FreeIndex(new int[0]));
    }
}
