using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HidSharp;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Psu.Msi;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

// Detection of power supplies that are present, late, or reconnected. The group's own timers run at their real delays.
public partial class MsiPsuTests
{
    private const string PathA = @"\\?\hid#vid_0db0&pid_aa6f#a#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string PathB = @"\\?\hid#vid_0db0&pid_aa6f#b#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Fact]
    public void Group_adds_a_device_present_at_startup_once()
    {
        FakeBus bus = new();
        bus.Connect(PathA);
        MsiPsuGroup group = bus.Open();

        AssertReads(group);
        Assert.Equal(["[lhm] MSI PSU found at startup: MSI MPG Ai1300TS (/psu/msi/0)"], bus.Log);
        Assert.Contains("Device name: MSI MPG Ai1300TS", group.GetReport());

        bus.RaiseChanged();
        bus.WaitForScans(2);
        group.Close();
        Assert.Single(group.Hardware);
        Assert.Single(bus.Log);
    }

    [Fact]
    public void Group_adds_a_device_that_connects_late_under_its_usual_identifier()
    {
        FakeBus bus = new();
        MsiPsuGroup group = bus.Open();
        Assert.Empty(group.Hardware);
        Assert.Contains("No MSI PSU Hardware found.", group.GetReport());

        bus.Connect(PathA);
        bus.RaiseChanged();
        bus.WaitForLog("found");

        AssertReads(group);
        Assert.Matches(@"^\[lhm\] MSI PSU found \d+\.\ds after startup: MSI MPG Ai1300TS \(/psu/msi/0\)$", Assert.Single(bus.Log));
        group.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Group_retries_a_connected_device_the_library_left_out_without_another_change(bool connectsLate)
    {
        FakeBus bus = new();
        if (!connectsLate)
            bus.Connect(PathA, queryable: false);

        MsiPsuGroup group = bus.Open();
        if (connectsLate)
        {
            bus.Connect(PathA, queryable: false);
            bus.RaiseChanged();
        }

        bus.WaitForLog("not ready");
        Assert.Empty(group.Hardware);

        bus.Connect(PathA);
        bus.WaitForLog("after startup");

        AssertReads(group);
        Assert.Equal(2, bus.Log.Length);
        group.Close();
    }

    [Fact]
    public void Group_does_not_duplicate_a_device_seen_again()
    {
        FakeBus bus = new();
        MsiPsuGroup group = bus.Open();
        int added = 0;
        group.HardwareAdded += _ => Interlocked.Increment(ref added);

        // Windows does not keep one letter case for a path.
        bus.Connect(PathA, listedAs: PathA.ToUpperInvariant());
        bus.RaiseChanged();
        bus.WaitForLog("found");
        int enumerations = bus.Enumerations;

        bus.RaiseChanged();
        bus.WaitForScans(3);
        group.Close();

        Assert.Single(group.Hardware);
        Assert.Equal(1, added);
        Assert.Equal(enumerations, bus.Enumerations);
    }

    [Theory]
    [InlineData(PathA)]
    [InlineData(PathB)]
    public void Group_keeps_the_node_when_a_device_is_removed_and_returns(string returnPath)
    {
        FakeBus bus = new();
        bus.Connect(PathA);
        MsiPsuGroup group = bus.Open();
        IHardware psu = AssertReads(group);

        bus.Disconnect(PathA);
        bus.RaiseChanged();
        bus.WaitForScans(2);
        psu.Update();
        Assert.All(psu.Sensors, s => Assert.Null(s.Value));

        bus.Connect(returnPath);
        bus.RaiseChanged();
        bus.WaitForScans(3);
        if (returnPath != PathA)
            bus.WaitForLog("reconnected");

        Assert.Same(psu, AssertReads(group));
        group.Close();
    }

    [Fact]
    public void Group_closed_while_waiting_adds_nothing()
    {
        FakeBus bus = new();
        bus.Connect(PathA, queryable: false);
        MsiPsuGroup group = bus.Open();

        group.Close();
        int scans = bus.Scans;
        bus.Connect(PathA);
        bus.RaiseChanged();

        // Longer than both the first retry and the delay after a change.
        Thread.Sleep(1500);
        Assert.Empty(group.Hardware);
        Assert.Equal(scans, bus.Scans);
    }

    [Fact]
    public void Group_close_and_reads_do_not_wait_for_a_device_being_added()
    {
        using ManualResetEventSlim opening = new();
        using ManualResetEventSlim release = new();
        FakeBus bus = new();
        MsiPsuGroup group = bus.Open();
        bool added = false;
        group.HardwareAdded += _ => added = true;

        FakeDevice device = bus.Connect(PathA);
        device.Opening = () =>
        {
            opening.Set();
            release.Wait(Wait);
        };
        bus.RaiseChanged();
        Assert.True(opening.Wait(Wait));

        Task close = Task.Run(() =>
        {
            Assert.Empty(group.Hardware);
            group.Close();
        });
        Assert.True(close.Wait(Wait / 2));

        release.Set();
        Assert.True(bus.WaitForIdle(group));
        Assert.Empty(group.Hardware);
        Assert.False(added);
        Assert.DoesNotContain(bus.Log, line => line.Contains("found"));
    }

    [Fact]
    public void Group_without_a_supported_device_enumerates_only_at_startup()
    {
        FakeBus bus = new();
        MsiPsuGroup group = bus.Open();

        // Another vendor's device, and another MSI device.
        bus.Connect(PathA.Replace("0db0", "1b1c"));
        bus.Connect(PathA.Replace("aa6f", "0001"));
        bus.RaiseChanged();
        bus.WaitForScans(2);

        // No retry follows.
        Thread.Sleep(1500);
        Assert.Equal(2, bus.Scans);
        Assert.Equal(1, bus.Enumerations);
        Assert.Empty(bus.Log);
        group.Close();
    }

    private static IHardware AssertReads(MsiPsuGroup group)
    {
        IHardware psu = Assert.Single(group.Hardware);
        psu.Update();
        Assert.Equal("/psu/msi/0", psu.Identifier.ToString());
        Assert.Equal(250, psu.Sensors.Single(s => s.Identifier.ToString() == "/psu/msi/0/power/9").Value);
        return psu;
    }

    private sealed class FakeBus : DeviceList
    {
        private readonly Dictionary<string, (string ListedAs, FakeDevice Device, bool Queryable)> _connected = new();
        private readonly List<string> _log = new();
        private int _enumerations;
        private int _scans;

        public override bool AreDriversBeingInstalled => false;
        public int Enumerations => Volatile.Read(ref _enumerations);
        public int Scans => Volatile.Read(ref _scans);
        public string[] Log { get { lock (_log) return _log.ToArray(); } }

        public MsiPsuGroup Open() => new(new NoSettings(), this, ListPaths, line => { lock (_log) _log.Add(line); });

        public FakeDevice Connect(string path, bool queryable = true, string listedAs = null)
        {
            FakeDevice device = new(0xaa6f, new()
            {
                ["FA51"] = TsHandshake,
                ["51E0"] = TsFanSpinning,
                ["51D1"] = TsRuntime
            }, path);
            // A handle opened by path fails once that path is gone, and works again when it is back.
            device.Opening = () =>
            {
                lock (_connected)
                {
                    if (!_connected.ContainsKey(path))
                        throw new System.IO.IOException();
                }
            };
            lock (_connected)
                _connected[path] = (listedAs ?? path, device, queryable);
            return device;
        }

        public void Disconnect(string path)
        {
            lock (_connected)
                _connected.Remove(path);
        }

        public override IEnumerable<Device> GetAllDevices()
        {
            Interlocked.Increment(ref _enumerations);
            lock (_connected)
                return _connected.Values.Where(x => x.Queryable).Select(x => x.Device).ToArray();
        }

        public void WaitForScans(int count) => Assert.True(SpinWait.SpinUntil(() => Scans >= count, Wait));

        public void WaitForLog(string text) => Assert.True(SpinWait.SpinUntil(() => Log.Any(line => line.Contains(text)), Wait));

        // A scan after Close returns without listing, so once this one is through the earlier scan has ended.
        public bool WaitForIdle(MsiPsuGroup group) => Task.Run(() => group.Scan(false)).Wait(Wait);

        private IEnumerable<string> ListPaths()
        {
            lock (_connected)
            {
                string[] paths = _connected.Values.Select(x => x.ListedAs).ToArray();
                Interlocked.Increment(ref _scans);
                return paths;
            }
        }
    }
}
