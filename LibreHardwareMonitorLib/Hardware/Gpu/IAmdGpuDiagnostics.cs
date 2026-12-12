// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

namespace LibreHardwareMonitor.Hardware.Gpu;

/// <summary>Initialization diagnostics recorded once while an AMD GPU's ADL sensors are created.</summary>
public interface IAmdGpuDiagnostics
{
    /// <summary>ADL adapter index passed to ADL2 calls for this GPU.</summary>
    int AdapterIndex { get; }

    /// <summary>ASIC family id returned by ADL2_GcnAsicInfo_Get (0 when unavailable).</summary>
    int AsicFamilyId { get; }

    /// <summary>Detected Overdrive API level (-1 when unsupported).</summary>
    int OverdriveApiLevel { get; }

    /// <summary>Whether Overdrive API was reported as supported.</summary>
    bool OverdriveApiSupported { get; }

    /// <summary>Whether ADL PMLog streaming started successfully.</summary>
    bool PmLogStarted { get; }

    /// <summary>Semicolon-separated record of each ADL call made during construction and initial update, with its return code or result.</summary>
    string InitDiagnostics { get; }

    /// <summary>Summary of all ADL adapters enumerated by AmdGpuGroup and the chosen adapter per bus/device slot.</summary>
    string AdapterListDiagnostics { get; }
}
