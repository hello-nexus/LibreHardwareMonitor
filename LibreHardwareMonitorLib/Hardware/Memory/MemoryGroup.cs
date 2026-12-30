// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.SPD;
using RAMSPDToolkit.SPD.Enums;
using RAMSPDToolkit.SPD.Interop.Shared;
using RAMSPDToolkit.Windows.Driver;

namespace LibreHardwareMonitor.Hardware.Memory;

internal class MemoryGroup : IGroup, IHardwareChanged
{
    private static readonly object _lock = new();
    private static volatile bool _detectionStopped;
    internal static readonly ManualResetEvent DetectionStop = new(false);
    private List<Hardware> _hardware = [];

    private CancellationTokenSource _cancellationTokenSource;
    private Exception _lastException;
    private bool _disposed = false;
    private volatile bool _closing;
    private bool _busesDetected = false;
    private bool _hadLockTimeout = false;
    private volatile bool _stuck;
    private bool _busCheckLogged;
    private string _recheckFailureLogged;
    private string _scanFailureLogged;
    private readonly List<PendingSlot> _pendingSlots = [];
    private readonly Func<SMBusInterface, bool> _isI801 = StuckBusCheck.IsI801;

    public MemoryGroup(ISettings settings)
    {
        if (DriverManager.Driver is null || !DriverManager.Driver.IsOpen)
        {
            // Assign implementation of IDriver.
            DriverManager.Driver = new RAMSPDToolkitDriver();
            SMBusManager.UseWMI = false;
        }

        _hardware.Add(new VirtualMemory(settings));
        _hardware.Add(new TotalMemory(settings));

        if (DriverManager.Driver == null || !DriverManager.LoadDriver())
        {
            return;
        }

        if (!TryAddDimms(settings))
        {
            StartRetryTask(settings);
        }
    }

    internal MemoryGroup(ISettings settings, IEnumerable<PendingSlot> preloadedSlots, bool busesDetected = true, Func<SMBusInterface, bool> isI801 = null)
    {
        if (isI801 != null)
            _isI801 = isI801;

        _hardware.Add(new VirtualMemory(settings));
        _hardware.Add(new TotalMemory(settings));
        _busesDetected = busesDetected;
        _pendingSlots.AddRange(preloadedSlots);
    }

#pragma warning disable 67
    public event HardwareEventHandler HardwareAdded;
    public event HardwareEventHandler HardwareRemoved;
#pragma warning restore 67

    public IReadOnlyList<IHardware> Hardware => _hardware;

    public string GetReport()
    {
        StringBuilder report = new();
        report.AppendLine("Memory Report:");
        if (_lastException != null)
        {
            report.AppendLine($"Error while detecting memory: {_lastException.Message}");
        }

        foreach (Hardware hardware in _hardware)
        {
            report.AppendLine($"{hardware.Name} ({hardware.Identifier}):");
            report.AppendLine();
            foreach (ISensor sensor in hardware.Sensors)
            {
                report.AppendLine($"{sensor.Name}: {sensor.Value?.ToString() ?? "No value"}");
            }
        }

        return report.ToString();
    }

    public void Close()
    {
        _closing = true;
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;

        lock (_lock)
        {
            foreach (Hardware ram in _hardware)
                ram.Close();

            _hardware = [];
            _disposed = true;

            _stuck = false;
            SmbusHealth.Clear(this);
        }
    }

    internal static bool DetectionStopped
    {
        get => _detectionStopped;
        set
        {
            _detectionStopped = value;
            SPDAccessor.ReadsStopped = value;
            if (value)
                DetectionStop.Set();
            else
                DetectionStop.Reset();
        }
    }

    internal static bool WaitForDetectionPass(TimeSpan timeout)
    {
        if (!Monitor.TryEnter(_lock, timeout))
            return false;

        Monitor.Exit(_lock);
        return true;
    }

    internal bool Stuck => _stuck;

