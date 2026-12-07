// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

namespace LibreHardwareMonitor.Hardware.Gpu;

/// <summary>An NVIDIA GPU's place in NVAPI's physical GPU enumeration.</summary>
public interface INvidiaAdapter
{
    /// <summary>Index into NvAPI_EnumPhysicalGPUs as of the latest rescan, or -1 once the GPU is gone. It can differ from the index in the hardware identifier, which never changes while the GPU stays.</summary>
    int AdapterIndex { get; }
}
