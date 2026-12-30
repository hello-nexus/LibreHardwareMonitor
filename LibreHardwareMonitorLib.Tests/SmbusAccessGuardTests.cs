using System;
using System.Collections.Generic;
using System.Threading;
using BlackSharp.Core.Interop.Windows.Mutexes;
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
    public void Detection_and_polling_hold_outer_mutex_atomically_and_report_timeout()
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
        Assert.Equal(waitsBeforeCreate + 1, fakeMutex.WaitCount);
        Assert.Equal(fakeMutex.WaitCount, fakeMutex.ReleaseCount);
        Assert.Equal(0, fakeMutex.Depth);
        Assert.Equal(0, bus.CurrentPage);
        Assert.False(dimm.LastReadTimedOut);

        int transfersBeforePoll = bus.TransferCount;
        SmbusAccessGuard.TestHandle = new FakeMutexHandle(mode: FakeMutexMode.Timeout);
        dimm.Update();
        Assert.Equal(transfersBeforePoll, bus.TransferCount);
        Assert.True(dimm.LastReadTimedOut);

        SmbusAccessGuard.TestHandle = fakeMutex;
        dimm.Update();
        Assert.False(dimm.LastReadTimedOut);
    }

    [Fact]
    public void ProbePendingSlots_retries_only_timed_out_slots_without_reprobing_completed_slots()
    {
        var sequencedMutex = new SequencedMutexHandle(true, true, false, true, true);
        SmbusAccessGuard.TestHandle = sequencedMutex;

        var bus = new CountingDdr5Bus(0x50, 0x51);
        var pending = new List<MemoryGroup.PendingSlot>
        {
            new(bus, 0x50),
            new(bus, 0x51),
        };
        var additions = new List<Hardware>();

        bool firstComplete = MemoryGroup.ProbePendingSlots(pending, new NullSettings(), additions);
        Assert.False(firstComplete);
        Assert.Single(additions);
        Assert.Equal("/memory/dimm/0", additions[0].Identifier.ToString());
        Assert.Single(pending);
        Assert.Equal((byte)0x51, pending[0].Address);

        int slot50TransfersAfterFirstPass = bus.TransfersFor(0x50);

        bool secondComplete = MemoryGroup.ProbePendingSlots(pending, new NullSettings(), additions);
        Assert.True(secondComplete);
        Assert.Empty(pending);
        Assert.Equal(2, additions.Count);
        Assert.Equal("/memory/dimm/1", additions[1].Identifier.ToString());
        Assert.Equal(slot50TransfersAfterFirstPass, bus.TransfersFor(0x50));
        Assert.Equal(0, bus.CurrentPageFor(0x50));
        Assert.Equal(0, bus.CurrentPageFor(0x51));
    }

    [Fact]
    public void TryAddDimms_zero_dimms_with_virtual_and_total_memory_returns_incomplete_and_retries()
    {
        var fakeMutex = new FakeMutexHandle(FakeMutexMode.Acquire);
        SmbusAccessGuard.TestHandle = fakeMutex;

        var settings = new NullSettings();
        var bus = new CountingDdr5Bus(0x50) { FailAllTransfers = true };
        var group = new MemoryGroup(settings, [new MemoryGroup.PendingSlot(bus, 0x50)]);

        Assert.Equal(2, group.Hardware.Count);
        Assert.False(group.TryAddDimms(settings));
        Assert.False(group.HadLockTimeout);
        Assert.Contains("no DIMMs detected after retries", MemoryGroup.FormatRetryExhaustedLog(group.HadLockTimeout));
        Assert.Equal(2, group.Hardware.Count);

        bus.FailAllTransfers = false;
        Assert.True(group.TryAddDimms(settings));
        Assert.Equal(3, group.Hardware.Count);
        Assert.IsType<DimmMemory>(group.Hardware[2]);
        Assert.Equal(0, bus.CurrentPageFor(0x50));

        SmbusAccessGuard.TestHandle = new FakeMutexHandle(FakeMutexMode.Timeout);
        var busyGroup = new MemoryGroup(settings, [new MemoryGroup.PendingSlot(bus, 0x51)]);
        Assert.False(busyGroup.TryAddDimms(settings));
        Assert.True(busyGroup.HadLockTimeout);
        Assert.Contains("SMBus busy during detection", MemoryGroup.FormatRetryExhaustedLog(busyGroup.HadLockTimeout));
    }

    [WindowsOnlyFact]
    [Trait("Platform", "Windows")]
    public void Windows_a_signaled_stop_wins_over_a_free_lock()
    {
        SmbusAccessGuard.ISmbusMutexHandle handle = SmbusAccessGuard.CreateNamedHandleForTest(@"Global\Nexus.LhmTest.Stop." + Guid.NewGuid().ToString("N"));
        Assert.NotNull(handle);
        using var stop = new ManualResetEvent(true);

        Assert.False(handle.TryWait(TimeSpan.FromSeconds(10), out _, stop));
        stop.Reset();
        Assert.True(handle.TryWait(TimeSpan.FromSeconds(10), out _, stop));
        handle.Release();
    }

    [WindowsOnlyFact]
    [Trait("Platform", "Windows")]
    public void Windows_real_mutex_handles_abandoned_and_reentrancy()
    {
        string name = @"Global\Nexus.LhmTest.Smbus." + Guid.NewGuid().ToString("N");
        SmbusAccessGuard.ISmbusMutexHandle handle = SmbusAccessGuard.CreateNamedHandleForTest(name);
        Assert.NotNull(handle);

        bool abandonerAcquired = false;
        Exception abandonerError = null;
        var abandoner = new Thread(() =>
        {
            try
            {
                abandonerAcquired = handle.TryWait(TimeSpan.FromSeconds(2), out _);
            }
            catch (Exception ex)
            {
                abandonerError = ex;
            }
        });
        abandoner.Start();
        abandoner.Join();
        Assert.Null(abandonerError);
        Assert.True(abandonerAcquired);

        Assert.True(handle.TryWait(TimeSpan.FromSeconds(2), out bool wasAbandoned));
        Assert.True(wasAbandoned);

        Assert.True(handle.TryWait(TimeSpan.FromSeconds(2), out bool nestedAbandoned));
        Assert.False(nestedAbandoned);
        handle.Release();
        handle.Release();

        bool acquiredOnOtherThread = false;
        Exception verifierError = null;
        var verifier = new Thread(() =>
        {
            try
            {
                if (handle.TryWait(TimeSpan.FromSeconds(2), out bool otherAbandoned))
                {
                    acquiredOnOtherThread = !otherAbandoned;
                    handle.Release();
                }
            }
            catch (Exception ex)
            {
                verifierError = ex;
            }
        });
        verifier.Start();
        verifier.Join();
        Assert.Null(verifierError);
        Assert.True(acquiredOnOtherThread);
    }

    [WindowsOnlyFact]
    [Trait("Platform", "Windows")]
    public void Windows_vendored_WorldMutex_treats_WAIT_ABANDONED_as_acquired_and_releases()
    {
        string name = "Nexus.WorldMutexTest." + Guid.NewGuid().ToString("N");
        using var worldMutex = new WorldMutex(name);

        bool abandonerLocked = false;
        Exception abandonerError = null;
        var abandoner = new Thread(() =>
        {
            try
            {
                abandonerLocked = worldMutex.Lock(2000);
            }
            catch (Exception ex)
            {
                abandonerError = ex;
            }
        });
        abandoner.Start();
        abandoner.Join();
        Assert.Null(abandonerError);
        Assert.True(abandonerLocked);

        using (var guard = new WorldMutexGuard(worldMutex))
        {
            Assert.True(guard.IsLockAcquired);
        }

        // If WorldMutex.Lock leaked ownership on WAIT_ABANDONED, this thread would time out.
        bool acquiredAfterDispose = false;
        Exception verifierError = null;
        var verifier = new Thread(() =>
        {
            try
            {
                using var guard = new WorldMutexGuard(worldMutex);
                acquiredAfterDispose = guard.IsLockAcquired;
            }
            catch (Exception ex)
            {
                verifierError = ex;
            }
        });
        verifier.Start();
        verifier.Join();
        Assert.Null(verifierError);
        Assert.True(acquiredAfterDispose);
    }

    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
                Skip = "Windows only";
        }
    }

    private sealed class SequencedMutexHandle(params bool[] results) : SmbusAccessGuard.ISmbusMutexHandle
    {
        private int _index;

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
        {
            wasAbandoned = false;
            int i = _index++;
            return i < results.Length && results[i];
        }

        public void Release() { }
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

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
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
        private readonly Dictionary<byte, SlotState> _slots = new();

        public byte CurrentPage => CurrentPageFor(0x50);
        public int TransferCount { get; private set; }
        public bool FailAllTransfers { get; set; }

        public CountingDdr5Bus(params byte[] addresses)
        {
            if (addresses.Length == 0)
                addresses = [0x50];

            foreach (byte addr in addresses)
                _slots[addr] = new SlotState();
        }

        public int TransfersFor(byte addr) => _slots.TryGetValue(addr, out SlotState s) ? s.Transfers : 0;

        public byte CurrentPageFor(byte addr) => _slots.TryGetValue(addr, out SlotState s) ? s.CurrentPage : (byte)0;

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            TransferCount++;
            if (FailAllTransfers || !_slots.TryGetValue(addr, out SlotState slot))
                return -6;

            slot.Transfers++;

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_WRITE && command == 11)
            {
                slot.CurrentPage = (byte)(data.ByteData & 0x07);
                slot.Hub[11] = slot.CurrentPage;
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
            {
                data.ByteData = command < 0x80
                    ? (command == 11 ? slot.CurrentPage : slot.Hub[command])
                    : slot.Eeprom[(slot.CurrentPage << 7) | (command & 0x7F)];
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_WORD_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command < 0x7F)
            {
                data.Word = (ushort)(slot.Hub[command] | (slot.Hub[command + 1] << 8));
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_I2C_BLOCK_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command >= 0x80)
            {
                byte len = data[0];
                int start = (slot.CurrentPage << 7) | (command & 0x7F);
                for (int i = 0; i < len; i++)
                    data[i + 1] = slot.Eeprom[start + i];
                return 0;
            }

            return -22;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data) => -1;

        private sealed class SlotState
        {
            public readonly byte[] Hub = new byte[128];
            public readonly byte[] Eeprom = new byte[2048];
            public byte CurrentPage;
            public int Transfers;

            public SlotState()
            {
                Hub[0] = 0x51;
                Hub[1] = 0x18;
                Hub[5] = 0x02;
                Hub[26] = 0x00;
                Hub[49] = 0x80;
                Hub[50] = 0x02;
                Eeprom[2] = 0x12;
                Eeprom[4] = 0x04;
                Eeprom[233] = 0x01;
                Eeprom[234] = 0x00;
                Eeprom[512] = 0x02;
                Eeprom[513] = 0x9E;
            }
        }
    }
}
