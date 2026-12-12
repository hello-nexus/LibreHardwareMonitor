// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using LibreHardwareMonitor.Interop;

namespace LibreHardwareMonitor.Hardware.Gpu;

internal class AmdGpuGroup : IGroup
{
    private readonly IntPtr _context = IntPtr.Zero;
    private readonly List<AmdGpu> _hardware = new();
    private readonly StringBuilder _report = new();
    private readonly AtiAdlxx.ADLStatus _status;

    public AmdGpuGroup(ISettings settings)
    {
        try
        {
            _status = AtiAdlxx.ADL2_Main_Control_Create(AtiAdlxx.Main_Memory_Alloc, 1, ref _context);

            _report.AppendLine("AMD Display Library");
            _report.AppendLine();
            _report.Append("Status: ");
            _report.AppendLine(_status == AtiAdlxx.ADLStatus.ADL_OK ? "OK" : _status.ToString());
            _report.AppendLine();

            if (_status == AtiAdlxx.ADLStatus.ADL_OK)
            {
                int numberOfAdapters = 0;
                AtiAdlxx.ADL2_Adapter_NumberOfAdapters_Get(_context, ref numberOfAdapters);

                _report.Append("Number of adapters: ");
                _report.AppendLine(numberOfAdapters.ToString(CultureInfo.InvariantCulture));
                _report.AppendLine();

                if (numberOfAdapters > 0)
                {
                    List<AmdGpu> potentialHardware = new();
                    List<AmdFallbackCandidate> fallbackCandidates = new();
                    List<AmdAdapterRecord> adapterRecords = new();
                    List<AmdSlotChoice> slotChoices = new();

                    AtiAdlxx.ADLAdapterInfo[] adapterInfo = new AtiAdlxx.ADLAdapterInfo[numberOfAdapters];
                    if (AtiAdlxx.ADL2_Adapter_AdapterInfo_Get(ref _context, adapterInfo) == AtiAdlxx.ADLStatus.ADL_OK)
                    {
                        for (int i = 0; i < numberOfAdapters; i++)
                        {
                            uint device = 0;
                            AtiAdlxx.ADLGcnInfo gcnInfo = new();
                            AtiAdlxx.ADLPMLogSupportInfo pmLogSupportInfo = new();
                            AtiAdlxx.ADLStatus activeStatus = AtiAdlxx.ADL2_Adapter_Active_Get(_context, adapterInfo[i].AdapterIndex, out int isActive);

                            string gcnDiag;
                            if (AtiAdlxx.ADL_Method_Exists(nameof(AtiAdlxx.ADL2_GcnAsicInfo_Get)))
                            {
                                AtiAdlxx.ADLStatus gcnStatus = AtiAdlxx.ADL2_GcnAsicInfo_Get(_context, adapterInfo[i].AdapterIndex, ref gcnInfo);
                                gcnDiag = $"ADL2_GcnAsicInfo_Get={gcnStatus}(family={gcnInfo.ASICFamilyId},rev={gcnInfo.ASICRevisionId})";
                            }
                            else
                            {
                                gcnDiag = "ADL2_GcnAsicInfo_Get=missing";
                            }

                            int adapterId = -1;
                            string idDiag;
                            if (AtiAdlxx.ADL_Method_Exists(nameof(AtiAdlxx.ADL2_Adapter_ID_Get)))
                            {
                                AtiAdlxx.ADLStatus idStatus = AtiAdlxx.ADL2_Adapter_ID_Get(_context, adapterInfo[i].AdapterIndex, out adapterId);
                                idDiag = $"ADL2_Adapter_ID_Get={idStatus}(0x{adapterId:X})";
                            }
                            else
                            {
                                idDiag = "ADL2_Adapter_ID_Get=missing";
                            }

                            string groupDiag = $"ADL2_Adapter_Active_Get={activeStatus}(active={isActive}); {gcnDiag}; {idDiag}";

                            _report.Append("AdapterIndex: ");
                            _report.AppendLine(i.ToString(CultureInfo.InvariantCulture));
                            _report.Append("isActive: ");
                            _report.AppendLine(isActive.ToString(CultureInfo.InvariantCulture));
                            _report.Append("AdapterName: ");
                            _report.AppendLine(adapterInfo[i].AdapterName);
                            _report.Append("UDID: ");
                            _report.AppendLine(adapterInfo[i].UDID);
                            _report.Append("PNPString: ");
                            _report.AppendLine(adapterInfo[i].PNPString);
                            _report.Append("Present: ");
                            _report.AppendLine(adapterInfo[i].Present.ToString(CultureInfo.InvariantCulture));
                            _report.Append("VendorID: 0x");
                            _report.AppendLine(adapterInfo[i].VendorID.ToString("X", CultureInfo.InvariantCulture));
                            _report.Append("BusNumber: ");
                            _report.AppendLine(adapterInfo[i].BusNumber.ToString(CultureInfo.InvariantCulture));
                            _report.Append("DeviceNumber: ");
                            _report.AppendLine(adapterInfo[i].DeviceNumber.ToString(CultureInfo.InvariantCulture));
                            _report.Append("FunctionNumber: ");
                            _report.AppendLine(adapterInfo[i].FunctionNumber.ToString(CultureInfo.InvariantCulture));
                            _report.Append("AdapterID: 0x");
                            _report.AppendLine(adapterId.ToString("X", CultureInfo.InvariantCulture));
                            _report.AppendLine("Family: " + gcnInfo.ASICFamilyId);

                            int sensorsSupported = 0;
                            string pmLogCreateStatus = "skipped";
                            string pmLogSupportStatus = "skipped";
                            if (AtiAdlxx.UsePmLogForFamily(gcnInfo.ASICFamilyId) &&
                                AtiAdlxx.ADL_Method_Exists(nameof(AtiAdlxx.ADL2_Adapter_PMLog_Support_Get)) &&
                                AtiAdlxx.ADL_Method_Exists(nameof(AtiAdlxx.ADL2_Device_PMLog_Device_Create)))
                            {
                                AtiAdlxx.ADLStatus createStatus = AtiAdlxx.ADL2_Device_PMLog_Device_Create(_context, adapterInfo[i].AdapterIndex, ref device);
                                pmLogCreateStatus = createStatus.ToString();
                                if (createStatus == AtiAdlxx.ADLStatus.ADL_OK)
                                {
                                    AtiAdlxx.ADLStatus supportStatus = AtiAdlxx.ADL2_Adapter_PMLog_Support_Get(_context, adapterInfo[i].AdapterIndex, ref pmLogSupportInfo);
                                    pmLogSupportStatus = supportStatus.ToString();
                                    if (supportStatus == AtiAdlxx.ADLStatus.ADL_OK)
                                    {
                                        int k = 0;
                                        while (pmLogSupportInfo.usSensors[k] != (ushort)AtiAdlxx.ADLPMLogSensors.ADL_SENSOR_MAXTYPES)
                                        {
                                            k++;
                                        }
                                        sensorsSupported = k;
                                    }
                                }
                                _report.AppendLine("Sensors Supported: " + sensorsSupported);

                                if (device != 0)
                                {
                                    AtiAdlxx.ADL2_Device_PMLog_Device_Destroy(_context, device);
                                }
                            }

                            adapterRecords.Add(new AmdAdapterRecord(
                                i,
                                adapterInfo[i].AdapterIndex,
                                adapterInfo[i].BusNumber,
                                adapterInfo[i].DeviceNumber,
                                adapterInfo[i].FunctionNumber,
                                activeStatus.ToString(),
                                isActive,
                                !string.IsNullOrEmpty(adapterInfo[i].UDID),
                                adapterInfo[i].Present,
                                adapterId,
                                gcnInfo.ASICFamilyId,
                                pmLogCreateStatus,
                                pmLogSupportStatus,
                                sensorsSupported));

                            if (!string.IsNullOrEmpty(adapterInfo[i].UDID) && adapterInfo[i].VendorID == AtiAdlxx.ATI_VENDOR_ID &&
                                !IsAlreadyAdded(adapterInfo[i].BusNumber, adapterInfo[i].DeviceNumber))
                            {
                                if (sensorsSupported > 0)
                                {
                                    AmdGpu gpu = new AmdGpu(_context, adapterInfo[i], gcnInfo, settings, groupDiag);
                                    _hardware.Add(gpu);
                                    slotChoices.Add(new AmdSlotChoice(gpu.BusNumber, gpu.DeviceNumber, gpu.AdapterIndex, AmdAdapterSelectionReason.PmLog));
                                }
                                else
                                {
                                    AmdGpu gpu = new AmdGpu(_context, adapterInfo[i], gcnInfo, settings, groupDiag);
                                    int order = potentialHardware.Count;
                                    potentialHardware.Add(gpu);
                                    fallbackCandidates.Add(new AmdFallbackCandidate(
                                        order,
                                        gpu.BusNumber,
                                        gpu.DeviceNumber,
                                        activeStatus == AtiAdlxx.ADLStatus.ADL_OK && isActive == 1,
                                        gpu.Sensors.Length));
                                }
                            }

                            _report.AppendLine();
                        }
                    }

                    foreach (AmdFallbackSelection selection in AmdAdapterSelector.SelectFallback(fallbackCandidates))
                    {
                        AmdGpu amdGpu = potentialHardware[selection.OriginalOrder];
                        if (!IsAlreadyAdded(amdGpu.BusNumber, amdGpu.DeviceNumber))
                        {
                            _hardware.Add(amdGpu);
                            slotChoices.Add(new AmdSlotChoice(amdGpu.BusNumber, amdGpu.DeviceNumber, amdGpu.AdapterIndex, selection.Reason));
                        }
                    }

                    if (_hardware.Count > 0)
                    {
                        string adapterListDiag = AmdAdapterSelector.FormatAdapterList(adapterRecords, slotChoices);
                        foreach (AmdGpu gpu in _hardware)
                        {
                            gpu.AdapterListDiagnostics = adapterListDiag;
                        }
                    }
                }
            }
        }
        catch (DllNotFoundException)
        { }
        catch (EntryPointNotFoundException e)
        {
            _report.AppendLine();
            _report.AppendLine(e.ToString());
            _report.AppendLine();
        }
    }

    private bool IsAlreadyAdded(int busNumber, int deviceNumber)
    {
        foreach (AmdGpu g in _hardware)
        {
            if (g.BusNumber == busNumber && g.DeviceNumber == deviceNumber)
            {
                return true;
            }
        }
        return false;
    }

    public IReadOnlyList<IHardware> Hardware => _hardware;

    public string GetReport()
    {
        return _report.ToString();
    }

    public void Close()
    {
        try
        {
            foreach (AmdGpu gpu in _hardware)
                gpu.Close();

            if (_status == AtiAdlxx.ADLStatus.ADL_OK && _context != IntPtr.Zero)
                AtiAdlxx.ADL2_Main_Control_Destroy(_context);
        }
        catch (Exception)
        { }
    }
}
