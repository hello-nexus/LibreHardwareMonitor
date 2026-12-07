// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System.Collections.Generic;
using System.Globalization;

namespace LibreHardwareMonitor.Hardware.Gpu;

/// <summary>Keeps the identifiers of several GPUs in one group distinct; the first GPU keeps the identifier it had before.</summary>
internal static class GpuIdentifiers
{
    /// <summary>The lowest index no GPU in <paramref name="used" /> holds.</summary>
    public static int FreeIndex(IEnumerable<int> used)
    {
        HashSet<int> taken = new(used);
        int index = 0;
        while (taken.Contains(index))
            index++;

        return index;
    }

    /// <summary><paramref name="deviceId" /> for the first card of a model, then "-2", "-3" for identical cards; adds the result to <paramref name="taken" />.</summary>
    public static string Unique(string deviceId, ISet<string> taken)
    {
        if (taken.Add(deviceId))
            return deviceId;

        for (int ordinal = 2; ; ordinal++)
        {
            string candidate = deviceId + "-" + ordinal.ToString(CultureInfo.InvariantCulture);
            if (taken.Add(candidate))
                return candidate;
        }
    }
}
