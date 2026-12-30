using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Memory;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

/// <summary>
/// On a bus that answers, the stuck check only adds reads of register 0 in front of the usual scan and changes
/// nothing after it, through temperature reads, the shutdown stop and close.
/// </summary>
[Collection("SmbusAccessGuard")]
public class HealthyBusTraceTests : IDisposable
{
    private readonly NullSettings _settings = new();

    public HealthyBusTraceTests()
    {
        SmbusAccessGuard.TestHandle = null;
        MemoryGroup.DetectionStopped = false;
        SmbusHealth.MarkStuck(null);
    }

    public void Dispose()
    {
        MemoryGroup.DetectionStopped = false;
        SmbusHealth.MarkStuck(null);
    }

    public static TheoryData<string> Sticks => new() { "ddr5", "ddr4" };

    // A stick at 0x50 answers the first read; any other address leaves 0x50 empty, so the first pass makes every check read and logs them.
    public static TheoryData<string, byte> SticksAt => new()
    {
        { "ddr5", 0x50 },
        { "ddr4", 0x50 },
        { "ddr5", 0x52 },
        { "ddr4", 0x51 },
    };

    [Theory]
    [MemberData(nameof(SticksAt))]
    public void A_healthy_i801_bus_with_a_stick_is_scanned_after_read_only_probes(string stick, byte address)
    {
        Run nonI801 = RunLifetime(stick, i801: false, address);
        Run i801 = RunLifetime(stick, i801: true, address);

        int probes = address == 0x50 ? 1 : StuckBusCheck.Rounds * 8;
        Assert.All(i801.Detect.Take(probes), line => Assert.Matches("^5[0-7] read cmd 00 size 2 data 00/0000 -> ", line));
        Assert.Equal(nonI801.Detect, i801.Detect.Skip(probes));
        Assert.Equal(nonI801.Update, i801.Update);
        Assert.Equal(nonI801.Shutdown, i801.Shutdown);
        Assert.NotEmpty(nonI801.Update);
        Assert.Empty(i801.Shutdown);

        Assert.Equal(1, i801.Added);
        Assert.Equal(nonI801.Added, i801.Added);
        Assert.False(i801.Stuck);
        Assert.False(i801.Recovered);
        Assert.Empty(nonI801.Log);
        if (address == 0x50)
            Assert.Empty(i801.Log);
        else
            Assert.StartsWith("[lhm] RAM bus check, not stuck (address/ms): ", Assert.Single(i801.Log));
    }

    [Theory]
    [MemberData(nameof(Sticks))]
    public void Shutdown_stops_detection_without_a_transfer_on_a_healthy_bus(string stick)
    {
        foreach (bool i801 in new[] { true, false })
        {
            Run run = RunLifetime(stick, i801);
            Assert.True(run.StopReturned, $"i801={i801}");
            Assert.Empty(run.Shutdown);
            Assert.False(SmbusHealth.Stuck);
            MemoryGroup.DetectionStopped = false;
        }
    }

    private sealed record Run(List<string> Detect, List<string> Update, List<string> Shutdown, int Added, bool Stuck, bool Recovered, bool StopReturned, string[] Log);

    private Run RunLifetime(string stick, bool i801, byte address = 0x50)
    {
        MemoryGroup.DetectionStopped = false;
        SMBusInterface inner = stick == "ddr5" ? SpdPageResetTests.Ddr5Bus(address) : SpdPageResetTests.Ddr4Bus(address);
        var bus = new TraceBus(inner);
        List<MemoryGroup.PendingSlot> slots = [];
        for (byte slot = 0x50; slot <= 0x57; slot++)
            slots.Add(new MemoryGroup.PendingSlot(bus, slot));

        var group = new MemoryGroup(_settings, slots, isI801: _ => i801);
        List<IHardware> added = [];
        group.HardwareAdded += added.Add;
        bool recovered = false;
        void OnRecovered() => recovered = true;
        SmbusHealth.Recovered += OnRecovered;

        var errors = new StringWriter();
        TextWriter before = Console.Error;
        Console.SetError(errors);
        bool stopReturned;
        bool stuck;
        List<string> detect, update;
        try
        {
            group.TryAddDimms(_settings);
            stuck = group.Stuck;
            detect = bus.Take();

            foreach (IHardware hardware in added)
                hardware.Update();
            update = bus.Take();

            stopReturned = SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(5));
            group.Close();
        }
        finally
        {
            Console.SetError(before);
            SmbusHealth.Recovered -= OnRecovered;
        }

        return new Run(detect, update, bus.Take(), added.Count, stuck, recovered, stopReturned,
                       errors.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Forwards to another bus and records every transfer with what went in and what came back.</summary>
    private sealed class TraceBus(SMBusInterface inner) : SMBusInterface
    {
        private static readonly MethodInfo SmbusXfer = typeof(SMBusInterface).GetMethod(nameof(I2CSMBusXfer), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo I2cXfer = typeof(SMBusInterface).GetMethod(nameof(I2CXfer), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private List<string> _trace = [];

        public List<string> Take()
        {
            List<string> trace = _trace;
            _trace = [];
            return trace;
        }

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            string sent = Describe(data, size);
            int result = (int)SmbusXfer.Invoke(inner, [addr, read_write, command, size, data])!;
            _trace.Add($"{addr:X2} {(read_write == I2CConstants.I2C_SMBUS_READ ? "read" : "write")} cmd {command:X2} size {size} data {sent} -> {result} {Describe(data, size)}");
            return result;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data)
        {
            int result = (int)I2cXfer.Invoke(inner, [addr, read_write, size, data])!;
            _trace.Add($"{addr:X2} i2c {read_write} size {size} -> {result} {(data == null ? "-" : Convert.ToHexString(data))}");
            return result;
        }

        private static string Describe(SMBusData data, int size)
        {
            if (data == null)
                return "-";

            return size == I2CConstants.I2C_SMBUS_I2C_BLOCK_DATA ? Convert.ToHexString(data.Block) : $"{data.ByteData:X2}/{data.Word:X4}";
        }
    }

    private sealed class NullSettings : ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }
}
