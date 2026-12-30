using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware.Memory;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop;
using RAMSPDToolkit.Windows.Driver;
using RAMSPDToolkit.Windows.Driver.Interfaces;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

[Collection("SmbusAccessGuard")]
public class StuckBusCheckTests : IDisposable
{
    private const int Timeout = unchecked((int)0x80070079);
    private const int NoDevice = unchecked((int)0x8007000F);
    private const int HostBusy = unchecked((int)0x800700AA);
    private const int LinuxBusy = -16;
    private const int Reads = 16;

    private readonly NullSettings _settings = new();
    private readonly LockHandle _lock = new();
    private int _recovered;

    public StuckBusCheckTests()
    {
        SmbusHealth.MarkStuck(null);
        SmbusHealth.RecheckSignal.Reset();
        SmbusAccessGuard.TestHandle = _lock;
        SmbusHealth.Recovered += OnRecovered;
    }

    public void Dispose()
    {
        SmbusHealth.Recovered -= OnRecovered;
        SmbusAccessGuard.TestHandle = null;
        MemoryGroup.DetectionStopped = false;
        SmbusHealth.MarkStuck(null);
    }

    private void OnRecovered() => _recovered++;

    private MemoryGroup Group(params SMBusInterface[] buses)
    {
        List<MemoryGroup.PendingSlot> slots = [];
        foreach (SMBusInterface bus in buses)
        {
            for (byte address = 0x50; address <= 0x57; address++)
                slots.Add(new MemoryGroup.PendingSlot(bus, address));
        }

        return new MemoryGroup(_settings, slots, isI801: bus => ReferenceEquals(bus, buses[0]));
    }

    [Fact]
    public void Timeout_status_is_the_code_the_driver_returns() => Assert.Equal(Timeout, StuckBusCheck.TimeoutStatus);

    [Fact]
    public void Sixteen_timeouts_skip_the_scan_and_write_nothing()
    {
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup group = Group(bus);

        Assert.False(group.TryAddDimms(_settings));

        Assert.True(group.Stuck);
        Assert.True(SmbusHealth.Stuck);
        Assert.False(group.HadLockTimeout);
        Assert.Equal(Reads, bus.Transfers.Count);
        Assert.All(bus.Transfers, t => Assert.True(t.IsRead && t.Register == 0));
        Assert.Equal(Enumerable.Range(0x50, 8).Concat(Enumerable.Range(0x50, 8)), bus.Transfers.Select(t => (int)t.Address));
        Assert.Equal(0, _recovered);
    }

    public static TheoryData<string, Func<int, int>> NearMisses => new()
    {
        { "15 timeouts then a byte", n => n == 15 ? 0x51 : Timeout },
        { "15 timeouts then no device", n => n == 15 ? NoDevice : Timeout },
        { "15 timeouts then host busy", n => n == 15 ? HostBusy : Timeout },
        { "15 timeouts then -EBUSY", n => n == 15 ? LinuxBusy : Timeout },
        { "no device then 15 timeouts", n => n == 0 ? NoDevice : Timeout },
        { "a byte then 15 timeouts", n => n == 0 ? 0 : Timeout },
        { "one address answers", n => n % 8 == 3 ? 0x51 : Timeout },
        { "one address times out", n => n % 8 == 3 ? Timeout : 0x51 },
        { "mixed error codes", n => n % 3 == 0 ? Timeout : n % 3 == 1 ? NoDevice : HostBusy },
        { "all no device", _ => NoDevice },
        { "all host busy", _ => HostBusy },
        { "all -EBUSY", _ => LinuxBusy },
        { "all -ETIMEDOUT", _ => -138 },
        { "all success", _ => 0 },
    };

    [Theory]
    [MemberData(nameof(NearMisses))]
    public void Anything_but_sixteen_timeouts_runs_the_full_scan(string name, Func<int, int> check)
    {
        // The scan itself reads the same bus: whatever follows the check is "no device".
        int checkReads = StuckReads(check);
        var bus = new ScriptedBus(n => n < checkReads ? check(n) : NoDevice);
        MemoryGroup group = Group(bus);

        Assert.False(group.TryAddDimms(_settings));

        Assert.False(group.Stuck, name);
        Assert.False(SmbusHealth.Stuck, name);
        Assert.Equal(ScanTransfers(), bus.Transfers.Skip(checkReads));
        Assert.Equal(0, _recovered);
    }