    internal bool TryAddDimms(ISettings settings)
    {
        bool complete = TryAddDimms(settings, out bool recovered);

        // Outside the lock and after the scan, so a host that rescans the bus on this does not collide with it.
        // Close or shutdown may have come in between.
        if (recovered && !Stopping())
            SmbusHealth.ReportRecovered(this);

        return complete;
    }

    private bool TryAddDimms(ISettings settings, out bool recovered)
    {
        recovered = false;
        try
        {
            lock (_lock)
            {
                if (_disposed || _detectionStopped)
                {
                    return false;
                }

                if (!_busesDetected)
                {
                    // DetectSMBuses runs at most once per MemoryGroup: it clears RegisteredSMBuses
                    // and reloads PawnIO modules, so retries must never re-run it while DIMMs exist.
                    // Bus detection takes the SMBus lock itself and finds no bus when it is refused,
                    // so take it here first: a refusal then counts as busy, not as no RAM.
                    if (!SmbusAccessGuard.TryRunDetection(() => { SMBusManager.DetectSMBuses(); return true; }, out _))
                    {
                        _hadLockTimeout = true;
                        return false;
                    }

                    if (SMBusManager.RegisteredSMBuses.Count == 0)
                    {
                        _hadLockTimeout = false;
                        return false;
                    }

                    _busesDetected = true;
                    foreach (SMBusInterface smbus in SMBusManager.RegisteredSMBuses)
                    {
                        for (byte i = SPDConstants.SPD_BEGIN; i <= SPDConstants.SPD_END; ++i)
                            _pendingSlots.Add(new PendingSlot(smbus, i));
                    }
                }

                int existingDimmCount = 0;
                foreach (Hardware hardware in _hardware)
                {
                    if (hardware is DimmMemory)
                        existingDimmCount++;
                }

                List<Hardware> additions = [];
                if (existingDimmCount == 0 && IsBusStuck(settings, additions))
                {
                    _hadLockTimeout = false;
                    _stuck = true;
                    SmbusHealth.MarkStuck(this);
                    return false;
                }

                bool complete = ProbePendingSlots(_pendingSlots, settings, additions, existingDimmCount, out bool hadLockTimeout, Stopping);
                _hadLockTimeout = hadLockTimeout;
                if (additions.Count > 0)
                {
                    _hardware = [.. _hardware, .. additions];
                    foreach (Hardware hardware in additions)
                        HardwareAdded?.Invoke(hardware);
                }

                // A pass that was cut short or found nothing for want of the lock has not scanned the bus yet.
                recovered = SmbusHealth.IsHeldBy(this) && !Stopping() && (additions.Count > 0 || !hadLockTimeout);
                _stuck = false;
                _scanFailureLogged = null;
                return complete;
            }
        }
        catch (Exception ex)
        {
            _lastException = ex;
            // A pass that threw failed for its own reason; a stale busy flag would keep the retry loop going.
            _hadLockTimeout = false;
            // The scan that ends a stuck verdict has not finished, so the verdict stays and the scan is tried again.
            _stuck = SmbusHealth.IsHeldBy(this);
            if (_stuck)
                LogFailure("RAM scan after a stuck bus", ex, ref _scanFailureLogged);

            Debug.Assert(false, "Exception while detecting RAM: " + ex.Message);
        }

        return false;
    }

