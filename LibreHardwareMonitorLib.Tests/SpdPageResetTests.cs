using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Memory;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop;
using RAMSPDToolkit.SPD;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

[Collection("SmbusAccessGuard")]
public class SpdPageResetTests : IDisposable
{
    private const byte Slot0Address = 0x50;

    public void Dispose()
    {
        SmbusAccessGuard.TestHandle = null;
        MemoryGroup.DetectionStopped = false;
    }

    [Fact]
    public void Ddr5_detection_restores_page_0_and_preserves_name_id_capacity_and_polling()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        Assert.Contains((byte)4, bus.VisitedPages);
        Assert.Contains((byte)1, bus.VisitedPages);
        Assert.Equal("Corsair - CMK32GX5M2B6000C36 (#0)", dimm.Name);
        Assert.Equal("/memory/dimm/0", dimm.Identifier.ToString());

        var capacity = dimm.Sensors.Single(s => s.Name == "Capacity");
        Assert.Equal(16f * 1024f * 1024f * 1024f, capacity.Value);

        var temp = dimm.Sensors.Single(s => s.SensorType == SensorType.Temperature && s.Index == 0);
        int writesBeforePoll = bus.TotalPageWrites;
        dimm.Update();
        Assert.Equal(writesBeforePoll, bus.TotalPageWrites);
        Assert.Equal(0, bus.CurrentPage);
        Assert.Equal(40f, temp.Value);
    }

    [Fact]
    public void Ddr5_without_thermal_sensor_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: false, thermalSensorEnabled: false);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        Assert.DoesNotContain(dimm.Sensors, s => s.SensorType == SensorType.Temperature && s.Index == 0);
        Assert.Equal("Corsair - CMK32GX5M2B6000C36 (#0)", dimm.Name);
    }

    [Fact]
    public void Ddr5_with_disabled_thermal_sensor_mr26_nonzero_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: false);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        dimm.Update();
        Assert.Equal(0, bus.CurrentPage);
    }

    [Fact]
    public void Ddr5_exception_mid_detection_still_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        // Throw on byte 234 after At(233) has already switched MR11 to page 1.
        bus.ThrowOnEepromOffset = 234;

        Assert.Throws<InvalidOperationException>(() =>
            MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings()));

        Assert.Contains((byte)1, bus.VisitedPages);
        Assert.Equal(0, bus.CurrentPage);
    }

    [Fact]
    public void Ddr5_spd_write_protection_uses_proc_call_to_restore_page_0()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true, hasWriteProtection: true);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        Assert.True(bus.ProcCallPageWrites > 0);
        Assert.Equal(0, bus.ByteDataPageWrites);
        Assert.Equal("Corsair - CMK32GX5M2B6000C36 (#0)", dimm.Name);
    }

    [Fact]
    public void Ddr5_transient_mr11_write_failure_retries_and_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        // Fail the first two MR11=0 reset writes (SetPage inside ChangePage + first retry attempt).
        bus.FailMr11Page0WritesRemaining = 2;

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        Assert.Equal(0, bus.FailMr11Page0WritesRemaining);
        Assert.True(bus.Mr11Page0WriteAttempts >= 3);
        Assert.Equal("Corsair - CMK32GX5M2B6000C36 (#0)", dimm.Name);
    }

    [Fact]
    public void Ddr4_detection_restores_page_0_and_preserves_name_id_and_capacity()
    {
        var bus = FakeSmbus.CreateDdr4(Slot0Address);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.CurrentPage);
        Assert.Contains((byte)1, bus.VisitedPages);
        Assert.True(bus.Spa0Writes > 0);
        Assert.Equal("Corsair - CMK16GX4M2B3200C16 (#0)", dimm.Name);
        Assert.Equal("/memory/dimm/0", dimm.Identifier.ToString());

        var capacity = dimm.Sensors.Single(s => s.Name == "Capacity");
        Assert.True(capacity.Value > 0);
    }

    [Fact]
    public void Ddr4_exception_after_page_1_part_number_still_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr4(Slot0Address);
        var detector = new SPDDetector(bus, Slot0Address);
        Assert.NotNull(detector.Accessor);

        // Throw during ModulePartNumber (bytes 329..347) after ChangePage switched DDR4 to page 1.
        bus.ThrowOnEepromOffset = 330;

        Assert.Throws<InvalidOperationException>(() =>
            MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings()));

        Assert.Contains((byte)1, bus.VisitedPages);
        Assert.Equal(0, bus.CurrentPage);
    }

    [Fact]
    public void Ddr4_transient_page_write_failure_retries_and_restores_page_0()
    {
        var bus = FakeSmbus.CreateDdr4(Slot0Address);
        var detector = new SPDDetector(bus, Slot0Address);
        bus.OnTransfer = _ =>
        {
            if (bus.CurrentPage == 1 && bus.FailSpa0WritesRemaining < 0)
                bus.FailSpa0WritesRemaining = 6;
        };

        MemoryGroup.CreateDimmMemory(bus, Slot0Address, detector.Accessor, new NullSettings());

        Assert.Equal(0, bus.FailSpa0WritesRemaining);
        Assert.Equal(0, bus.CurrentPage);
    }

    public enum Stick { Ddr4, Ddr5, Ddr5WriteProtected }

    private static FakeSmbus Create(Stick stick) => stick == Stick.Ddr4
        ? FakeSmbus.CreateDdr4(Slot0Address)
        : FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true, hasWriteProtection: stick == Stick.Ddr5WriteProtected);

    // Runs one detection pass over the stick and the empty slot after it, with every lock release checked.
    private static (MemoryGroup Group, PageCheckingHandle Lock) Detect(FakeSmbus bus, Action<int> onTransfer)
    {
        var handle = new PageCheckingHandle(bus);
        SmbusAccessGuard.TestHandle = handle;
        MemoryGroup.DetectionStopped = false;
        bus.OnTransfer = onTransfer;
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(bus, Slot0Address), new(bus, Slot0Address + 1)]);
        group.TryAddDimms(settings);
        // The finalizer of a discarded reader also touches its bus.
        bus.OnTransfer = null;
        return (group, handle);
    }

    private static bool FoundStick(MemoryGroup group) => group.Hardware.OfType<DimmMemory>().Any();

    [Theory]
    [InlineData(Stick.Ddr4)]
    [InlineData(Stick.Ddr5)]
    public void Stopping_detection_at_any_transfer_lets_go_of_the_lock_on_page_0(Stick stick)
    {
        var whole = Create(stick);
        Assert.True(FoundStick(Detect(whole, null).Group));
        int stickTransfers = whole.TransfersToAddress(Slot0Address);

        for (int stopAt = 1; stopAt <= whole.Transfers; stopAt++)
        {
            var bus = Create(stick);
            int onOtherPage = -1;
            (_, PageCheckingHandle handle) = Detect(bus, n =>
            {
                if (n != stopAt)
                    return;

                MemoryGroup.DetectionStopped = true;
                onOtherPage = bus.CurrentPage;
            });

            Assert.True(handle.Waits > 0 && handle.Waits == handle.Releases, $"lock kept, stopped at transfer {stopAt}");
            Assert.True(handle.ReleasedOffPage0 == 0 && bus.CurrentPage == 0, $"page {bus.CurrentPage}, stopped at transfer {stopAt}");
            Assert.True(bus.Transfers - stopAt <= 8, $"{bus.Transfers - stopAt} more transfers, stopped at transfer {stopAt} on page {onOtherPage}");
        }

        Assert.True(stickTransfers > 40);
    }

    [Theory]
    [InlineData(Stick.Ddr4)]
    [InlineData(Stick.Ddr5)]
    public void Stopping_detection_before_the_second_part_never_leaves_page_0(Stick stick)
    {
        var bus = Create(stick);
        PageCheckingHandle handle = null;
        SmbusAccessGuard.TestHandle = handle = new PageCheckingHandle(bus) { OnRelease = _ => MemoryGroup.DetectionStopped = true };
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(bus, Slot0Address)]);

        group.TryAddDimms(settings);

        Assert.False(FoundStick(group));
        Assert.Equal(1, handle.Releases);
        Assert.DoesNotContain(bus.VisitedPages, page => page != 0);
    }

    [Theory]
    [InlineData(Stick.Ddr4)]
    [InlineData(Stick.Ddr5)]
    public void Stopping_detection_inside_the_first_part_ends_it_at_the_next_read(Stick stick)
    {
        var bus = Create(stick);
        (MemoryGroup group, PageCheckingHandle handle) = Detect(bus, n => { if (n == 20) MemoryGroup.DetectionStopped = true; });

        Assert.False(FoundStick(group));
        Assert.Equal(1, handle.Releases);
        Assert.True(bus.Transfers <= 22, $"{bus.Transfers} transfers");
        Assert.DoesNotContain(bus.VisitedPages, page => page != 0);
    }

    [Theory]
    [InlineData(Stick.Ddr4)]
    [InlineData(Stick.Ddr5)]
    [InlineData(Stick.Ddr5WriteProtected)]
    public void Stopping_detection_inside_the_second_part_restores_page_0_before_the_lock_is_free(Stick stick)
    {
        var bus = Create(stick);
        (MemoryGroup group, PageCheckingHandle handle) = Detect(bus, _ => { if (bus.CurrentPage != 0) MemoryGroup.DetectionStopped = true; });

        Assert.False(FoundStick(group));
        Assert.Contains(bus.VisitedPages, page => page != 0);
        Assert.Equal(2, handle.Releases);
        Assert.Equal(0, handle.ReleasedOffPage0);
        Assert.Equal(0, bus.CurrentPage);
    }

    [Theory]
    [InlineData(Stick.Ddr4)]
    [InlineData(Stick.Ddr5)]
    public void Stopping_detection_once_the_second_part_holds_the_lock_still_never_leaves_page_0(Stick stick)
    {
        var bus = Create(stick);
        SmbusAccessGuard.TestHandle = new PageCheckingHandle(bus) { OnTaken = n => MemoryGroup.DetectionStopped = n == 2 };
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(bus, Slot0Address)]);

        group.TryAddDimms(settings);

        Assert.True(MemoryGroup.DetectionStopped);
        Assert.False(FoundStick(group));
        Assert.DoesNotContain(bus.VisitedPages, page => page != 0);
    }

    [Fact]
    public void Stopping_detection_ends_a_read_that_keeps_retrying_a_busy_bus()
    {
        var bus = Create(Stick.Ddr5);
        (_, PageCheckingHandle handle) = Detect(bus, n =>
        {
            if (n == 10)
                bus.BusyStatus = -16;
            if (n == 12)
                MemoryGroup.DetectionStopped = true;
        });

        Assert.Equal(12, bus.Transfers);
        Assert.Equal(1, handle.Releases);
    }

    [Fact]
    public void Stopping_detection_leaves_temperature_reads_working()
    {
        var bus = Create(Stick.Ddr5);
        (MemoryGroup group, _) = Detect(bus, null);
        DimmMemory dimm = group.Hardware.OfType<DimmMemory>().Single();
        MemoryGroup.DetectionStopped = true;

        dimm.Update();

        Assert.Equal(40f, dimm.Sensors.Single(x => x.SensorType == SensorType.Temperature && x.Index == 0).Value);
        Assert.False(dimm.LastReadFailed);
    }

    private sealed class PageCheckingHandle(FakeSmbus bus) : SmbusAccessGuard.ISmbusMutexHandle
    {
        public int Waits { get; private set; }
        public int Releases { get; private set; }
        public int ReleasedOffPage0 { get; private set; }
        public Action<int> OnRelease { get; init; }
        public Action<int> OnTaken { get; init; }

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
        {
            wasAbandoned = false;
            if (stops.Any(stop => stop.WaitOne(0)))
                return false;

            Waits++;
            OnTaken?.Invoke(Waits);
            return true;
        }

        public void Release()
        {
            Releases++;
            if (bus.CurrentPage != 0)
                ReleasedOffPage0++;
            OnRelease?.Invoke(Releases);
        }
    }

    private sealed class NullSettings : ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }

    internal static SMBusInterface Ddr5Bus(byte address) => FakeSmbus.CreateDdr5(address, hasThermalSensor: true, thermalSensorEnabled: true);

    internal static SMBusInterface Ddr4Bus(byte address) => FakeSmbus.CreateDdr4(address);

    [Theory]
    [InlineData(-6)]
    [InlineData(-110)]
    public void A_failed_temperature_read_is_reported_until_the_next_good_read(int status)
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor: true, thermalSensorEnabled: true);
        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, new SPDDetector(bus, Slot0Address).Accessor, new NullSettings());
        var temperature = dimm.Sensors.Single(x => x.SensorType == SensorType.Temperature && x.Index == 0);
        dimm.Update();
        Assert.Equal(40f, temperature.Value);
        Assert.False(dimm.LastReadFailed);

        bus.TemperatureStatus = status;
        for (int i = 0; i < 2; i++)
        {
            dimm.Update();
            Assert.Equal(40f, temperature.Value);
            Assert.True(dimm.LastReadFailed);
            Assert.False(dimm.LastReadTimedOut);
        }

        bus.TemperatureStatus = null;
        dimm.Update();
        Assert.Equal(40f, temperature.Value);
        Assert.False(dimm.LastReadFailed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_stick_that_never_gave_a_temperature_reports_no_failed_read(bool hasThermalSensor, bool thermalSensorEnabled)
    {
        var bus = FakeSmbus.CreateDdr5(Slot0Address, hasThermalSensor, thermalSensorEnabled);
        bus.TemperatureStatus = -6;
        var dimm = MemoryGroup.CreateDimmMemory(bus, Slot0Address, new SPDDetector(bus, Slot0Address).Accessor, new NullSettings());

        for (int i = 0; i < 3; i++)
            dimm.Update();

        Assert.False(dimm.LastReadFailed);
        Assert.DoesNotContain(dimm.Sensors, x => x.SensorType == SensorType.Temperature && x.Index == 0 && x.Value != null);
    }

    private sealed class FakeSmbus : SMBusInterface
    {
        private readonly byte _slotAddress;
        private readonly bool _isDdr5;
        private readonly byte[] _hubRegs = new byte[128];
        private readonly byte[] _eeprom;
        private readonly byte _ddr4ThermalAddress;

        public byte CurrentPage { get; private set; }
        public List<byte> VisitedPages { get; } = [];
        public int ByteDataPageWrites { get; private set; }
        public int ProcCallPageWrites { get; private set; }
        public int Spa0Writes { get; private set; }
        public int Mr11Page0WriteAttempts { get; private set; }
        public int FailMr11Page0WritesRemaining { get; set; }
        public int? ThrowOnEepromOffset { get; set; }
        public int? TemperatureStatus { get; set; }
        public int? BusyStatus { get; set; }
        public int FailSpa0WritesRemaining { get; set; } = -1;
        public Action<int> OnTransfer { get; set; }
        public int Transfers { get; private set; }
        private readonly Dictionary<byte, int> _transfersByAddress = [];
        public int TransfersToAddress(byte address) => _transfersByAddress.GetValueOrDefault(address);
        public int TotalPageWrites => ByteDataPageWrites + ProcCallPageWrites + Spa0Writes;

        private FakeSmbus(byte slotAddress, bool isDdr5, bool hasWriteProtection)
        {
            _slotAddress = slotAddress;
            _isDdr5 = isDdr5;
            _eeprom = new byte[isDdr5 ? 2048 : 512];
            _ddr4ThermalAddress = (byte)(0x18 | (slotAddress & 0x07));

            if (hasWriteProtection)
            {
                HasSPDWriteProtection = true;
                PCIVendor = 0x8086;
            }
        }

        public static FakeSmbus CreateDdr5(byte address, bool hasThermalSensor, bool thermalSensorEnabled, bool hasWriteProtection = false)
        {
            var bus = new FakeSmbus(address, isDdr5: true, hasWriteProtection);
            bus._hubRegs[0] = 0x51;
            bus._hubRegs[1] = 0x18;
            bus._hubRegs[5] = hasThermalSensor ? (byte)0x02 : (byte)0x00;
            bus._hubRegs[6] = 0x00;
            bus._hubRegs[11] = 0x00;
            bus._hubRegs[26] = thermalSensorEnabled ? (byte)0x00 : (byte)0x01;
            // 40.0 C = 160 * 0.25 C; SPD5118 stores temperature in bits [12:2] -> 160 << 2 = 0x0280.
            bus._hubRegs[49] = 0x80;
            bus._hubRegs[50] = 0x02;
            bus._hubRegs[51] = 0x00;

            bus._eeprom[2] = 0x12; // SPD_DDR5_SDRAM
            bus._eeprom[4] = 0x04; // 16 Gb per die, 1 die
            bus._eeprom[8] = 0x00;
            bus._eeprom[233] = 0x01; // 1 row
            bus._eeprom[234] = 0x00; // symmetrical, 1 rank -> 16 GiB
            bus._eeprom[512] = 0x02; // bank 3 continuation code
            bus._eeprom[513] = 0x9E; // Corsair
            WriteAsciiPadded(bus._eeprom, 521, 30, "CMK32GX5M2B6000C36");
            return bus;
        }

        public static FakeSmbus CreateDdr4(byte address)
        {
            var bus = new FakeSmbus(address, isDdr5: false, hasWriteProtection: false);
            bus._eeprom[2] = 0x0C; // SPD_DDR4_SDRAM
            bus._eeprom[4] = 0x05; // 8 Gb per die
            bus._eeprom[6] = 0x00;
            bus._eeprom[10] = 0x00;
            bus._eeprom[12] = 0x00; // 1 rank
            bus._eeprom[14] = 0x80; // thermal sensor present
            bus._eeprom[320] = 0x02; // bank 3 continuation code
            bus._eeprom[321] = 0x9E; // Corsair
            WriteAsciiPadded(bus._eeprom, 329, 19, "CMK16GX4M2B3200C16");
            return bus;
        }

        private static void WriteAsciiPadded(byte[] buffer, int offset, int length, string text)
        {
            for (int i = 0; i < length; i++)
                buffer[offset + i] = (byte)' ';

            byte[] bytes = Encoding.ASCII.GetBytes(text);
            Array.Copy(bytes, 0, buffer, offset, Math.Min(bytes.Length, length));
        }

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            Transfers++;
            _transfersByAddress[addr] = TransfersToAddress(addr) + 1;
            OnTransfer?.Invoke(Transfers);
            if (BusyStatus is { } busy)
                return busy;

            if (command == 49 && read_write == I2CConstants.I2C_SMBUS_READ && TemperatureStatus is { } status)
                return status;

            if (!_isDdr5)
                return HandleDdr4(addr, read_write, command, size, data);

            if (addr != _slotAddress)
                return -6;

            if (size == I2CConstants.I2C_SMBUS_PROC_CALL && command == 11)
            {
                return WriteDdr5Page((byte)(data.Word & 0x07), viaProcCall: true);
            }

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_WRITE && command == 11)
            {
                return WriteDdr5Page((byte)(data.ByteData & 0x07), viaProcCall: false);
            }

            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
            {
                if (command < 0x80)
                {
                    data.ByteData = command == 11 ? CurrentPage : _hubRegs[command];
                    return 0;
                }

                int eepromOffset = (CurrentPage << 7) | (command & 0x7F);
                if (ThrowOnEepromOffset == eepromOffset)
                    throw new InvalidOperationException($"Simulated SMBus read failure at offset {eepromOffset}");

                data.ByteData = _eeprom[eepromOffset];
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_WORD_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command < 0x7F)
            {
                data.Word = (ushort)(_hubRegs[command] | (_hubRegs[command + 1] << 8));
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_I2C_BLOCK_DATA && read_write == I2CConstants.I2C_SMBUS_READ && command >= 0x80)
            {
                byte len = data[0];
                int start = (CurrentPage << 7) | (command & 0x7F);
                for (int i = 0; i < len; i++)
                {
                    if (ThrowOnEepromOffset == start + i)
                        throw new InvalidOperationException($"Simulated SMBus block read failure at offset {start + i}");

                    data[i + 1] = _eeprom[start + i];
                }
                return 0;
            }

            return -22;
        }

        private int WriteDdr5Page(byte page, bool viaProcCall)
        {
            if (page == 0)
            {
                Mr11Page0WriteAttempts++;
                if (FailMr11Page0WritesRemaining > 0)
                {
                    FailMr11Page0WritesRemaining--;
                    return -16;
                }
            }

            if (viaProcCall)
                ProcCallPageWrites++;
            else
                ByteDataPageWrites++;

            CurrentPage = page;
            _hubRegs[11] = page;
            VisitedPages.Add(page);
            return 0;
        }

        private int HandleDdr4(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            if (addr == 0x36)
            {
                if (read_write == I2CConstants.I2C_SMBUS_WRITE)
                {
                    if (FailSpa0WritesRemaining > 0)
                    {
                        FailSpa0WritesRemaining--;
                        return -16;
                    }

                    CurrentPage = 0;
                    Spa0Writes++;
                    VisitedPages.Add(0);
                    return 0;
                }

                return CurrentPage == 0 ? 0 : -6;
            }

            if (addr == 0x37 && read_write == I2CConstants.I2C_SMBUS_WRITE)
            {
                CurrentPage = 1;
                VisitedPages.Add(1);
                return 0;
            }

            if (addr == _ddr4ThermalAddress)
            {
                if (size == I2CConstants.I2C_SMBUS_WORD_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
                {
                    // TSE2004 word-swapped 40.0 C (0x0280 big-endian -> 0x8002 little-endian on wire).
                    data.Word = command == 5 ? (ushort)0x8002 : (ushort)0x0000;
                    return 0;
                }

                return 0;
            }

            if (addr != _slotAddress)
                return -6;

            int offset = (CurrentPage << 8) | command;
            if (size == I2CConstants.I2C_SMBUS_BYTE_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
            {
                if (ThrowOnEepromOffset == offset)
                    throw new InvalidOperationException($"Simulated SMBus read failure at offset {offset}");

                data.ByteData = _eeprom[offset];
                return 0;
            }

            if (size == I2CConstants.I2C_SMBUS_I2C_BLOCK_DATA && read_write == I2CConstants.I2C_SMBUS_READ)
            {
                byte len = data[0];
                for (int i = 0; i < len; i++)
                {
                    if (ThrowOnEepromOffset == offset + i)
                        throw new InvalidOperationException($"Simulated SMBus block read failure at offset {offset + i}");

                    data[i + 1] = _eeprom[offset + i];
                }
                return 0;
            }

            return -22;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data) => -1;
    }
}
