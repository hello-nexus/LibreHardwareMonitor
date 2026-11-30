// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

namespace LibreHardwareMonitor.Hardware.Motherboard.Lpc;

/// <summary>
/// Counts the register reads of one update and how many returned 0xFF, the idle pattern of a locked, deactivated or
/// relocated register space. A sweep is dead only when every read returned it, which no live chip does: its voltage,
/// source and status registers never all read 0xFF together.
/// </summary>
internal sealed class DeadSweepTally
{
    private int _reads;
    private int _idleReads;
    private bool _active;
    private int _consecutive;
    private volatile bool _replayNeeded;

    /// <summary>Consecutive finished sweeps that were dead; zero after a sweep with any live read.</summary>
    public int Consecutive => System.Threading.Volatile.Read(ref _consecutive);

    /// <summary>Set when the chip went from dead back to live, or a control write was dropped; cleared once the controls are replayed.</summary>
    public bool ReplayNeeded => _replayNeeded;

    public void RequestReplay() => _replayNeeded = true;

    public void ClearReplay() => _replayNeeded = false;

    public void Begin()
    {
        _reads = 0;
        _idleReads = 0;
        _active = true;
    }

    public void Record(byte value)
    {
        if (!_active)
            return;

        _reads++;
        if (value == 0xFF)
            _idleReads++;
    }

    /// <summary>Closes the sweep and returns whether it was dead. A sweep with no reads proves nothing and counts as live.</summary>
    public bool End()
    {
        _active = false;
        bool dead = _reads > 0 && _idleReads == _reads;
        if (!dead && _consecutive > 0)
            _replayNeeded = true;

        System.Threading.Volatile.Write(ref _consecutive, dead ? _consecutive + 1 : 0);
        return dead;
    }

    public void Reset()
    {
        _active = false;
        if (_consecutive > 0)
            _replayNeeded = true;

        System.Threading.Volatile.Write(ref _consecutive, 0);
    }
}