    /// <summary>
    /// True when the I801 bus timed out on every read and no other bus holds a stick. Sticks found while
    /// looking go to <paramref name="additions" />.
    /// </summary>
    private bool IsBusStuck(ISettings settings, List<Hardware> additions)
    {
        SMBusInterface bus = null;
        foreach (PendingSlot slot in _pendingSlots)
        {
            if (slot.Bus != null && _isI801(slot.Bus))
            {
                bus = slot.Bus;
                break;
            }
        }

        if (bus == null)
            return false;

        List<StuckBusCheck.Read> reads = [];
        bool stuck = StuckBusCheck.Run(bus, Stopping, reads, readAll: !_busCheckLogged) == StuckBusCheck.Verdict.Stuck;
        if (!_busCheckLogged || (stuck && !_stuck))
        {
            _busCheckLogged = true;
            string line = StuckBusCheck.Format(reads, stuck ? StuckBusCheck.Verdict.Stuck : StuckBusCheck.Verdict.NotStuck);
            if (line != null)
                Console.Error.WriteLine(line);
        }

        if (!stuck)
            return false;

        List<PendingSlot> others = _pendingSlots.FindAll(slot => slot.Bus != bus);
        if (others.Count == 0)
            return true;

        ProbePendingSlots(others, settings, additions, 0, out bool othersBusy, Stopping);
        if (additions.Count == 0)
            return !othersBusy;

        _pendingSlots.RemoveAll(slot => slot.Bus != bus);
        _pendingSlots.AddRange(others);
        return false;
    }

    private bool Stopping() => _closing || _detectionStopped;

    // Repeats at every recheck, so only a new message, or one that returns after a success, is worth a line.
    private static void LogFailure(string what, Exception ex, ref string lastLogged)
    {
        string line = $"[lhm] {what} failed, trying again: {ex.GetType().Name}: {ex.Message}";
        if (line == lastLogged)
            return;

        lastLogged = line;
        Console.Error.WriteLine(line);
    }

    /// <summary>One read of a stuck bus, under the lock that <see cref="Close" /> and shutdown wait on.</summary>
    internal bool BusAnswers()
    {
        lock (_lock)
        {
            if (_disposed || Stopping())
                return false;

            try
            {
                foreach (PendingSlot slot in _pendingSlots)
                {
                    if (slot.Bus == null || !_isI801(slot.Bus))
                        continue;

                    if (!StuckBusCheck.IsAnswer(StuckBusCheck.ReadOnce(slot.Bus, slot.Address)))
                        return false;

                    break;
                }
            }
            catch (Exception ex)
            {
                // On the retry thread: letting this out would end the rechecks and leave the bus marked stuck for good.
                LogFailure("RAM bus recheck", ex, ref _recheckFailureLogged);
                return false;
            }

            _recheckFailureLogged = null;
            return true;
        }
    }

    internal Task RetryTask { get; private set; } = Task.CompletedTask;

