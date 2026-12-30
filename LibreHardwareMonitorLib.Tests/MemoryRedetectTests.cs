using System;
using System.Collections.Generic;
using System.Threading;
using LibreHardwareMonitor.Hardware.Memory;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

[Collection("SmbusAccessGuard")]
public class MemoryRedetectTests : IDisposable
{
    public void Dispose()
    {
        SmbusAccessGuard.TestHandle = null;
        MemoryGroup.DetectionStopped = false;
        SmbusAccessGuard.WaitSlice = TimeSpan.FromSeconds(5);
    }

    private sealed class Rig
    {
        public readonly Queue<(bool Complete, bool Busy)> Attempts = new();
        public bool Busy;
        public int TryAdds, Waits, Sleeps, BusySleeps;
        public bool Cancelled;
        public Func<bool> WaitResult = () => true;
        public readonly List<string> Log = [];

        public bool Run() => MemoryGroup.RunRetries(
            () =>
            {
                TryAdds++;
                (bool complete, bool busy) = Attempts.Dequeue();
                Busy = busy;
                return complete;
            },
            () => Busy,
            delay =>
            {
                Sleeps++;
                if (delay == MemoryGroup.BusyRetryInterval)
                    BusySleeps++;
                return !Cancelled;
            },
            () =>
            {
                Waits++;
                return WaitResult();
            },
            () => Cancelled,
            Log.Add);
    }

    [Fact]
    public void Quick_retry_success_never_waits_for_the_lock()
    {
        var rig = new Rig();
        rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((true, false));

        Assert.True(rig.Run());
        Assert.Equal(2, rig.TryAdds);
        Assert.Equal(0, rig.Waits);
        Assert.Empty(rig.Log);
    }