    // The transfers of a scan that runs without the check, on a bus the rule does not cover.
    private List<Transfer> ScanTransfers()
    {
        var bus = new ScriptedBus(_ => NoDevice);
        List<MemoryGroup.PendingSlot> slots = [];
        for (byte address = 0x50; address <= 0x57; address++)
            slots.Add(new MemoryGroup.PendingSlot(bus, address));

        MemoryGroup.ProbePendingSlots(slots, _settings, [], 0, out _);
        Assert.NotEmpty(bus.Transfers);
        return bus.Transfers;
    }

    private int StuckReads(Func<int, int> check)
    {
        List<StuckBusCheck.Read> reads = [];
        Assert.Equal(StuckBusCheck.Verdict.NotStuck, StuckBusCheck.Run(new ScriptedBus(check), () => false, reads, readAll: true));
        return reads.Count;
    }

    [Fact]
    public void A_bus_that_is_not_the_I801_one_is_never_checked()
    {
        var bus = new ScriptedBus(_ => Timeout);
        List<MemoryGroup.PendingSlot> slots = [new(bus, 0x50)];
        var group = new MemoryGroup(_settings, slots, isI801: _ => false);

        Assert.False(group.TryAddDimms(_settings));

        Assert.False(group.Stuck);
        Assert.True(bus.Transfers.Count > 1);
        Assert.False(StuckBusCheck.IsI801(bus));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(15)]
    public void A_refused_lock_ends_the_check_as_busy(int refusedAt)
    {
        var bus = new ScriptedBus(_ => Timeout);
        _lock.Grants = n => n < refusedAt;
        MemoryGroup group = Group(bus);

        Assert.False(group.TryAddDimms(_settings));

        Assert.False(group.Stuck);
        Assert.False(SmbusHealth.Stuck);
        Assert.True(group.HadLockTimeout);
        Assert.Equal(refusedAt, bus.Transfers.Count);
    }

    [Fact]
    public void A_stick_on_another_bus_means_not_stuck()
    {
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup group = Group(bus, SpdPageResetTests.Ddr5Bus(0x50));

        group.TryAddDimms(_settings);

        Assert.False(group.Stuck);
        Assert.Contains(group.Hardware, h => h is DimmMemory);
        Assert.True(bus.Transfers.Count > Reads);
    }

    [Fact]
    public void Empty_other_buses_leave_the_verdict_stuck()
    {
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup group = Group(bus, new ScriptedBus(_ => NoDevice));

        Assert.False(group.TryAddDimms(_settings));

        Assert.True(group.Stuck);
        Assert.Equal(Reads, bus.Transfers.Count);
    }

    [Fact]
    public void Recovery_adds_the_sticks_then_reports_once()
    {
        var bus = new SwitchBus(new ScriptedBus(_ => Timeout), SpdPageResetTests.Ddr5Bus(0x51));
        MemoryGroup group = Group(bus);
        List<string> order = [];
        group.HardwareAdded += h => order.Add($"added stuck={SmbusHealth.Stuck}");
        Action onRecovered = () => order.Add($"recovered stuck={SmbusHealth.Stuck}");
        SmbusHealth.Recovered += onRecovered;
        try
        {
            Assert.False(group.TryAddDimms(_settings));
            Assert.False(group.BusAnswers());

            bus.Healthy = true;
            Assert.True(group.BusAnswers());
            group.TryAddDimms(_settings);
            group.TryAddDimms(_settings);
        }
        finally
        {
            SmbusHealth.Recovered -= onRecovered;
        }

        Assert.Equal(["added stuck=True", "recovered stuck=False"], order);
        Assert.False(group.Stuck);
    }

    [Fact]
    public void Recovery_waits_for_a_scan_that_got_the_lock()
    {
        bool stuck = true;
        var bus = new ScriptedBus(_ => stuck ? Timeout : NoDevice);
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        stuck = false;

        _lock.Grants = _ => false;
        group.TryAddDimms(_settings);
        Assert.Equal(0, _recovered);
        Assert.True(SmbusHealth.Stuck);

        _lock.Grants = _ => true;
        group.TryAddDimms(_settings);
        Assert.Equal(1, _recovered);
        Assert.False(SmbusHealth.Stuck);
    }