    internal void StartRetryTask(ISettings settings)
    {
        _cancellationTokenSource = new CancellationTokenSource();
        CancellationToken token = _cancellationTokenSource.Token;

        // A dedicated thread: while the lock stays busy it blocks on the SMBus mutex itself.
        RetryTask = Task.Factory.StartNew(() =>
        {
            try
            {
                bool Cancelled() => token.IsCancellationRequested || _detectionStopped;
                WaitHandle[] wakeups = [token.WaitHandle, DetectionStop, SmbusHealth.RecheckSignal];
                var stuckFor = Stopwatch.StartNew();
                bool answerLogged = false;

                RunDetection(() => TryAddDimms(settings),
                             () => _stuck,
                             () =>
                             {
                                 if (!StuckBusCheck.WaitForAnswer(BusAnswers, delay => WaitHandle.WaitAny(wakeups, delay) is not (0 or 1), Cancelled, () => stuckFor.Elapsed))
                                     return false;

                                 if (!answerLogged)
                                     Console.Error.WriteLine("[lhm] stuck RAM bus answered; detecting RAM");

                                 answerLogged = true;
                                 return true;
                             },
                             () =>
                             {
                                 RunRetries(() => TryAddDimms(settings),
                                            () => _hadLockTimeout,
                                            delay => !_stuck && !token.WaitHandle.WaitOne(delay),
                                            () => SmbusAccessGuard.WaitUntilFree(token),
                                            () => _stuck || Cancelled(),
                                            message => Console.Error.WriteLine(message));
                                 stuckFor.Restart();
                                 answerLogged = false;
                             });
            }
            catch (ObjectDisposedException)
            {
                // Closed while waiting.
            }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Alternates between waiting for a stuck bus to answer and the usual retries, which end early when the bus gets stuck.</summary>
    internal static void RunDetection(Func<bool> tryAdd, Func<bool> stuck, Func<bool> waitForAnswer, Action runRetries)
    {
        while (true)
        {
            if (stuck())
            {
                if (!waitForAnswer() || tryAdd())
                    return;

                if (stuck())
                    continue;
            }

            runRetries();
            if (!stuck())
                return;
        }
    }

    internal const int QuickRetries = 4;
    internal static readonly TimeSpan QuickRetryDelay = TimeSpan.FromSeconds(2.5);
    internal static readonly TimeSpan BusyRetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The quick boot retries, then, while detection keeps failing only because another program holds
    /// the SMBus lock, one more detection each time the lock frees up, at most one per
    /// <see cref="BusyRetryInterval" />. Never reads without the lock.
    /// </summary>
    /// <param name="tryAdd">Runs one detection pass; true when nothing is left to detect.</param>
    /// <param name="hadLockTimeout">Whether the last pass was refused the lock.</param>
    /// <param name="sleep">Waits the given time; false when cancelled.</param>
    /// <param name="waitUntilFree">Blocks until the lock can be taken (it is released at once); false when cancelled.</param>
    /// <param name="cancelled">Whether the group is closing.</param>
    /// <param name="log">Receives one line per outcome.</param>
    internal static bool RunRetries(Func<bool> tryAdd, Func<bool> hadLockTimeout, Func<TimeSpan, bool> sleep, Func<bool> waitUntilFree, Func<bool> cancelled, Action<string> log)
    {
        for (int i = 0; i < QuickRetries; i++)
        {
            if (!sleep(QuickRetryDelay))
                return false;

            if (tryAdd())
                return true;
        }

        if (cancelled())
            return false;

        if (!hadLockTimeout())
        {
            log(FormatRetryExhaustedLog(false));
            return false;
        }

        log("[lhm] RAM detection refused: SMBus busy; detecting again once it frees up");
        while (true)
        {
            if (!waitUntilFree())
            {
                if (!cancelled())
                    log(FormatRetryExhaustedLog(true));

                return false;
            }

            if (cancelled())
                return false;

            if (tryAdd())
            {
                log("[lhm] RAM detection complete after the SMBus freed up");
                return true;
            }

            if (cancelled())
                return false;

            if (!hadLockTimeout())
            {
                log(FormatRetryExhaustedLog(false));
                return false;
            }

            if (!sleep(BusyRetryInterval))
                return false;
        }
    }

    internal bool HadLockTimeout => _hadLockTimeout;

    internal static string FormatRetryExhaustedLog(bool hadLockTimeout) => hadLockTimeout
        ? "[lhm] RAM sensors unavailable: SMBus busy during detection"
        : "[lhm] RAM sensors unavailable: no DIMMs detected after retries";

    private const byte Ddr5VirtualPageRegister = 11;
    private const byte Ddr5PageMask = 0x07;
    private const int PageResetMaxAttempts = 5;

    internal readonly struct PendingSlot(SMBusInterface bus, byte address)
    {
        public SMBusInterface Bus { get; } = bus;
        public byte Address { get; } = address;
    }

    internal static bool ProbePendingSlots(List<PendingSlot> pendingSlots, ISettings settings, List<Hardware> additions, int existingDimmCount = 0)
        => ProbePendingSlots(pendingSlots, settings, additions, existingDimmCount, out _);

    internal static bool ProbePendingSlots(List<PendingSlot> pendingSlots, ISettings settings, List<Hardware> additions, int existingDimmCount, out bool hadLockTimeout, Func<bool> stop = null)
    {
        List<PendingSlot> remaining = [];

        foreach (PendingSlot slot in pendingSlots)
        {
            // Close waits on this pass, and each slot can wait out the lock timeout.
            if (stop?.Invoke() == true)
            {
                remaining.Add(slot);
                continue;
            }

            try
            {
                if (!SmbusAccessGuard.TryRunDetection(() => new SPDDetector(slot.Bus, slot.Address), out SPDDetector detector))
                {
                    remaining.Add(slot);
                    continue;
                }

                if (detector.Accessor == null)
                    continue;

                DimmMemory memory = CreateDimmMemory(slot.Bus, slot.Address, detector.Accessor, settings);
                if (memory != null)
                    additions.Add(memory);
                else
                    remaining.Add(slot);
            }
            catch (OperationCanceledException)
            {
                // Detection was stopped inside a read; the lock is free again and no page was left changed.
                remaining.Add(slot);
            }
        }

        hadLockTimeout = remaining.Count > 0;

        if (existingDimmCount + additions.Count == 0)
        {
            // Keep slots queued for boot-time retry when transient SPD reads yield zero DIMMs.
            return false;
        }

        pendingSlots.Clear();
        pendingSlots.AddRange(remaining);
        return pendingSlots.Count == 0;
    }

    internal static DimmMemory CreateDimmMemory(SMBusInterface bus, byte address, SPDAccessor ram, ISettings settings)
    {
        // Refused once detection is stopped: only this part leaves page 0.
        if (!SmbusAccessGuard.TryRunDetection(() =>
        {
            try
            {
                //Default value
                string name = $"DIMM #{ram.Index}";

                //Check if we can switch to the correct page
                if (ram.ChangePage(PageData.ModulePartNumber))
                    name = $"{ram.GetModuleManufacturerString()} - {ram.ModulePartNumber()} (#{ram.Index})";

                return new DimmMemory(ram, name, new Identifier("memory", "dimm", $"{ram.Index}"), settings);
            }
            finally
            {
                RestorePage0(bus, address, ram);
            }
        }, out DimmMemory memory))
        {
            return null;
        }

        return memory;
    }

    internal static void RestorePage0(SMBusInterface bus, byte address, SPDAccessor ram)
    {
        try
        {
            // Detection reads switch SPD pages (DDR5 page 4 for part number, page 1 for capacity).
            // Restoring page 0 here keeps the hub off non-zero pages across crashes and non-thermal sticks.
            bool restored = ram.ChangePage(PageData.ThermalData);
            for (int attempt = 1; !restored && ram is DDR4AccessorBase && attempt < PageResetMaxAttempts; attempt++)
                restored = ram.ChangePage(PageData.ThermalData);
        }
        catch
        {
        }

        if (ram is not DDR5AccessorBase ddr5)
            return;

        RestoreDdr5Page0(bus, address, ddr5.WriteRecoveryTime);
    }

    private static void RestoreDdr5Page0(SMBusInterface bus, byte address, decimal writeRecoveryTimeMs)
    {
        TimeSpan recoveryDelay = TimeSpan.FromMilliseconds((double)(writeRecoveryTimeMs > 0m ? writeRecoveryTimeMs : 1m));
        try
        {
            for (int attempt = 0; attempt < PageResetMaxAttempts; attempt++)
            {
                int mr11 = bus.i2c_smbus_read_byte_data(address, Ddr5VirtualPageRegister);
                if (mr11 >= 0 && (mr11 & Ddr5PageMask) == 0)
                    return;

                int status = bus.HasSPDWriteProtection
                    ? bus.i2c_smbus_proc_call(address, 1, Ddr5VirtualPageRegister, 0)
                    : bus.i2c_smbus_write_byte_data(address, Ddr5VirtualPageRegister, 0);

                if (status >= 0)
                {
                    Thread.Sleep(recoveryDelay);
                    int verify = bus.i2c_smbus_read_byte_data(address, Ddr5VirtualPageRegister);
                    if (verify >= 0 && (verify & Ddr5PageMask) == 0)
                        return;
                }
                else
                {
                    Thread.Sleep(recoveryDelay);
                }
            }
        }
        catch
        {
            // Never mask a detection exception or crash MemoryGroup if the bus disappears.
        }
    }
}
