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
    private List<Hardware> _hardware = [];

    private CancellationTokenSource _cancellationTokenSource;
    private Exception _lastException;
    private bool _disposed = false;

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
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;

        lock (_lock)
        {
            foreach (Hardware ram in _hardware)
                ram.Close();

            _hardware = [];
            _disposed = true;
        }
    }

    private bool TryAddDimms(ISettings settings)
    {
        try
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }

                bool ramDetected = DetectThermalSensors(out List<DetectedDimm> detected, out bool incomplete);
                bool allAdded = ramDetected && AddDimms(detected, settings);
                return ramDetected && !incomplete && allAdded;
            }
        }
        catch (Exception ex)
        {
            _lastException = ex;
            Debug.Assert(false, "Exception while detecting RAM: " + ex.Message);
        }

        return false;
    }

    private void StartRetryTask(ISettings settings)
    {
        _cancellationTokenSource = new CancellationTokenSource();

        Task.Run(async () =>
        {
            int retryRemaining = 5;

            while (!_cancellationTokenSource.IsCancellationRequested && --retryRemaining > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), _cancellationTokenSource.Token).ConfigureAwait(false);

                if (TryAddDimms(settings))
                {
                    break;
                }
            }
        }, _cancellationTokenSource.Token);
    }

    private const byte Ddr5VirtualPageRegister = 11;
    private const byte Ddr5PageMask = 0x07;
    private const int PageResetMaxAttempts = 5;

    internal readonly struct DetectedDimm(SMBusInterface bus, byte address, SPDAccessor accessor)
    {
        public SMBusInterface Bus { get; } = bus;
        public byte Address { get; } = address;
        public SPDAccessor Accessor { get; } = accessor;
    }

    private static bool DetectThermalSensors(out List<DetectedDimm> detected, out bool incomplete)
    {
        detected = [];
        incomplete = false;

        bool ramDetected = false;

        // SMBusPawnIO.SMBusDetect locks WorldSMBusMutex internally (and aborts on timeout);
        // keeping the outer guard off DetectSMBuses avoids holding it across PawnIO module loads.
        SMBusManager.DetectSMBuses();

        //Go through detected SMBuses
        foreach (SMBusInterface smbus in SMBusManager.RegisteredSMBuses)
        {
            //Go through possible RAM slots
            for (byte i = SPDConstants.SPD_BEGIN; i <= SPDConstants.SPD_END; ++i)
            {
                //Detect type of RAM, if available
                if (!SmbusAccessGuard.TryRun(() => new SPDDetector(smbus, i), out SPDDetector detector))
                {
                    incomplete = true;
                    continue;
                }

                //RAM available and detected
                if (detector.Accessor != null)
                {
                    //Add all detected modules
                    detected.Add(new DetectedDimm(smbus, i, detector.Accessor));

                    ramDetected = true;
                }
            }
        }

        return ramDetected;
    }

    private bool AddDimms(List<DetectedDimm> detected, ISettings settings)
    {
        List<Hardware> additions = [];
        bool allAdded = true;

        foreach (DetectedDimm dimm in detected)
        {
            Identifier id = new("memory", "dimm", $"{dimm.Accessor.Index}");
            bool alreadyPresent = false;
            foreach (Hardware existing in _hardware)
            {
                if (existing.Identifier == id)
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (alreadyPresent)
                continue;

            DimmMemory memory = CreateDimmMemory(dimm.Bus, dimm.Address, dimm.Accessor, settings);
            if (memory != null)
                additions.Add(memory);
            else
                allAdded = false;
        }

        if (additions.Count > 0)
        {
            _hardware = [.. _hardware, .. additions];
            foreach (Hardware hardware in additions)
                HardwareAdded?.Invoke(hardware);
        }

        return allAdded;
    }

    internal static DimmMemory CreateDimmMemory(SMBusInterface bus, byte address, SPDAccessor ram, ISettings settings)
    {
        if (!SmbusAccessGuard.TryRun(() =>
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
            ram.ChangePage(PageData.ThermalData);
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
