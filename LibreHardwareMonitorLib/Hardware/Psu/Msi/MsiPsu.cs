// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) 2024 demorfi<demorfi@gmail.com>
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using HidSharp;

namespace LibreHardwareMonitor.Hardware.Psu.Msi;

internal sealed class MsiPsu : Hardware
{
    private static readonly TimeSpan _failureLogInterval = TimeSpan.FromMinutes(10);

    private readonly bool _hasPinCurrents;
    private readonly Action<string> _log;
    private readonly List<PsuSensor> _sensors = [];
    private volatile HidDevice _device;
    private HidDevice _initializedDevice;
    private Stopwatch _sinceFailureLog;
    private long _lastGoodReadMs = -1;

    public MsiPsu(HidDevice device, ISettings settings, int index, string modelName, bool hasPinCurrents, Action<string> log = null)
        : base("MSI PSU", new Identifier("psu", "msi", index.ToString()), settings)
    {
        _device = device;
        _hasPinCurrents = hasPinCurrents;
        _log = log;
        Name = $"MSI {modelName}";

        try
        {
            using HidStream stream = device.Open();
            Name = $"MSI {Initialize(device, stream)}";
        }
        catch (Exception)
        {
            // Another monitoring app can hold up the first reply; Update tries again.
        }

        AddSensors(settings);
    }

    public override HardwareType HardwareType => HardwareType.Psu;

    /// <summary>The device being read. Set again when the power supply returns under another path; the next update then repeats the handshake.</summary>
    internal HidDevice Device
    {
        get { return _device; }
        set { _device = value; }
    }

    public override void Update()
    {
        float[] info = null;
        HidDevice device = _device;
        bool firstFailure = _initializedDevice == device;
        int limitMs = 0;
        Stopwatch elapsed = Stopwatch.StartNew();

        try
        {
            using HidStream stream = device.Open();
            if (_initializedDevice != device)
            {
                // Every other sensor waits for this read, so a power supply that has not answered yet gets no long timeout.
                // One that answers, only slower, keeps twice the time it last needed.
                limitMs = (int)Math.Min(stream.ReadTimeout, Math.Max(UsbApi.TimeoutMs, 2 * _lastGoodReadMs));
                stream.ReadTimeout = stream.WriteTimeout = limitMs;
                Initialize(device, stream);
                elapsed.Restart();
            }

            info = _hasPinCurrents ? UsbApi.PinCurrentsInfoList(stream) : UsbApi.InfoList(stream);
            if (info != null)
                _lastGoodReadMs = elapsed.ElapsedMilliseconds;
        }
        catch (Exception e)
        {
            if (!_hasPinCurrents)
            {
                // A single failed read keeps the last values, and the caller logs it.
                if (firstFailure)
                {
                    _initializedDevice = null;
                    throw;
                }
                LogFailure(e, elapsed.ElapsedMilliseconds, limitMs);
            }

            // Reported below as sensors without a value.
        }

        // The power supply answers nothing until the handshake, which it can lose across sleep.
        if (info == null)
            _initializedDevice = null;

        _sensors.ForEach(s => s.Update(info));
    }

    /// <summary>Tells a power supply that stopped answering from one that is slower than the limit.</summary>
    private void LogFailure(Exception e, long elapsedMs, int limitMs)
    {
        if (_log == null || _sinceFailureLog?.Elapsed < _failureLogInterval)
            return;

        _sinceFailureLog = Stopwatch.StartNew();
        string lastGood = _lastGoodReadMs < 0 ? "none since start" : $"took {_lastGoodReadMs} ms";
        _log($"[lhm] MSI PSU read failed after {elapsedMs} ms (limit {limitMs} ms per reply): {Name}: {e.GetType().Name}; last good read {lastGood}");
    }

    private string Initialize(HidDevice device, HidStream stream)
    {
        string product = _hasPinCurrents ? UsbApi.Handshake(stream) : UsbApi.FwInfo(stream).Product;
        _initializedDevice = device;
        return product;
    }

    private void AddSensors(ISettings settings)
    {
        int sensorIndex = 0;
        
        _sensors.Add(new PsuSensor("Case", sensorIndex++, SensorType.Fan, this, settings, UsbApi.IndexInfo.FAN_RPM));
        _sensors.Add(new PsuSensor("Case", sensorIndex++, SensorType.Temperature, this, settings, UsbApi.IndexInfo.TEMP));

        _sensors.Add(new PsuSensor("+12V", sensorIndex++, SensorType.Voltage, this, settings, UsbApi.IndexInfo.VOLTS_12));
        _sensors.Add(new PsuSensor("+12V", sensorIndex++, SensorType.Current, this, settings, UsbApi.IndexInfo.AMPS_12));

        _sensors.Add(new PsuSensor("+5V", sensorIndex++, SensorType.Voltage, this, settings, UsbApi.IndexInfo.VOLTS_5));
        _sensors.Add(new PsuSensor("+5V", sensorIndex++, SensorType.Current, this, settings, UsbApi.IndexInfo.AMPS_5));

        _sensors.Add(new PsuSensor("+3.3V", sensorIndex++, SensorType.Voltage, this, settings, UsbApi.IndexInfo.VOLTS_3V3));
        _sensors.Add(new PsuSensor("+3.3V", sensorIndex++, SensorType.Current, this, settings, UsbApi.IndexInfo.AMPS_3V3));

        _sensors.Add(new PsuSensor("PSU Efficiency", sensorIndex++, SensorType.Level, this, settings, UsbApi.IndexInfo.EFFICIENCY));
        _sensors.Add(new PsuSensor("PSU Out", sensorIndex++, SensorType.Power, this, settings, UsbApi.IndexInfo.PSU_OUT));
        _sensors.Add(new PsuSensor("Total Runtime", sensorIndex++, SensorType.TimeSpan, this, settings, UsbApi.IndexInfo.RUNTIME, true));

        if (!_hasPinCurrents)
            return;

        for (int pin = 0; pin < UsbApi.PinCount; pin++)
        {
            string name = $"12V-2x6 #{(pin / 6) + 1} Pin {(pin % 6) + 1}";
            _sensors.Add(new PsuSensor(name, sensorIndex++, SensorType.Current, this, settings, UsbApi.IndexInfo.AMPS_PIN_FIRST + pin));
        }
    }

    private class PsuSensor : Sensor
    {
        private readonly UsbApi.IndexInfo _indexInfo;

        public PsuSensor(string name, int index, SensorType type, MsiPsu hardware, ISettings settings, UsbApi.IndexInfo indexInfo, bool noHistory = false)
            : base(name, index, false, type, hardware, null, settings, noHistory)
        {
            _indexInfo = indexInfo;
            hardware.ActivateSensor(this);
        }

        public void Update(float[] info)
        {
            float value = info?[(int)_indexInfo] ?? float.NaN;
            Value = float.IsNaN(value) ? null : value;
        }
    }
}
