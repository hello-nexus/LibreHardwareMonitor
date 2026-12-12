// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal enum AmdAdapterSelectionReason
{
    PmLog,
    Fallback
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
    public static string FormatReason(AmdAdapterSelectionReason reason) => reason switch
    {
        AmdAdapterSelectionReason.PmLog => "pmlog",
        AmdAdapterSelectionReason.Fallback => "fallback",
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