    [Theory]
    [InlineData(Timeout, false)]
    [InlineData(LinuxBusy, false)]
    [InlineData(NoDevice, true)]
    [InlineData(HostBusy, true)]
    [InlineData(0x51, true)]
    public void One_read_decides_whether_the_bus_answers(int status, bool answers)
    {
        var bus = new ScriptedBus(_ => status);

        Assert.Equal(answers, Group(bus).BusAnswers());
        Assert.Equal([new Transfer(true, 0x50, 0)], bus.Transfers);
    }

    [Fact]
    public void A_refused_lock_is_no_answer()
    {
        _lock.Grants = _ => false;
        Assert.False(Group(new ScriptedBus(_ => 0x51)).BusAnswers());
    }

    [Fact]
    public void Nothing_touches_the_bus_after_close_or_stop()
    {
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup closed = Group(bus);
        MemoryGroup stopped = Group(bus);
        stopped.TryAddDimms(_settings);
        closed.TryAddDimms(_settings);
        int before = bus.Transfers.Count;

        closed.Close();
        Assert.False(SmbusHealth.Stuck);
        Assert.False(closed.BusAnswers());
        Assert.False(closed.TryAddDimms(_settings));

        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.Zero));
        Assert.False(stopped.BusAnswers());
        Assert.False(stopped.TryAddDimms(_settings));

        Assert.Equal(before, bus.Transfers.Count);
        Assert.Equal(0, _recovered);
    }

    [Fact]
    public void Stop_in_the_middle_of_the_check_ends_it()
    {
        ScriptedBus bus = null;
        bus = new ScriptedBus(n =>
        {
            if (n == 4)
                MemoryGroup.DetectionStopped = true;
            return Timeout;
        });
        MemoryGroup group = Group(bus);

        Assert.False(group.TryAddDimms(_settings));

        Assert.False(group.Stuck);
        Assert.Equal(5, bus.Transfers.Count);
    }

    [Fact]
    public void Turning_ram_reads_off_while_stuck_ends_every_bus_access()
    {
        // What the host does for Memory off and for RAM temperatures off: close the group, seat a driver that never loads, build a new one.
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup stuck = Group(bus);
        stuck.TryAddDimms(_settings);
        Assert.True(SmbusHealth.Stuck);
        int before = bus.Transfers.Count;
        IDriver previous = DriverManager.Driver;
        SMBusManager.AddSMBus(bus);
        try
        {
            stuck.Close();
            DriverManager.Driver = new NeverLoads();
            var off = new MemoryGroup(_settings);
            SmbusHealth.RequestRecheck();

            Assert.False(SmbusHealth.Stuck);
            Assert.False(SmbusHealth.RecheckSignal.WaitOne(0));
            Assert.Equal(2, off.Hardware.Count);
            Assert.Equal(before, bus.Transfers.Count);
            off.Close();
        }
        finally
        {
            SMBusManager.RemoveSMBus(bus);
            DriverManager.Driver = previous;
        }
    }

    [Fact]
    public void A_requested_recheck_wakes_the_retry_thread_and_recovers()
    {
        var bus = new SwitchBus(new ScriptedBus(_ => Timeout), SpdPageResetTests.Ddr5Bus(0x50));
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        using var recovered = new ManualResetEventSlim();
        Action onRecovered = recovered.Set;
        SmbusHealth.Recovered += onRecovered;
        try
        {
            group.StartRetryTask(_settings);
            bus.Healthy = true;
            SmbusHealth.RequestRecheck();

            Assert.True(recovered.Wait(TimeSpan.FromSeconds(9)));
            Assert.Contains(group.Hardware, h => h is DimmMemory);
        }
        finally
        {
            SmbusHealth.Recovered -= onRecovered;
            group.Close();
        }
    }

    private sealed class NeverLoads : IDriver
    {
        public bool IsOpen => true;
        public bool Load() => false;
        public void Unload() { }
    }

    [Fact]
    public void Rechecks_every_ten_seconds_for_three_minutes_then_every_minute()
    {
        List<double> delays = [];
        TimeSpan waited = TimeSpan.Zero;
        int reads = 0;

        Assert.True(StuckBusCheck.WaitForAnswer(() => ++reads == 21, delay =>
        {
            delays.Add(delay.TotalSeconds);
            waited += delay;
            return true;
        }, () => false, () => waited));

        Assert.Equal(Enumerable.Repeat(10.0, 18).Concat([60.0, 60.0, 60.0]), delays);
    }

    [Fact]
    public void Waiting_for_an_answer_ends_without_a_read_when_cancelled()
    {
        Assert.False(StuckBusCheck.WaitForAnswer(() => throw new InvalidOperationException(), _ => false, () => false, () => TimeSpan.Zero));
        Assert.False(StuckBusCheck.WaitForAnswer(() => throw new InvalidOperationException(), _ => true, () => true, () => TimeSpan.Zero));
    }

    [Fact]
    public void A_wait_cut_short_counts_only_the_time_that_passed()
    {
        List<double> delays = [];
        int reads = 0;

        StuckBusCheck.WaitForAnswer(() => ++reads == 30, delay =>
        {
            delays.Add(delay.TotalSeconds);
            return true;
        }, () => false, () => TimeSpan.FromSeconds(reads));

        Assert.All(delays, d => Assert.Equal(10.0, d));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Close_or_stop_while_the_retry_thread_waits_ends_it_without_a_transfer_or_an_event(bool close)
    {
        int status = Timeout;
        var bus = new ScriptedBus(_ => Volatile.Read(ref status));
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        group.StartRetryTask(_settings);
        WaitForRecheck(bus);

        int before = bus.Transfers.Count;
        Volatile.Write(ref status, NoDevice);
        if (close)
            group.Close();
        else
            Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(5)));
        SmbusHealth.RecheckSignal.Set();

        await group.RetryTask.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(before, bus.Transfers.Count);
        Assert.Equal(0, _recovered);
    }

    [Fact]
    public async Task Stopping_detection_wakes_the_retry_thread_before_the_next_recheck()
    {
        var bus = new ScriptedBus(_ => Timeout);
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        group.StartRetryTask(_settings);
        WaitForRecheck(bus);
        int before = bus.Transfers.Count;

        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(5)));

        // Well under the recheck interval, with no recheck requested.
        await group.RetryTask.WaitAsync(StuckBusCheck.RecheckInterval / 3);
        Assert.Equal(before, bus.Transfers.Count);
    }

    [Fact]
    public void A_check_read_after_the_stop_is_refused_without_a_transfer()
    {
        var bus = new ScriptedBus(_ => Timeout);
        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(1)));

        StuckBusCheck.Read read = StuckBusCheck.ReadOnce(bus, 0x50);

        Assert.Null(read.Status);
        Assert.Empty(bus.Transfers);
    }

    [Fact]
    public void A_recheck_that_throws_keeps_the_retry_thread_going()
    {
        int throws = 0;
        int status = Timeout;
        var bus = new ScriptedBus(_ => Volatile.Read(ref status) is 0 ? throw new InvalidOperationException($"read {++throws}") : status);
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        group.StartRetryTask(_settings);
        try
        {
            Volatile.Write(ref status, 0);
            SmbusHealth.RequestRecheck();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref throws) > 0, TimeSpan.FromSeconds(8)));
            Assert.True(SmbusHealth.Stuck);

            Volatile.Write(ref status, NoDevice);
            SmbusHealth.RequestRecheck();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _recovered) == 1, TimeSpan.FromSeconds(8)));
            Assert.False(SmbusHealth.Stuck);
        }
        finally
        {
            group.Close();
        }
    }

    [Fact]
    public void A_recheck_failure_is_logged_once_and_again_after_the_bus_answered()
    {
        int status = 0;
        MemoryGroup group = Group(new ScriptedBus(_ => status is 0 ? throw new InvalidOperationException("gone") : status));

        Assert.Single(ErrorsWhile(() => { group.BusAnswers(); group.BusAnswers(); }));
        status = Timeout;
        group.BusAnswers();
        status = 0;
        Assert.Empty(ErrorsWhile(() => group.BusAnswers()));

        status = NoDevice;
        Assert.True(group.BusAnswers());
        status = 0;
        Assert.Contains("RAM bus recheck failed", Assert.Single(ErrorsWhile(() => group.BusAnswers())));
    }

    [Fact]
    public void A_scan_that_keeps_failing_is_logged_once_though_every_recheck_answers()
    {
        int status = Timeout;
        MemoryGroup group = Group(new ScriptedBus(_ => status is 0 ? throw new InvalidOperationException("scan") : status));
        group.TryAddDimms(_settings);

        string[] lines = ErrorsWhile(() => WithoutAsserts(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                status = NoDevice;
                Assert.True(group.BusAnswers());
                status = 0;
                group.TryAddDimms(_settings);
            }
        }));

        Assert.Contains("RAM scan after a stuck bus failed", Assert.Single(lines));
        Assert.True(group.Stuck);

        status = NoDevice;
        group.TryAddDimms(_settings);
        Assert.Equal(1, _recovered);
    }

    [Fact]
    public void A_scan_that_throws_reports_no_recovery_until_one_ends()
    {
        var bus = new SwitchBus(new ScriptedBus(_ => Timeout), SpdPageResetTests.Ddr5Bus(0x50));
        MemoryGroup group = Group(bus);
        group.TryAddDimms(_settings);
        bus.Healthy = true;
        group.HardwareAdded += _ => throw new InvalidOperationException("host");

        WithoutAsserts(() => group.TryAddDimms(_settings));
        Assert.Equal(0, _recovered);
        Assert.True(group.Stuck);
        Assert.True(SmbusHealth.Stuck);

        group.TryAddDimms(_settings);
        Assert.Equal(1, _recovered);
        Assert.False(group.Stuck);
        Assert.False(SmbusHealth.Stuck);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Close_or_stop_during_the_recovery_scan_reports_nothing(bool close)
    {
        var bus = new SwitchBus(new ScriptedBus(_ => Timeout), SpdPageResetTests.Ddr5Bus(0x50));
        MemoryGroup old = Group(bus);
        MemoryGroup next = Group(new ScriptedBus(_ => Timeout));
        old.TryAddDimms(_settings);
        bus.Healthy = true;
        old.HardwareAdded += _ =>
        {
            if (close)
            {
                old.Close();
                next.TryAddDimms(_settings);
            }
            else
            {
                MemoryGroup.DetectionStopped = true;
            }
        };

        old.TryAddDimms(_settings);

        Assert.Equal(0, _recovered);
        Assert.True(SmbusHealth.Stuck);
        Assert.Equal(close, SmbusHealth.IsHeldBy(next));
    }

    [Fact]
    public void An_old_group_cannot_end_the_verdict_of_a_new_one()
    {
        MemoryGroup old = Group(new ScriptedBus(_ => Timeout));
        MemoryGroup next = Group(new ScriptedBus(_ => Timeout));
        old.TryAddDimms(_settings);
        next.TryAddDimms(_settings);

        SmbusHealth.ReportRecovered(old);
        old.Close();
        Assert.True(SmbusHealth.Stuck);
        Assert.Equal(0, _recovered);

        SmbusHealth.ReportRecovered(next);
        Assert.False(SmbusHealth.Stuck);
        Assert.Equal(1, _recovered);
    }

    // Returns once the retry thread has made a read, after which it can only be waiting for the next one.
    private static void WaitForRecheck(ScriptedBus bus)
    {
        int before = bus.Transfers.Count;
        SmbusHealth.RequestRecheck();
        Assert.True(SpinWait.SpinUntil(() => bus.Transfers.Count > before, TimeSpan.FromSeconds(8)));
    }

    // The pass asserts on an exception, which a Debug build turns into a throw of its own.
    private static void WithoutAsserts(Action action)
    {
        TraceListener[] listeners = Trace.Listeners.Cast<TraceListener>().ToArray();
        Trace.Listeners.Clear();
        try
        {
            action();
        }
        finally
        {
            Trace.Listeners.AddRange(listeners);
        }
    }

    [Fact]
    public void Recheck_request_is_dropped_unless_the_bus_is_stuck()
    {
        SmbusHealth.RequestRecheck();
        Assert.False(SmbusHealth.RecheckSignal.WaitOne(0));

        SmbusHealth.MarkStuck(this);
        SmbusHealth.RequestRecheck();
        Assert.True(SmbusHealth.RecheckSignal.WaitOne(0));
    }

    [Fact]
    public void Detection_goes_back_to_waiting_when_the_bus_gets_stuck_again()
    {
        Queue<bool> stuckAfterAdd = new([true, false]);
        bool stuck = true;
        int waits = 0, adds = 0, retries = 0;

        MemoryGroup.RunDetection(() => { adds++; stuck = stuckAfterAdd.Dequeue(); return false; },
                                 () => stuck,
                                 () => { waits++; return true; },
                                 () => { retries++; if (retries == 1) { stuck = true; stuckAfterAdd.Enqueue(false); } });

        Assert.Equal((3, 3, 2), (waits, adds, retries));
    }

    [Fact]
    public void Detection_on_a_bus_that_never_got_stuck_runs_the_usual_retries_once()
    {
        int retries = 0;
        MemoryGroup.RunDetection(() => throw new InvalidOperationException(), () => false, () => throw new InvalidOperationException(), () => retries++);
        Assert.Equal(1, retries);
    }

    [Fact]
    public void Log_line_carries_the_code_and_time_of_all_sixteen_reads()
    {
        List<StuckBusCheck.Read> reads = [];
        for (int i = 0; i < Reads; i++)
            reads.Add(new StuckBusCheck.Read((byte)(0x50 + i % 8), i == 15 ? 0x51 : i == 14 ? NoDevice : Timeout, 90 + i));

        string line = StuckBusCheck.Format(reads, StuckBusCheck.Verdict.NotStuck);

        Assert.Equal("[lhm] RAM bus check, not stuck (address/ms): 0x80070079 50/90 51/91 52/92 53/93 54/94 55/95 56/96 57/97 "
                   + "50/98 51/99 52/100 53/101 54/102 55/103 0x8007000F 56/104 ok 57/105", line);
    }

    [Fact]
    public void A_failed_first_read_logs_one_line_once_and_a_good_one_logs_nothing()
    {
        Assert.Empty(ErrorsWhile(() => Group(new ScriptedBus(n => n == 0 ? 0x51 : NoDevice)).TryAddDimms(_settings)));

        MemoryGroup empty = Group(new ScriptedBus(_ => NoDevice));
        string[] lines = ErrorsWhile(() =>
        {
            empty.TryAddDimms(_settings);
            empty.TryAddDimms(_settings);
        });

        string line = Assert.Single(lines);
        Assert.StartsWith("[lhm] RAM bus check, not stuck (address/ms): 0x8007000F 50/", line);
        Assert.Equal(Reads, line.Split('/').Length - 2);
    }

    private static string[] ErrorsWhile(Action action)
    {
        TextWriter before = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            action();
        }
        finally
        {
            Console.SetError(before);
        }

        return writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    public readonly record struct Transfer(bool IsRead, byte Address, byte Register);

    /// <summary>Answers the n-th transfer with a status, or with a byte when it is not negative.</summary>
    private sealed class ScriptedBus(Func<int, int> answer) : SMBusInterface
    {
        public List<Transfer> Transfers { get; } = [];

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            int result = answer(Transfers.Count);
            Transfers.Add(new Transfer(read_write == I2CConstants.I2C_SMBUS_READ, addr, command));
            if (result < 0)
                return result;

            if (data != null)
                data.ByteData = (byte)result;
            return 0;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data) => -1;
    }

    private sealed class SwitchBus(SMBusInterface stuck, SMBusInterface healthy) : SMBusInterface
    {
        public bool Healthy { get; set; }

        protected override int I2CSMBusXfer(byte addr, byte read_write, byte command, int size, SMBusData data)
        {
            SMBusInterface bus = Healthy ? healthy : stuck;
            return (int)typeof(SMBusInterface).GetMethod(nameof(I2CSMBusXfer), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                                              .Invoke(bus, [addr, read_write, command, size, data])!;
        }

        protected override int I2CXfer(byte addr, byte read_write, int? size, byte[] data) => -1;
    }

    private sealed class LockHandle : SmbusAccessGuard.ISmbusMutexHandle
    {
        private int _waits;
        private Func<int, bool> _grants = _ => true;

        public Func<int, bool> Grants
        {
            set
            {
                _waits = 0;
                _grants = value;
            }
        }

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
        {
            wasAbandoned = false;
            return _grants(_waits++);
        }

        public void Release() { }
    }

    private sealed class NullSettings : LibreHardwareMonitor.Hardware.ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }
}
