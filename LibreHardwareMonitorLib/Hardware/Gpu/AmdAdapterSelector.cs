// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal enum AmdAdapterSelectionReason
{
    PmLog,
    FallbackActive,
    FallbackLegacy
}

internal readonly struct AmdFallbackCandidate
{
    public AmdFallbackCandidate(int originalOrder, int busNumber, int deviceNumber, bool isActive, int sensorCount)
    {
        OriginalOrder = originalOrder;
        BusNumber = busNumber;
        DeviceNumber = deviceNumber;
        IsActive = isActive;
        SensorCount = sensorCount;
    }

    public int OriginalOrder { get; }
    public int BusNumber { get; }
    public int DeviceNumber { get; }
    public bool IsActive { get; }
    public int SensorCount { get; }
}

internal readonly struct AmdFallbackSelection
{
    public AmdFallbackSelection(int originalOrder, int busNumber, int deviceNumber, AmdAdapterSelectionReason reason)
    {
        OriginalOrder = originalOrder;
        BusNumber = busNumber;
        DeviceNumber = deviceNumber;
        Reason = reason;
    }

    public int OriginalOrder { get; }
    public int BusNumber { get; }
    public int DeviceNumber { get; }
    public AmdAdapterSelectionReason Reason { get; }
}

internal readonly struct AmdAdapterRecord
{
    public AmdAdapterRecord(
        int enumIndex,
        int adapterIndex,
        int busNumber,
        int deviceNumber,
        int functionNumber,
        string activeStatus,
        int isActive,
        bool hasUdid,
        int present,
        int adapterId,
        int asicFamilyId,
        string pmLogCreateStatus,
        string pmLogSupportStatus,
        int sensorsSupported)
    {
        EnumIndex = enumIndex;
        AdapterIndex = adapterIndex;
        BusNumber = busNumber;
        DeviceNumber = deviceNumber;
        FunctionNumber = functionNumber;
        ActiveStatus = activeStatus;
        IsActive = isActive;
        HasUdid = hasUdid;
        Present = present;
        AdapterId = adapterId;
        AsicFamilyId = asicFamilyId;
        PmLogCreateStatus = pmLogCreateStatus;
        PmLogSupportStatus = pmLogSupportStatus;
        SensorsSupported = sensorsSupported;
    }

    public int EnumIndex { get; }
    public int AdapterIndex { get; }
    public int BusNumber { get; }
    public int DeviceNumber { get; }
    public int FunctionNumber { get; }
    public string ActiveStatus { get; }
    public int IsActive { get; }
    public bool HasUdid { get; }
    public int Present { get; }
    public int AdapterId { get; }
    public int AsicFamilyId { get; }
    public string PmLogCreateStatus { get; }
    public string PmLogSupportStatus { get; }
    public int SensorsSupported { get; }
}

internal readonly struct AmdSlotChoice
{
    public AmdSlotChoice(int busNumber, int deviceNumber, int adapterIndex, AmdAdapterSelectionReason reason)
    {
        BusNumber = busNumber;
        DeviceNumber = deviceNumber;
        AdapterIndex = adapterIndex;
        Reason = reason;
    }

    public int BusNumber { get; }
    public int DeviceNumber { get; }
    public int AdapterIndex { get; }
    public AmdAdapterSelectionReason Reason { get; }
}

internal static class AmdAdapterSelector
{
    /// <summary>
    /// Picks one fallback AMD GPU per BusNumber-DeviceNumber slot.
    /// Prefers candidates whose ADL2_Adapter_Active_Get returned ADL_OK with isActive == 1;
    /// within the chosen pool, keeps highest SensorCount with OriginalOrder breaking ties.
    /// </summary>
    public static IReadOnlyList<AmdFallbackSelection> SelectFallback(IReadOnlyList<AmdFallbackCandidate> candidates)
    {
        List<AmdFallbackSelection> selections = new();
        if (candidates == null || candidates.Count == 0)
        {
            return selections;
        }

        foreach (IGrouping<string, AmdFallbackCandidate> group in candidates.GroupBy(
                     c => c.BusNumber.ToString(CultureInfo.InvariantCulture) + "-" + c.DeviceNumber.ToString(CultureInfo.InvariantCulture)))
        {
            List<AmdFallbackCandidate> active = group.Where(c => c.IsActive).ToList();
            AmdAdapterSelectionReason reason;
            AmdFallbackCandidate chosen;

            if (active.Count > 0)
            {
                chosen = active
                    .OrderByDescending(c => c.SensorCount)
                    .ThenBy(c => c.OriginalOrder)
                    .First();
                reason = AmdAdapterSelectionReason.FallbackActive;
            }
            else
            {
                chosen = group
                    .OrderByDescending(c => c.SensorCount)
                    .ThenBy(c => c.OriginalOrder)
                    .First();
                reason = AmdAdapterSelectionReason.FallbackLegacy;
            }

            selections.Add(new AmdFallbackSelection(chosen.OriginalOrder, chosen.BusNumber, chosen.DeviceNumber, reason));
        }

        return selections;
    }

    public static string FormatReason(AmdAdapterSelectionReason reason) => reason switch
    {
        AmdAdapterSelectionReason.PmLog => "pmlog",
        AmdAdapterSelectionReason.FallbackActive => "fallback-active",
        AmdAdapterSelectionReason.FallbackLegacy => "fallback-legacy",
        _ => "unknown"
    };

    public static string FormatAdapterList(IReadOnlyList<AmdAdapterRecord> adapters, IReadOnlyList<AmdSlotChoice> chosen)
    {
        StringBuilder sb = new();
        sb.Append("count=");
        sb.Append(adapters.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append(" chosen=[");
        for (int i = 0; i < chosen.Count; i++)
        {
            if (i > 0)
            {
                sb.Append("; ");
            }

            AmdSlotChoice c = chosen[i];
            sb.Append(c.BusNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append('-');
            sb.Append(c.DeviceNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append(":idx=");
            sb.Append(c.AdapterIndex.ToString(CultureInfo.InvariantCulture));
            sb.Append('(');
            sb.Append(FormatReason(c.Reason));
            sb.Append(')');
        }

        sb.Append("] adapters=[");
        for (int i = 0; i < adapters.Count; i++)
        {
            if (i > 0)
            {
                sb.Append("; ");
            }

            AmdAdapterRecord a = adapters[i];
            sb.Append('#');
            sb.Append(a.EnumIndex.ToString(CultureInfo.InvariantCulture));
            sb.Append(" idx=");
            sb.Append(a.AdapterIndex.ToString(CultureInfo.InvariantCulture));
            sb.Append(" bdf=");
            sb.Append(a.BusNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(a.DeviceNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append('.');
            sb.Append(a.FunctionNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append(" active=");
            sb.Append(a.ActiveStatus);
            sb.Append('(');
            sb.Append(a.IsActive.ToString(CultureInfo.InvariantCulture));
            sb.Append(") udid=");
            sb.Append(a.HasUdid ? "True" : "False");
            sb.Append(" present=");
            sb.Append(a.Present.ToString(CultureInfo.InvariantCulture));
            sb.Append(" id=0x");
            sb.Append(a.AdapterId.ToString("X", CultureInfo.InvariantCulture));
            sb.Append(" family=");
            sb.Append(a.AsicFamilyId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" pmLog=");
            sb.Append(a.PmLogCreateStatus);
            sb.Append('/');
            sb.Append(a.PmLogSupportStatus);
            sb.Append("(sensors=");
            sb.Append(a.SensorsSupported.ToString(CultureInfo.InvariantCulture));
            sb.Append(')');
        }

        sb.Append(']');
        return sb.ToString();
    }
}
