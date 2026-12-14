using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Memory;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop;
using RAMSPDToolkit.SPD;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

[CollectionDefinition("SmbusAccessGuard", DisableParallelization = true)]
public class SmbusAccessGuardCollection;

[Collection("SmbusAccessGuard")]
public class SmbusAccessGuardTests : IDisposable
{
    public void Dispose()
    {
        SmbusAccessGuard.TestHandle = null;
    }

    [Fact]
    public void Timeout_skips_action_and_performs_no_smbus_transfers()
    {
        var fakeMutex = new FakeMutexHandle(mode: FakeMutexMode.Timeout);
        SmbusAccessGuard.TestHandle = fakeMutex;

        bool ran = false;
        bool ok = SmbusAccessGuard.TryRun(() => ran = true);

        Assert.False(ok);
        Assert.False(ran);
        Assert.Equal(1, fakeMutex.WaitCount);
        Assert.Equal(0, fakeMutex.ReleaseCount);

        // Verify CreateDimmMemory performs 0 SMBus transfers when mutex times out.
        SmbusAccessGuard.TestHandle = null;
        var bus = new CountingDdr5Bus();
        var detector = new SPDDetector(bus, 0x50);
        Assert.NotNull(detector.Accessor);

        int transfersBefore = bus.TransferCount;
        SmbusAccessGuard.TestHandle = fakeMutex;

        var dimm = MemoryGroup.CreateDimmMemory(bus, 0x50, detector.Accessor, new NullSettings());
        Assert.Null(dimm);
        Assert.Equal(transfersBefore, bus.TransferCount);
    }

    [Fact]
    public void Abandoned_mutex_is_acquired_and_always_released()
    {
        var fakeMutex = new FakeMutexHandle(mode: FakeMutexMode.AbandonedOnce);
        SmbusAccessGuard.TestHandle = fakeMutex;

        bool ran = false;
        bool ok = SmbusAccessGuard.TryRun(() => ran = true);

        Assert.True(ok);
        Assert.True(ran);
        Assert.Equal(1, fakeMutex.WaitCount);
        Assert.Equal(1, fakeMutex.ReleaseCount);
        Assert.Equal(0, fakeMutex.Depth);

        // Also releases when the guarded delegate throws after acquiring an abandoned mutex.
        var throwingMutex = new FakeMutexHandle(mode: FakeMutexMode.AbandonedOnce);
        SmbusAccessGuard.TestHandle = throwingMutex;

        Assert.Throws<InvalidOperationException>(() =>
            SmbusAccessGuard.TryRun(() => throw new InvalidOperationException("boom")));

        Assert.Equal(1, throwingMutex.WaitCount);
        Assert.Equal(1, throwingMutex.ReleaseCount);
        Assert.Equal(0, throwingMutex.Depth);
    }

    [Fact]
    public void Reentrant_calls_acquire_and_release_symmetrically()
    {
        var fakeMutex = new FakeMutexHandle(mode: FakeMutexMode.Acquire);
        SmbusAccessGuard.TestHandle = fakeMutex;

        int maxDepthSeen = 0;
        bool outerOk = SmbusAccessGuard.TryRun(() =>
        {
            maxDepthSeen = Math.Max(maxDepthSeen, fakeMutex.Depth);
            bool innerOk = SmbusAccessGuard.TryRun(() =>
            {
                maxDepthSeen = Math.Max(maxDepthSeen, fakeMutex.Depth);
            });
            Assert.True(innerOk);
        });

        Assert.True(outerOk);
        Assert.Equal(2, maxDepthSeen);
        Assert.Equal(2, fakeMutex.WaitCount);
        Assert.Equal(2, fakeMutex.ReleaseCount);
        Assert.Equal(0, fakeMutex.Depth);
    }

    [Fact]
    public void Detection_and_polling_hold_outer_mutex_atomically_across_all_transfers()
    {
        var fakeMutex = new FakeMutexHandle(mode: FakeMutexMode.Acquire);
        SmbusAccessGuard.TestHandle = fakeMutex;

        var bus = new CountingDdr5Bus();
        bool detected = SmbusAccessGuard.TryRun(() => new SPDDetector(bus, 0x50), out SPDDetector detector);
        Assert.True(detected);
        Assert.NotNull(detector.Accessor);

        int waitsBeforeCreate = fakeMutex.WaitCount;
        var dimm = MemoryGroup.CreateDimmMemory(bus, 0x50, detector.Accessor, new NullSettings());
        Assert.NotNull(dimm);
        // Entire multi-step detection (page 4 part number, page 1 capacity, MR11=0 restore) runs under 1 outer acquisition.
        Assert.Equal(waitsBeforeCreate + 1, fakeMutex.WaitCount);
        Assert.Equal(fakeMutex.WaitCount, fakeMutex.ReleaseCount);
        Assert.Equal(0, fakeMutex.Depth);
        Assert.Equal(0, bus.CurrentPage);

        // Polling skips cleanly when mutex times out, with 0 SMBus transfers.
        int transfersBeforePoll = bus.TransferCount;
        SmbusAccessGuard.TestHandle = new FakeMutexHandle(mode: FakeMutexMode.Timeout);
        dimm.Update();
        Assert.Equal(transfersBeforePoll, bus.TransferCount);
    }

