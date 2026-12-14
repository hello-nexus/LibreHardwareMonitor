using System;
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
    [Trait("Platform", "Windows")]
    public void Windows_real_mutex_handles_abandoned_and_reentrancy()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string name = @"Global\Nexus.LhmTest.Smbus." + Guid.NewGuid().ToString("N");
        SmbusAccessGuard.ISmbusMutexHandle handle = SmbusAccessGuard.CreateNamedHandleForTest(name);
        Assert.NotNull(handle);

        // Abandon the mutex from a thread that exits without releasing.
        var abandoner = new Thread(() =>
        {
            Assert.True(handle.TryWait(TimeSpan.FromSeconds(2), out _));
        });
        abandoner.Start();
        abandoner.Join();

        Assert.True(handle.TryWait(TimeSpan.FromSeconds(2), out bool wasAbandoned));
        Assert.True(wasAbandoned);

        // Re-entrant acquisition on the same thread must succeed and release cleanly.
        Assert.True(handle.TryWait(TimeSpan.FromSeconds(2), out bool nestedAbandoned));
        Assert.False(nestedAbandoned);
        handle.Release();
        handle.Release();

        // Confirm another thread can acquire cleanly after release.
        bool acquiredOnOtherThread = false;
        var verifier = new Thread(() =>
        {
            if (handle.TryWait(TimeSpan.FromSeconds(2), out bool otherAbandoned))
            {
                acquiredOnOtherThread = !otherAbandoned;
                handle.Release();
            }
        });
        verifier.Start();
        verifier.Join();
        Assert.True(acquiredOnOtherThread);
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void Windows_vendored_WorldMutex_treats_WAIT_ABANDONED_as_acquired_and_releases()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string name = "Nexus.WorldMutexTest." + Guid.NewGuid().ToString("N");
        using var worldMutex = new WorldMutex(name);

        var abandoner = new Thread(() =>
        {
            Assert.True(worldMutex.Lock(2000));
        });
        abandoner.Start();
        abandoner.Join();

        using (var guard = new WorldMutexGuard(worldMutex))
        {
            Assert.True(guard.IsLockAcquired);
        }

        // If WorldMutex.Lock leaked ownership on WAIT_ABANDONED, this thread would time out.
        bool acquiredAfterDispose = false;
        var verifier = new Thread(() =>
        {
            using var guard = new WorldMutexGuard(worldMutex);
            acquiredAfterDispose = guard.IsLockAcquired;
        });
        verifier.Start();
        verifier.Join();
        Assert.True(acquiredAfterDispose);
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
