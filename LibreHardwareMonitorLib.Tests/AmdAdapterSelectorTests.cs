using System.Collections.Generic;
using LibreHardwareMonitor.Hardware.Gpu;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public class AmdAdapterSelectorTests
{
    [Fact]
    public void Keeps_legacy_choice_when_legacy_winner_is_already_active()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 4),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 15),
            new AmdFallbackCandidate(originalOrder: 2, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 10),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(1, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackActive, result[0].Reason);
    }

    [Fact]
    public void Keeps_legacy_choice_when_no_candidate_is_active()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 5),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 12),
            new AmdFallbackCandidate(originalOrder: 2, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 12),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(1, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackLegacy, result[0].Reason);
    }

    [Fact]
    public void Active_adapter_wins_over_inactive_adapter_with_more_sensors()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 12),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 10),
            new AmdFallbackCandidate(originalOrder: 2, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 6),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(2, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackActive, result[0].Reason);
    }

    [Fact]
    public void Active_adapter_wins_over_inactive_adapter_with_equal_sensors()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 8),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 8),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(1, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackActive, result[0].Reason);
    }

    [Fact]
    public void Breaks_ties_among_active_candidates_by_original_order()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 20),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 10),
            new AmdFallbackCandidate(originalOrder: 2, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 10),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(1, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackActive, result[0].Reason);
    }

    [Fact]
    public void Breaks_ties_among_inactive_candidates_by_original_order()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 9),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 9),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Single(result);
        Assert.Equal(0, result[0].OriginalOrder);
        Assert.Equal(AmdAdapterSelectionReason.FallbackLegacy, result[0].Reason);
    }

    [Fact]
    public void Resolves_multiple_bus_device_slots_independently()
    {
        var candidates = new[]
        {
            new AmdFallbackCandidate(originalOrder: 0, busNumber: 3, deviceNumber: 0, isActive: false, sensorCount: 12),
            new AmdFallbackCandidate(originalOrder: 1, busNumber: 12, deviceNumber: 0, isActive: false, sensorCount: 5),
            new AmdFallbackCandidate(originalOrder: 2, busNumber: 3, deviceNumber: 0, isActive: true, sensorCount: 6),
            new AmdFallbackCandidate(originalOrder: 3, busNumber: 12, deviceNumber: 0, isActive: false, sensorCount: 8),
        };

        IReadOnlyList<AmdFallbackSelection> result = AmdAdapterSelector.SelectFallback(candidates);

        Assert.Equal(2, result.Count);
        Assert.Equal(2, result[0].OriginalOrder);
        Assert.Equal(3, result[0].BusNumber);
        Assert.Equal(AmdAdapterSelectionReason.FallbackActive, result[0].Reason);

        Assert.Equal(3, result[1].OriginalOrder);
        Assert.Equal(12, result[1].BusNumber);
        Assert.Equal(AmdAdapterSelectionReason.FallbackLegacy, result[1].Reason);
    }

    [Fact]
    public void Returns_empty_when_no_candidates()
    {
        Assert.Empty(AmdAdapterSelector.SelectFallback(new AmdFallbackCandidate[0]));
        Assert.Empty(AmdAdapterSelector.SelectFallback(null));
    }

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
            new AmdSlotChoice(busNumber: 3, deviceNumber: 0, adapterIndex: 4, reason: AmdAdapterSelectionReason.FallbackActive),
            new AmdSlotChoice(busNumber: 12, deviceNumber: 0, adapterIndex: 8, reason: AmdAdapterSelectionReason.PmLog),
        };

        string formatted = AmdAdapterSelector.FormatAdapterList(records, choices);

        Assert.Contains("count=2", formatted);
        Assert.Contains("chosen=[3-0:idx=4(fallback-active); 12-0:idx=8(pmlog)]", formatted);
        Assert.Contains("#0 idx=0 bdf=3:0.0 active=ADL_OK(0) udid=True present=1 id=0x0 family=152 pmLog=ADL_OK/ADL_ERR_INVALID_ADL_IDX(sensors=0)", formatted);
        Assert.Contains("#1 idx=4 bdf=3:0.0 active=ADL_OK(1) udid=True present=1 id=0x1A2B family=152 pmLog=ADL_OK/ADL_OK(sensors=0)", formatted);
    }
}