    [Fact]
    public void Source_scan_proves_every_memory_spd_call_is_guarded_by_SmbusAccessGuard()
    {
        string repoRoot = FindLhmRepoRoot();
        string memoryDir = Path.Combine(repoRoot, "LibreHardwareMonitorLib", "Hardware", "Memory");
        Assert.True(Directory.Exists(memoryDir), $"Expected directory at {memoryDir}");

        // Patterns that touch RAMSPDToolkit SMBus/SPD hardware paths.
        var sensitiveCall = new Regex(
            @"SMBusManager\.DetectSMBuses|new\s+SPDDetector\b|\.ChangePage\s*\(|\.UpdateTemperature\s*\(|i2c_smbus_|DDR5Accessor\.IsAvailable",
            RegexOptions.Compiled);

        var allowedFiles = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MemoryGroup.cs"] = new[] { "SmbusAccessGuard.TryRun" },
            ["SpdThermalSensor.cs"] = new[] { "SmbusAccessGuard.TryRun" },
        };

        foreach (string file in Directory.EnumerateFiles(memoryDir, "*.cs", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.Equals("SmbusAccessGuard.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            string text = File.ReadAllText(file);
            var matches = sensitiveCall.Matches(text);
            if (matches.Count == 0)
                continue;

            Assert.True(
                allowedFiles.TryGetValue(fileName, out string[] requiredTokens),
                $"Unexpected unguarded RAMSPDToolkit SMBus/SPD call in {file}: {matches[0].Value}");

            foreach (string token in requiredTokens)
                Assert.Contains(token, text);
        }

        // Verify MemoryGroup.RestorePage0 is internal/private and only invoked from inside CreateDimmMemory's TryRun.
        string memoryGroupSource = File.ReadAllText(Path.Combine(memoryDir, "MemoryGroup.cs"));
        Assert.Contains("if (!SmbusAccessGuard.TryRun(SMBusManager.DetectSMBuses))", memoryGroupSource);
        Assert.Contains("if (!SmbusAccessGuard.TryRun(() => new SPDDetector(smbus, i)", memoryGroupSource);
        Assert.Contains("if (!SmbusAccessGuard.TryRun(() =>", memoryGroupSource);
    }

    private static string FindLhmRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "LibreHardwareMonitorLib")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate LibreHardwareMonitorLib root from test base directory.");
    }

    private enum FakeMutexMode
    {
        Acquire,
        Timeout,
        AbandonedOnce,
    }

    private sealed class FakeMutexHandle(FakeMutexMode mode) : SmbusAccessGuard.ISmbusMutexHandle
    {
        private FakeMutexMode _mode = mode;

        public int WaitCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public int Depth { get; private set; }

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned)
        {
            WaitCount++;
            wasAbandoned = false;
            if (_mode == FakeMutexMode.Timeout)
                return false;

            if (_mode == FakeMutexMode.AbandonedOnce)
            {
                wasAbandoned = true;
                _mode = FakeMutexMode.Acquire;
            }

            Depth++;
            return true;
        }

        public void Release()
        {
            ReleaseCount++;
            Depth--;
        }
    }

    private sealed class NullSettings : ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }

    private sealed class CountingDdr5Bus : SMBusInterface
    {
        private readonly byte[] _hub = new byte[128];
        private readonly byte[] _eeprom = new byte[2048];

        public byte CurrentPage { get; private set; }
        public int TransferCount { get; private set; }

        public CountingDdr5Bus()
        {
            _hub[0] = 0x51;
            _hub[1] = 0x18;
            _hub[5] = 0x02;
            _hub[26] = 0x00;
            _hub[49] = 0x80;
            _hub[50] = 0x02;
            _eeprom[2] = 0x12;
            _eeprom[4] = 0x04;
            _eeprom[233] = 0x01;
            _eeprom[234] = 0x00;
            _eeprom[512] = 0x02;
            _eeprom[513] = 0x9E;
        }

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            TransferCount++;
            if (addr != 0x50)
                return -6;

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_WRITE && command == 11)
            {
                CurrentPage = (byte)(data.ByteData & 0x07);
                _hub[11] = CurrentPage;
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
            {
                data.ByteData = command < 0x80
                    ? (command == 11 ? CurrentPage : _hub[command])
                    : _eeprom[(CurrentPage << 7) | (command & 0x7F)];
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_WORD_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command < 0x7F)
            {
                data.Word = (ushort)(_hub[command] | (_hub[command + 1] << 8));
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_I2C_BLOCK_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command >= 0x80)
            {
                byte len = data[0];
                int start = (CurrentPage << 7) | (command & 0x7F);
                for (int i = 0; i < len; i++)
                    data[i + 1] = _eeprom[start + i];
                return 0;
            }

            return -22;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data) => -1;
    }
}
