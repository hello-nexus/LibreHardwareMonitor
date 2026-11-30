// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

namespace LibreHardwareMonitor.Hardware;

/// <summary>
/// Implemented by a Super I/O hardware item whose register space can be repaired in place after it goes dead.
/// The caller decides when to act; every member takes the ISA bus itself and none changes a sensor identifier.
/// </summary>
public interface ISuperIoRecovery
{
    /// <summary>False for every chip except the one this repair was written and observed for.</summary>
    bool SupportsDeadRecovery { get; }

    /// <summary>Consecutive updates in which every register read returned 0xFF; zero while the chip answers.</summary>
    int ConsecutiveDeadSweeps { get; }

    /// <summary>True when controls may be out of step with the chip (it was dead, or a write was dropped) and a replay is due.</summary>
    bool ControlsNeedReplay { get; }

    /// <summary>Re-runs this chip's logical device activation, i/o lock clear and base address read. True when its registers answer again.</summary>
    bool TryReinitialize(out string detail);

    /// <summary>
    /// Writes the software duty or the BIOS-default request the sensor controls hold, as they were before the chip went dead.
    /// False when nothing was written, because the bus was busy or the chip reads dead again; call it again later.
    /// </summary>
    bool ReapplyControls();
}
