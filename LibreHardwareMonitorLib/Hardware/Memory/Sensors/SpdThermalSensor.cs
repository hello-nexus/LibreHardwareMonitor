// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using RAMSPDToolkit.SPD.Interfaces;

namespace LibreHardwareMonitor.Hardware.Memory.Sensors;

internal class SpdThermalSensor(string name, int index, SensorType sensorType, Hardware hardware, ISettings settings, IThermalSensor thermalSensor)
    : Sensor(name, index, sensorType, hardware, settings)
{
    public bool LastReadTimedOut { get; private set; }

    public bool LastReadFailed { get; private set; }

    public bool UpdateSensor()
    {
        if (!SmbusAccessGuard.TryRun(() => thermalSensor.UpdateTemperature(), out bool updated))
        {
            LastReadTimedOut = true;
            return false;
        }

        LastReadTimedOut = false;
        if (!updated)
        {
            // A sensor that never read, such as one switched off, has no reading to lose.
            LastReadFailed = Value.HasValue;
            return false;
        }

        LastReadFailed = false;
        Value = thermalSensor.Temperature;

        return true;
    }
}