    [Fact]
    public void No_ram_found_without_a_busy_lock_stops_after_the_quick_retries_as_before()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, false));

        Assert.False(rig.Run());
        Assert.Equal(MemoryGroup.QuickRetries, rig.TryAdds);
        Assert.Equal(0, rig.Waits);
        Assert.Equal([MemoryGroup.FormatRetryExhaustedLog(false)], rig.Log);
    }

    [Fact]
    public void Busy_lock_through_the_quick_retries_detects_again_once_the_lock_frees_up()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((true, false));

        Assert.True(rig.Run());
        Assert.Equal(MemoryGroup.QuickRetries + 1, rig.TryAdds);
        Assert.Equal(1, rig.Waits);
        Assert.Equal(0, rig.BusySleeps);
        Assert.Equal(2, rig.Log.Count);
        Assert.Contains("detecting again once it frees up", rig.Log[0]);
        Assert.Contains("complete after the SMBus freed up", rig.Log[1]);
    }

    [Fact]
    public void Lock_taken_again_before_detection_waits_again_no_more_than_once_per_interval()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries + 3; i++)
            rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((true, false));

        Assert.True(rig.Run());
        Assert.Equal(4, rig.Waits);
        Assert.Equal(3, rig.BusySleeps);
    }

    [Fact]
    public void Partial_detection_with_busy_slots_keeps_going_until_complete()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((true, false));

        Assert.True(rig.Run());
        Assert.Equal(2, rig.Waits);
    }

    [Fact]
    public void No_lock_to_wait_on_stops_and_says_the_bus_was_busy()
    {
        var rig = new Rig { WaitResult = () => false };
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, true));

        Assert.False(rig.Run());
        Assert.Equal(MemoryGroup.FormatRetryExhaustedLog(true), rig.Log[^1]);
    }

    [Fact]
    public void Bus_detection_refused_by_the_lock_counts_as_busy_not_as_no_ram()
    {
        SmbusAccessGuard.TestHandle = new StepMutexHandle(busyWaits: int.MaxValue);
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [], busesDetected: false);

        Assert.False(group.TryAddDimms(settings));
        Assert.True(group.HadLockTimeout);
        Assert.Equal(2, group.Hardware.Count);
    }

    [Fact]
    public void Busy_then_no_ram_stops_and_logs_no_dimms()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, true));
        rig.Attempts.Enqueue((false, false));

        Assert.False(rig.Run());
        Assert.Equal(1, rig.Waits);
        Assert.Equal(MemoryGroup.FormatRetryExhaustedLog(false), rig.Log[^1]);
    }

    [Fact]
    public void Close_while_waiting_for_the_lock_stops_without_another_detection()
    {
        var rig = new Rig();
        for (int i = 0; i < MemoryGroup.QuickRetries; i++)
            rig.Attempts.Enqueue((false, true));
        rig.WaitResult = () =>
        {
            rig.Cancelled = true;
            return false;
        };

        Assert.False(rig.Run());
        Assert.Equal(MemoryGroup.QuickRetries, rig.TryAdds);
        Assert.Single(rig.Log);
    }

    [Fact]
    public void Close_during_the_quick_retries_stops_at_once()
    {
        var rig = new Rig { Cancelled = true };

        Assert.False(rig.Run());
        Assert.Equal(0, rig.TryAdds);
        Assert.Empty(rig.Log);
    }

    [Fact]
    public void WaitUntilFree_takes_and_releases_the_lock_once_it_is_free()
    {
        var handle = new StepMutexHandle(busyWaits: 2);
        SmbusAccessGuard.TestHandle = handle;
        SmbusAccessGuard.WaitSlice = TimeSpan.FromMilliseconds(1);

        Assert.True(SmbusAccessGuard.WaitUntilFree(CancellationToken.None));
        Assert.Equal(3, handle.Waits);
        Assert.Equal(1, handle.Releases);
    }

    [Fact]
    public void WaitUntilFree_returns_false_when_cancelled_while_the_lock_stays_busy()
    {
        using var cts = new CancellationTokenSource();
        var handle = new StepMutexHandle(busyWaits: int.MaxValue) { OnWait = n => { if (n == 3) cts.Cancel(); } };
        SmbusAccessGuard.TestHandle = handle;
        SmbusAccessGuard.WaitSlice = TimeSpan.FromMilliseconds(1);

        Assert.False(SmbusAccessGuard.WaitUntilFree(cts.Token));
        Assert.Equal(3, handle.Waits);
        Assert.Equal(0, handle.Releases);
    }

    [Fact]
    public void A_closing_group_leaves_the_remaining_slots_unprobed()
    {
        List<MemoryGroup.PendingSlot> slots = [new(null, 0x50), new(null, 0x51)];
        List<LibreHardwareMonitor.Hardware.Hardware> additions = [];

        Assert.False(MemoryGroup.ProbePendingSlots(slots, new NullSettings(), additions, 0, out _, () => true));
        Assert.Empty(additions);
        Assert.Equal(2, slots.Count);
    }

    [Fact]
    public void Stopped_detection_never_takes_the_lock_again()
    {
        var handle = new StepMutexHandle(busyWaits: 0);
        SmbusAccessGuard.TestHandle = handle;
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(null, 0x50)], busesDetected: false);

        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.Zero));

        Assert.False(group.TryAddDimms(settings));
        Assert.Equal(0, handle.Waits);
    }

    [Fact]
    public void Stopping_detection_waits_for_the_slot_in_progress_and_leaves_the_rest_unprobed()
    {
        using var inSlot = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var handle = new StepMutexHandle(busyWaits: int.MaxValue)
        {
            OnWait = _ =>
            {
                inSlot.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        SmbusAccessGuard.TestHandle = handle;
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(null, 0x50), new(null, 0x51)]);
        var pass = new Thread(() => group.TryAddDimms(settings)) { IsBackground = true };
        pass.Start();
        Assert.True(inSlot.Wait(TimeSpan.FromSeconds(10)));

        Assert.False(SmbusAccessGuard.StopDetection(TimeSpan.Zero));
        release.Set();
        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(10)));

        Assert.True(pass.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, handle.Waits);
    }

    [Fact]
    public void Stopping_detection_wakes_a_wait_for_the_lock_and_never_takes_it()
    {
        using var waiting = new ManualResetEventSlim();
        var handle = new StepMutexHandle(busyWaits: 0) { OnWait = _ => waiting.Set(), Block = true };
        SmbusAccessGuard.TestHandle = handle;
        bool free = true;
        var retry = new Thread(() => free = SmbusAccessGuard.WaitUntilFree(CancellationToken.None)) { IsBackground = true };
        retry.Start();
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(10)));

        Assert.True(retry.Join(TimeSpan.FromSeconds(10)));
        Assert.False(free);
        Assert.Equal(1, handle.Waits);
        Assert.Equal(0, handle.Releases);
        Assert.False(SmbusAccessGuard.WaitUntilFree(CancellationToken.None));
        Assert.Equal(1, handle.Waits);
    }

    [Fact]
    public void Stopping_detection_ends_a_pass_that_waits_for_the_lock()
    {
        using var waiting = new ManualResetEventSlim();
        var handle = new StepMutexHandle(busyWaits: 0) { OnWait = _ => waiting.Set(), Block = true };
        SmbusAccessGuard.TestHandle = handle;
        var settings = new NullSettings();
        var group = new MemoryGroup(settings, [new(null, 0x50), new(null, 0x51)]);
        var pass = new Thread(() => group.TryAddDimms(settings)) { IsBackground = true };
        pass.Start();
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(5)));

        Assert.True(pass.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, handle.Waits);
        Assert.Equal(0, handle.Releases);
    }

    [Fact]
    public void Stopping_detection_waits_until_a_lock_taken_by_the_retry_wait_is_released()
    {
        using var taken = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var handle = new StepMutexHandle(busyWaits: 0)
        {
            OnRelease = () =>
            {
                taken.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        SmbusAccessGuard.TestHandle = handle;
        var retry = new Thread(() => SmbusAccessGuard.WaitUntilFree(CancellationToken.None)) { IsBackground = true };
        retry.Start();
        Assert.True(taken.Wait(TimeSpan.FromSeconds(10)));

        Assert.False(SmbusAccessGuard.StopDetection(TimeSpan.Zero));
        release.Set();
        Assert.True(SmbusAccessGuard.StopDetection(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, handle.Releases);
        Assert.True(retry.Join(TimeSpan.FromSeconds(10)));
    }

    private sealed class NullSettings : LibreHardwareMonitor.Hardware.ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }

    private sealed class StepMutexHandle(int busyWaits) : SmbusAccessGuard.ISmbusMutexHandle
    {
        public int Waits { get; private set; }
        public int Releases { get; private set; }
        public Action<int> OnWait { get; init; }
        public Action OnRelease { get; init; }
        public bool Block { get; init; }

        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
        {
            wasAbandoned = false;
            Waits++;
            OnWait?.Invoke(Waits);
            if (Block)
                return WaitHandle.WaitAny(stops, TimeSpan.FromSeconds(10)) == WaitHandle.WaitTimeout;

            return Waits > busyWaits;
        }

        public void Release()
        {
            OnRelease?.Invoke();
            Releases++;
        }
    }
}
