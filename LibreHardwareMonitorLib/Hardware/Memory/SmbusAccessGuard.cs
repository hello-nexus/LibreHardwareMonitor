using System;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using RAMSPDToolkit.SPD;

namespace LibreHardwareMonitor.Hardware.Memory;

/// <summary>
/// Exposes whether the last SPD temperature read timed out waiting on the SMBus mutex
/// so callers can count it toward backoff and avoid publishing stale readings as live.
/// </summary>
public interface ISpdDimmStatus
{
    bool LastReadTimedOut { get; }

    /// <summary>
    /// True while a sensor that has given a temperature before fails to read; its value is the last good one meanwhile.
    /// </summary>
    bool LastReadFailed { get; }
}

/// <summary>
/// Acquires the system-wide SMBus mutex around multi-step SPD operations so page-select + read + restore
/// stays atomic against concurrent SMBus users.
/// </summary>
public static class SmbusAccessGuard
{
    public const string MutexName = @"Global\Access_SMBUS.HTP.Method";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly object InitLock = new();
    private static readonly object FreeWaitLock = new();
    private static bool _initAttempted;
    private static ISmbusMutexHandle _realHandle;

    internal interface ISmbusMutexHandle
    {
        // A signaled stop handle wins over a free lock: false, and the lock is not taken.
        bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops);

        void Release();
    }

    internal static ISmbusMutexHandle TestHandle { get; set; }

    internal static ISmbusMutexHandle CreateNamedHandleForTest(string name)
    {
        Mutex mutex = CreateOrOpenExistingMutex(name);
        return mutex != null ? new RealSmbusMutexHandle(mutex) : null;
    }

    public static bool TryRun(Action action, TimeSpan? timeout = null)
    {
        return TryRun(() =>
        {
            action();
            return true;
        }, out _, timeout);
    }

    public static bool TryRun<T>(Func<T> func, out T result, TimeSpan? timeout = null) => TryRun(func, out result, timeout, []);

    /// <summary>
    /// One hold of the lock for RAM detection. After <see cref="StopDetection"/> it is refused, also while it waits
    /// for the lock, and SPD reads inside it end with an <see cref="OperationCanceledException"/>.
    /// </summary>
    internal static bool TryRunDetection<T>(Func<T> func, out T result)
    {
        result = default;
        if (MemoryGroup.DetectionStopped)
            return false;

        SPDAccessor.StopsReads = true;
        try
        {
            return TryRun(func, out result, null, MemoryGroup.DetectionStop);
        }
        finally
        {
            SPDAccessor.StopsReads = false;
        }
    }

    private static bool TryRun<T>(Func<T> func, out T result, TimeSpan? timeout, params WaitHandle[] stops)
    {
        result = default;
        ISmbusMutexHandle handle = ResolveHandle();
        if (handle == null)
        {
            if (IsWindows())
                return false;

            result = func();
            return true;
        }

        if (!handle.TryWait(timeout ?? DefaultTimeout, out _, stops))
            return false;

        try
        {
            result = func();
            return true;
        }
        finally
        {
            handle.Release();
        }
    }

    /// <summary>
    /// Stops RAM detection in this process for good, for a host about to exit: no slot is probed after this.
    /// Waits up to <paramref name="timeout"/> for a pass or a wait for the lock in progress; true when
    /// detection no longer owns the lock and cannot take it again.
    /// </summary>
    public static bool StopDetection(TimeSpan timeout)
    {
        MemoryGroup.DetectionStopped = true;
        var elapsed = Stopwatch.StartNew();
        if (!MemoryGroup.WaitForDetectionPass(timeout))
            return false;

        TimeSpan remaining = timeout - elapsed.Elapsed;
        if (!Monitor.TryEnter(FreeWaitLock, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
            return false;

        Monitor.Exit(FreeWaitLock);
        return true;
    }

    /// <summary>
    /// Blocks until the SMBus lock can be taken, releases it at once and returns true; false when
    /// cancelled, when detection is stopped or when there is no lock to wait on. Wakes as soon as the
    /// lock frees up.
    /// </summary>
    internal static bool WaitUntilFree(CancellationToken token)
    {
        ISmbusMutexHandle handle = ResolveHandle();
        if (handle == null)
            return false;

        // Held until the release, so StopDetection sees the lock let go.
        lock (FreeWaitLock)
        {
            while (!token.IsCancellationRequested && !MemoryGroup.DetectionStopped)
            {
                if (handle.TryWait(WaitSlice, out _, MemoryGroup.DetectionStop, token.WaitHandle))
                {
                    handle.Release();
                    return !token.IsCancellationRequested;
                }
            }
        }

        return false;
    }

    // Longest single wait on the lock while it stays busy.
    internal static TimeSpan WaitSlice { get; set; } = TimeSpan.FromSeconds(5);

    private static ISmbusMutexHandle ResolveHandle()
    {
        ISmbusMutexHandle test = TestHandle;
        if (test != null)
            return test;

        if (!IsWindows())
            return null;

        if (Volatile.Read(ref _initAttempted))
            return Volatile.Read(ref _realHandle);

        lock (InitLock)
        {
            if (!_initAttempted)
            {
                Mutex mutex = CreateOrOpenExistingMutex(MutexName);
                if (mutex != null)
                {
                    Volatile.Write(ref _realHandle, new RealSmbusMutexHandle(mutex));
                }
                else
                {
                    Console.Error.WriteLine($"[lhm] failed to open or create {MutexName}; skipping SPD reads");
                }

                Volatile.Write(ref _initAttempted, true);
            }

            return _realHandle;
        }
    }

    private static bool IsWindows()
    {
#if WINDOWS
        return true;
#elif NETFRAMEWORK
        return Environment.OSVersion.Platform == PlatformID.Win32NT;
#else
        return System.OperatingSystem.IsWindows();
#endif
    }

    private static Mutex CreateOrOpenExistingMutex(string name)
    {
        try
        {
            var worldRule = new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                MutexRights.FullControl,
                AccessControlType.Allow);
            var mutexSecurity = new MutexSecurity();
            mutexSecurity.AddAccessRule(worldRule);

#if NETFRAMEWORK
            return new Mutex(false, name, out _, mutexSecurity);
#else
            return MutexAcl.Create(false, name, out _, mutexSecurity);
#endif
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                return Mutex.OpenExisting(name);
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private sealed class RealSmbusMutexHandle(Mutex mutex) : ISmbusMutexHandle
    {
        public bool TryWait(TimeSpan timeout, out bool wasAbandoned, params WaitHandle[] stops)
        {
            wasAbandoned = false;
            try
            {
                return WaitHandle.WaitAny([.. stops, mutex], timeout) == stops.Length;
            }
            catch (AbandonedMutexException)
            {
                wasAbandoned = true;
                return true;
            }
        }

        public void Release()
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException ex)
            {
                Trace.WriteLine($"[lhm] SMBus mutex release failed: {ex.Message}");
                Console.Error.WriteLine($"[lhm] SMBus mutex release failed: {ex.Message}");
            }
        }
    }
}
