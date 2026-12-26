// This Source Code Form is subject to the terms of the GNU Public License, v. 2.0.
// Copyright (C) 2024 demorfi<demorfi@gmail.com>
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using HidSharp;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;
using PInvoke = Windows.Win32.PInvoke;

namespace LibreHardwareMonitor.Hardware.Psu.Msi;

public class MsiPsuGroup : IGroup, IHardwareChanged
{
    private static readonly Dictionary<int, (string Name, bool HasPinCurrents)> _models = new()
    {
        { 0x56d4, ("MEG Ai1300P", false) },
        { 0xaa6f, ("MPG Ai1300TS", true) },
        { 0x808c, ("MPG Ai1600TS", true) }
    };

    private static readonly ushort _vendorId = 0x0db0;
    private static readonly Guid _hidInterfaceClass = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    // Connecting one USB device raises several changes in a row.
    private static readonly TimeSpan _settleDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _firstRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(60);

    private readonly DeviceList _devices;
    private readonly Func<IEnumerable<string>> _getConnectedPaths;
    private readonly Action<string> _log;
    private readonly ISettings _settings;
    private readonly Stopwatch _sinceOpen = Stopwatch.StartNew();
    private readonly Timer _scanTimer;

    // Serializes scans, which talk to the device. Close never takes it, so it never waits on a device.
    private readonly object _scanLock = new();

    // Guards the fields below, never held across device access or events.
    private readonly object _stateLock = new();
    private volatile List<IHardware> _hardware = [];
    private TimeSpan _retryDelay = _firstRetryDelay;
    private bool _changed;
    private bool _closed;
    private bool _waitLogged;

    public MsiPsuGroup(ISettings settings) : this(settings, DeviceList.Local, GetConnectedPaths, Console.WriteLine)
    { }

