using LibreHardwareMonitor.Hardware.Gpu;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public class AmdAdapterSelectorTests
{
    [Fact]
    public void Formats_adapter_list_with_all_fields_and_slot_choices()
    {
        var records = new[]
        {
            new AmdAdapterRecord(
                enumIndex: 0,
                adapterIndex: 0,
                busNumber: 3,
                deviceNumber: 0,
                functionNumber: 0,
                activeStatus: "ADL_OK",
                isActive: 0,
                hasUdid: true,
                present: 1,
                adapterId: 0x0,
                asicFamilyId: 152,
                pmLogCreateStatus: "ADL_OK",
                pmLogSupportStatus: "ADL_ERR_INVALID_ADL_IDX",
                sensorsSupported: 0),
            new AmdAdapterRecord(
                enumIndex: 1,
                adapterIndex: 4,
                busNumber: 3,
                deviceNumber: 0,
                functionNumber: 0,
                activeStatus: "ADL_OK",
                isActive: 1,
                hasUdid: true,
                present: 1,
                adapterId: 0x1A2B,
                asicFamilyId: 152,
                pmLogCreateStatus: "ADL_OK",
                pmLogSupportStatus: "ADL_OK",
                sensorsSupported: 0),
        };
        var choices = new[]
        {
            new AmdSlotChoice(busNumber: 3, deviceNumber: 0, adapterIndex: 4, reason: AmdAdapterSelectionReason.Fallback),
            new AmdSlotChoice(busNumber: 12, deviceNumber: 0, adapterIndex: 8, reason: AmdAdapterSelectionReason.PmLog),
        };

        string formatted = AmdAdapterSelector.FormatAdapterList(records, choices);

        Assert.Contains("count=2", formatted);
        Assert.Contains("chosen=[3-0:idx=4(fallback); 12-0:idx=8(pmlog)]", formatted);
        Assert.Contains("#0 idx=0 bdf=3:0.0 active=ADL_OK(0) udid=True present=1 id=0x0 family=152 pmLog=ADL_OK/ADL_ERR_INVALID_ADL_IDX(sensors=0)", formatted);
        Assert.Contains("#1 idx=4 bdf=3:0.0 active=ADL_OK(1) udid=True present=1 id=0x1A2B family=152 pmLog=ADL_OK/ADL_OK(sensors=0)", formatted);
    }
}
