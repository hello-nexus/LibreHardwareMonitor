using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.I2CSMBus.Interop.PawnIO;
using RAMSPDToolkit.I2CSMBus.Interop.Shared;
using RAMSPDToolkit.SPD.Interop.Shared;

namespace LibreHardwareMonitor.Hardware.Memory;

/// <summary>
/// Whether the RAM bus only times out, so a host can keep other SMBus users off it until it answers again.
/// </summary>
public static class SmbusHealth
{
    // The memory group whose check found the bus stuck; only that group can end the verdict.
    private static object _owner;

    /// <summary>True while RAM detection is skipped because every read timed out.</summary>
    public static bool Stuck => Volatile.Read(ref _owner) != null;

    /// <summary>Raised on the detection thread once a stuck bus answered and the RAM scan that followed has ended.</summary>
    public static event Action Recovered;

    /// <summary>Checks a stuck bus again now instead of at the next interval; does nothing otherwise.</summary>
    public static void RequestRecheck()
    {
        if (Stuck)
            RecheckSignal.Set();
    }

    internal static AutoResetEvent RecheckSignal { get; } = new(false);

    internal static void MarkStuck(object owner) => Volatile.Write(ref _owner, owner);

    internal static bool IsHeldBy(object owner) => ReferenceEquals(Volatile.Read(ref _owner), owner);

    /// <summary>Drops the owner's verdict without reporting a recovery, for a group that stops watching the bus; false when the verdict is not the owner's.</summary>
    internal static bool Clear(object owner) => ReferenceEquals(Interlocked.CompareExchange(ref _owner, null, owner), owner);

    internal static void ReportRecovered(object owner)
    {
        if (!Clear(owner))
            return;

        try
        {
            Recovered?.Invoke();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[lhm] RAM bus recovery handler failed: {ex.Message}");
        }
    }
}

/// <summary>Tells a RAM bus on which every transfer times out from one that answers in any other way. Issues reads only.</summary>
internal static class StuckBusCheck
{
    internal enum Verdict
    {
        /// <summary>Anything but a full set of timeouts: detection runs as usual.</summary>
        NotStuck,
        Stuck
    }

    internal const int Rounds = 2;
    internal const int TimeoutStatus = -SharedConstants.S_TIMEOUT;

    // Only the I801 module's timeout status is known to mean a stuck controller.
    internal static bool IsI801(SMBusInterface bus) => bus is SMBusPawnIO { PawnIOSMBusIdentifier: PawnIOSMBusIdentifier.I801 };

    internal readonly struct Read(byte address, int? status, long milliseconds)
    {
        public byte Address { get; } = address;

        /// <summary>Null when the SMBus lock was refused, so no transfer was made.</summary>
        public int? Status { get; } = status;

        public long Milliseconds { get; } = milliseconds;
    }

    /// <summary>
    /// Reads register 0 of every RAM address, twice, until a read does not time out. A refused lock always ends it.
    /// </summary>
    /// <param name="bus">The I801 bus.</param>
    /// <param name="stop">Ends the check before the next read.</param>
    /// <param name="reads">Receives every read made.</param>
    /// <param name="readAll">After a failed first read, make every read, so the log shows what each one returned.</param>
    internal static Verdict Run(SMBusInterface bus, Func<bool> stop, List<Read> reads, bool readAll)
    {
        for (int round = 0; round < Rounds; round++)
        {
            for (byte address = SPDConstants.SPD_BEGIN; address <= SPDConstants.SPD_END; address++)
            {
                if (stop())
                    return Verdict.NotStuck;

                Read read = ReadOnce(bus, address);
                reads.Add(read);
                if (read.Status == null || (read.Status != TimeoutStatus && (!readAll || reads[0].Status >= 0)))
                    return Verdict.NotStuck;
            }
        }

        return reads.All(r => r.Status == TimeoutStatus) ? Verdict.Stuck : Verdict.NotStuck;
    }

    internal static Read ReadOnce(SMBusInterface bus, byte address)
    {
        var clock = Stopwatch.StartNew();
        // Refused once detection is stopped, also while it waits for the lock.
        return SmbusAccessGuard.TryRunDetection(() => bus.i2c_smbus_read_byte_data(address, 0), out int status)
            ? new Read(address, status, clock.ElapsedMilliseconds)
            : new Read(address, null, clock.ElapsedMilliseconds);
    }

    /// <summary>True when a read shows the controller works again; a refused lock says nothing about it.</summary>
    internal static bool IsAnswer(Read read) => read.Status is { } status && status != TimeoutStatus && status != -SharedConstants.EBUSY;

    /// <summary>One line with every read in order, consecutive reads with the same result sharing its code; null when the first read answered.</summary>
    internal static string Format(IReadOnlyList<Read> reads, Verdict verdict)
    {
        if (reads.Count == 0 || reads[0].Status >= 0)
            return null;

        var line = new StringBuilder("[lhm] RAM bus check, ").Append(verdict == Verdict.Stuck ? "stuck" : "not stuck").Append(" (address/ms):");
        string last = null;
        foreach (Read read in reads)
        {
            string result = read.Status switch
            {
                null => "lock busy",
                >= 0 => "ok",
                { } code => $"0x{code:X8}"
            };
            if (result != last)
                line.Append(' ').Append(result);

            last = result;
            line.Append($" {read.Address:X2}/{read.Milliseconds}");
        }

        return line.ToString();
    }

    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan SlowRecheckInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RecheckSlowdownAfter = TimeSpan.FromMinutes(3);

    /// <summary>Repeats one read until the bus answers; false when cancelled.</summary>
    /// <param name="read">Makes the read; true when the bus answered.</param>
    /// <param name="sleep">Waits the given time or until a recheck is requested; false when cancelled.</param>
    /// <param name="cancelled">Whether detection is ending.</param>
    /// <param name="waited">Time since the bus got stuck.</param>
    internal static bool WaitForAnswer(Func<bool> read, Func<TimeSpan, bool> sleep, Func<bool> cancelled, Func<TimeSpan> waited)
    {
        while (true)
        {
            TimeSpan delay = waited() < RecheckSlowdownAfter ? RecheckInterval : SlowRecheckInterval;
            if (!sleep(delay) || cancelled())
                return false;

            if (read())
                return true;
        }
    }
}