    internal MsiPsuGroup(ISettings settings, DeviceList devices, Func<IEnumerable<string>> getConnectedPaths, Action<string> log)
    {
        _settings = settings;
        _devices = devices;
        _getConnectedPaths = getConnectedPaths;
        _log = log;
        _scanTimer = new Timer(_ => Scan(false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // Subscribed before the first scan so that a device arriving in between is not missed.
        _devices.Changed += OnDevicesChanged;
        Scan(true);
    }

    public event HardwareEventHandler HardwareAdded;

#pragma warning disable 67
    // A disconnected power supply keeps its node until it returns; the MEG model also keeps its last values.
    public event HardwareEventHandler HardwareRemoved;
#pragma warning restore 67

    public IReadOnlyList<IHardware> Hardware => _hardware;

    public void Close()
    {
        _devices.Changed -= OnDevicesChanged;

        lock (_stateLock)
        {
            _closed = true;
            _scanTimer.Dispose();
        }

        foreach (IHardware iHardware in _hardware)
        {
            if (iHardware is Hardware hardware)
                hardware.Close();
        }
    }

    public string GetReport()
    {
        StringBuilder report = new();
        report.AppendLine("MSI Ai series PSU Hardware");
        report.AppendLine();

        List<IHardware> hardware = _hardware;
        foreach (IHardware device in hardware)
        {
            report.AppendLine($"Device name: {device.Name}");
            report.AppendLine();
        }

        if (hardware.Count == 0)
        {
            report.AppendLine("No MSI PSU Hardware found.");
            report.AppendLine();
        }

        return report.ToString();
    }

    private void OnDevicesChanged(object sender, EventArgs e)
    {
        lock (_stateLock)
        {
            if (_closed)
                return;

            _changed = true;
            _retryDelay = _firstRetryDelay;
            _scanTimer.Change(_settleDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Adds the power supplies that have no node yet. HidSharp leaves out a device it could not query and raises no
    /// change when that device becomes ready, so a connected power supply it leaves out is looked for again.
    /// </summary>
    internal void Scan(bool startup)
    {
        lock (_scanLock)
        {
            lock (_stateLock)
            {
                if (_closed)
                    return;

                _changed = false;
            }

            List<string> connected = [];
            try
            {
                connected = _getConnectedPaths().Where(IsSupportedPath).ToList();

                // Enumerating opens every HID device HidSharp has not seen yet, so after startup only do it for a power supply.
                if (startup || connected.Any(IsMissing))
                {
                    foreach (HidDevice device in _devices.GetHidDevices(_vendorId))
                    {
                        if (IsMissing(device.DevicePath) && _models.ContainsKey(device.ProductID))
                            AddOrReconnect(device, connected, startup);
                    }
                }
            }
            catch (Exception e)
            {
                // Runs on a timer thread, where an exception would end the process.
                _log($"[lhm] MSI PSU detection failed: {e.Message}");
            }

            if (connected.Any(IsMissing))
                ScheduleRetry();
        }
    }

    private void AddOrReconnect(HidDevice device, List<string> connected, bool startup)
    {
        // Another USB port or a new enumeration gives the same power supply another path.
        MsiPsu moved = startup ? null : _hardware.Cast<MsiPsu>().FirstOrDefault(psu => psu.Device.ProductID == device.ProductID && !connected.Contains(psu.Device.DevicePath, StringComparer.OrdinalIgnoreCase));
        if (moved != null)
        {
            moved.Device = device;
            _log($"[lhm] MSI PSU reconnected: {moved.Name} ({moved.Identifier})");
            return;
        }

        (string name, bool hasPinCurrents) = _models[device.ProductID];
        MsiPsu added = new(device, _settings, _hardware.Count, name, hasPinCurrents);

        lock (_stateLock)
        {
            if (_closed)
                return;

            _hardware = [.. _hardware, added];
        }

        _log($"[lhm] MSI PSU found {(startup ? "at startup" : FormattableString.Invariant($"{_sinceOpen.Elapsed.TotalSeconds:F1}s after startup"))}: {added.Name} ({added.Identifier})");
        HardwareAdded?.Invoke(added);
    }

    private void ScheduleRetry()
    {
        bool logWait;
        lock (_stateLock)
        {
            // A change that came in during the scan has already scheduled the next one.
            if (_closed || _changed)
                return;

            _scanTimer.Change(_retryDelay, Timeout.InfiniteTimeSpan);
            _retryDelay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, _maxRetryDelay.Ticks));
            logWait = !_waitLogged;
            _waitLogged = true;
        }

        if (logWait)
            _log("[lhm] MSI PSU connected but not ready; trying again until it is");
    }

    private bool IsMissing(string path)
    {
        return !_hardware.Cast<MsiPsu>().Any(psu => string.Equals(psu.Device.DevicePath, path, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSupportedPath(string path)
    {
        return _models.Keys.Any(productId => path.IndexOf($"vid_{_vendorId:x4}&pid_{productId:x4}", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>The paths of all connected HID devices, listed without opening any. Empty outside Windows, where late detection is off.</summary>
    private static unsafe IEnumerable<string> GetConnectedPaths()
    {
        if (Software.OperatingSystem.IsUnix)
            return [];

        const CM_GET_DEVICE_INTERFACE_LIST_FLAGS flags = CM_GET_DEVICE_INTERFACE_LIST_FLAGS.CM_GET_DEVICE_INTERFACE_LIST_PRESENT;

        // The list can grow between the two calls.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (PInvoke.CM_Get_Device_Interface_List_Size(out uint size, _hidInterfaceClass, null, flags) != CONFIGRET.CR_SUCCESS)
                continue;

            char[] data = new char[size];
            fixed (char* pData = data)
            {
                if (PInvoke.CM_Get_Device_Interface_List(_hidInterfaceClass, null, pData, size, flags) == CONFIGRET.CR_SUCCESS)
                    return new string(data).Split(['\0'], StringSplitOptions.RemoveEmptyEntries);
            }
        }

        return [];
    }
}
