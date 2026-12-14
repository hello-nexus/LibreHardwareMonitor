using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace LibreHardwareMonitor.Hardware.Memory;

/// <summary>
/// Acquires the system-wide SMBus mutex around multi-step SPD operations so page-select + read + restore
/// stays atomic and RAMSPDToolkit's inner WorldMutexGuard re-enters cleanly instead of timing out unlocked
/// or leaking ownership on WAIT_ABANDONED.
/// </summary>
public static class SmbusAccessGuard
{
    public const string MutexName = @"Global\Access_SMBUS.HTP.Method";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly object InitLock = new();
    private static ISmbusMutexHandle _realHandle;

    internal interface ISmbusMutexHandle
    {
        bool TryWait(TimeSpan timeout, out bool wasAbandoned);

        void Release();
    }

    // Test seam for deterministic fake-mutex coverage off Windows.
    internal static ISmbusMutexHandle TestHandle { get; set; }

    public static bool TryRun(Action action, TimeSpan? timeout = null)
    {
        return TryRun(() =>
        {
            action();
            return true;
        }, out _, timeout);
    }

    public static bool TryRun<T>(Func<T> func, out T result, TimeSpan? timeout = null)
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

        if (!handle.TryWait(timeout ?? DefaultTimeout, out _))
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

    private static ISmbusMutexHandle ResolveHandle()
    {
        ISmbusMutexHandle test = TestHandle;
        if (test != null)
            return test;

        if (!IsWindows())
            return null;

        ISmbusMutexHandle handle = Volatile.Read(ref _realHandle);
        if (handle != null)
            return handle;

        lock (InitLock)
        {
            if (_realHandle == null)
            {
                Mutex mutex = CreateOrOpenExistingMutex(MutexName);
                if (mutex != null)
                    _realHandle = new RealSmbusMutexHandle(mutex);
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
        public bool TryWait(TimeSpan timeout, out bool wasAbandoned)
        {
            wasAbandoned = false;
            try
            {
                return mutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                // WAIT_ABANDONED grants ownership to this thread; caller must release in finally.
                wasAbandoned = true;
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public void Release()
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
