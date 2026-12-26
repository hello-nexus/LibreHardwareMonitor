using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HidSharp;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Psu.Msi;
using Xunit;

namespace LibreHardwareMonitorLib.Tests;

public partial class MsiPsuTests
{
    [Fact]
    public void Meg_sensors_and_decoding_are_unchanged()
    {
        // Combined rails at payload offsets 20-31, totals at 32-39.
        FakeDevice device = new(0x56d4, new()
        {
            ["FA51"] = "FA51" + Hex("MEG Ai1300P"),
            ["51E0"] = "51E0" + "0000000000000000000000000000000000000000" + "06D348F084CA61E0AAC913E0" + "7308C0EA34006310",
            ["51D1"] = "51D1F0A00200"
        });

        MsiPsu psu = new(device, new NoSettings(), 0, "MEG Ai1300P", false);
        psu.Update();

        Assert.Equal("MSI MEG Ai1300P", psu.Name);
        Assert.Equal(new[]
        {
            "/psu/msi/0/fan/0 Case 396",
            "/psu/msi/0/temperature/1 Case 52",
            "/psu/msi/0/voltage/2 +12V 12.09375",
            "/psu/msi/0/current/3 +12V 18",
            "/psu/msi/0/voltage/4 +5V 5.03125",
            "/psu/msi/0/current/5 +5V 6.0625",
            "/psu/msi/0/voltage/6 +3.3V 3.328125",
            "/psu/msi/0/current/7 +3.3V 1.1875",
            "/psu/msi/0/level/8 PSU Efficiency 88",
            "/psu/msi/0/power/9 PSU Out 230",
            "/psu/msi/0/timespan/10 Total Runtime 441018"
        }, Describe(psu));
    }

    private const string TsHandshake = "FA514D504720416931333030545300";

    // Recorded from an MPG Ai1300TS with the fan stopped, and with it spinning.
    private const string TsFanStopped = "51E038F066E010E000E000E000E000E000E000E000E000E000E000E000E000E06608AFEA3800001006D384CAAAC90000";
    private const string TsFanSpinning = "51E048F061E013E000E000E000E000E000E000E000E000E000E000E000E000E07D08D0EA3200631006D384CAAAC90000";
    private const string TsRuntime = "51D1F0A00200";

    [Fact]
    public void Ts_recorded_reports_decode()
    {
        FakeDevice device = TsDevice(TsFanSpinning);
        MsiPsu psu = TsPsu(device);
        psu.Update();

        Assert.Equal("MSI MPG Ai1300TS", psu.Name);
        Assert.Equal(new[]
        {
            "/psu/msi/0/fan/0 Case 396",
            "/psu/msi/0/temperature/1 Case 50",
            "/psu/msi/0/voltage/2 +12V 12.09375",
            "/psu/msi/0/current/3 +12V 18",
            "/psu/msi/0/voltage/4 +5V 5.03125",
            "/psu/msi/0/current/5 +5V 6.0625",
            "/psu/msi/0/voltage/6 +3.3V 3.328125",
            "/psu/msi/0/current/7 +3.3V 1.1875",
            "/psu/msi/0/level/8 PSU Efficiency 90",
            "/psu/msi/0/power/9 PSU Out 250",
            "/psu/msi/0/timespan/10 Total Runtime 172272"
        }, Describe(psu).Take(11));
        Assert.Equal(
            from connector in new[] { 1, 2 }
            from pin in Enumerable.Range(1, 6)
            select $"/psu/msi/0/current/{(connector - 1) * 6 + pin + 10} 12V-2x6 #{connector} Pin {pin} 0",
            Describe(psu).Skip(11));

        device.Replies["51E0"] = TsFanStopped;
        psu.Update();

        Assert.Equal(0, Value(psu, 0));
        Assert.Equal(56, Value(psu, 1));
        Assert.Equal(14, Value(psu, 3));
        Assert.Equal(85.875f, Value(psu, 8));
        Assert.Equal(204, Value(psu, 9));

        // Nothing but the handshake and the two reads ever goes out.
        Assert.Equal(new[] { "FA51", "51E0", "51D1", "51E0", "51D1" }, device.Sent);
    }

    [Fact]
    public void Ts_pin_currents_map_to_their_connector_and_pin()
    {
        // The recorded report with 1 A to 12 A written over the twelve idle pins.
        string pins = string.Concat(Enumerable.Range(1, 12).Select(amps => $"{amps * 16 & 0xFF:X2}E0"));
        MsiPsu psu = TsPsu(TsDevice(TsFanSpinning.Substring(0, 16) + pins + TsFanSpinning.Substring(64)));
        psu.Update();

        for (int i = 0; i < 12; i++)
            Assert.Equal(i + 1, Value(psu, 11 + i));

        Assert.Equal(250, Value(psu, 9));
    }

    [Fact]
    public void Ts_slightly_negative_pin_current_stays_small()
    {
        // Pin 1 at -1/16 A.
        MsiPsu psu = TsPsu(TsDevice(TsFanSpinning.Substring(0, 16) + "FFE7" + TsFanSpinning.Substring(20)));
        psu.Update();

        Assert.Equal(-0.0625f, Value(psu, 11));
    }

    [Theory]
    [InlineData("51E0FE")] // refused
    [InlineData("51E0")] // blank
    [InlineData("51FE")] // refused, no register echo
    [InlineData("00FE")] // no handshake yet
    [InlineData("51E100")] // another register
    [InlineData("FA514D504720416931333030545300")] // another command
    [InlineData("short:51E048F061E013E000E0")]
    [InlineData("")] // silence
    public void Ts_invalid_reply_leaves_no_value_and_recovers(string bad)
    {
        FakeDevice device = TsDevice(TsFanSpinning);
        MsiPsu psu = TsPsu(device);
        psu.Update();

        device.Replies["51E0"] = bad;
        psu.Update();
        Assert.All(psu.Sensors, s => Assert.Null(s.Value));

        device.Replies["51E0"] = TsFanSpinning;
        psu.Update();
        Assert.Equal(250, Value(psu, 9));
        Assert.Equal(2, device.Sent.Count(c => c == "FA51"));
    }

    [Fact]
    public void Ts_replies_meant_for_another_app_are_skipped()
    {
        MsiPsu psu = TsPsu(TsDevice("51C100|51E0FE|" + TsFanSpinning));
        psu.Update();

        Assert.Equal(250, Value(psu, 9));
    }

    [Fact]
    public void Ts_missing_runtime_keeps_the_other_sensors()
    {
        FakeDevice device = TsDevice(TsFanSpinning);
        device.Replies["51D1"] = "51D1FE";
        MsiPsu psu = TsPsu(device);
        psu.Update();

        Assert.Null(Value(psu, 10));
        Assert.Equal(250, Value(psu, 9));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_handshake_at_startup_keeps_the_device(bool hasPinCurrents)
    {
        FakeDevice device = new(0, new());
        MsiPsu psu = new(device, new NoSettings(), 0, "Model", hasPinCurrents);
        Assert.Equal("MSI Model", psu.Name);

        device.Replies["FA51"] = TsHandshake;
        device.Replies["51E0"] = TsFanSpinning;
        device.Replies["51D1"] = TsRuntime;
        psu.Update();
        Assert.All(psu.Sensors, s => Assert.NotNull(s.Value));
    }

    [Fact]
    public void Meg_that_never_answered_is_asked_with_a_short_timeout()
    {
        FakeDevice device = new(0x56d4, new());
        MsiPsu psu = new(device, new NoSettings(), 0, "MEG Ai1300P", false);
        Assert.Equal(new[] { 3000 }, device.ReadTimeouts);

        psu.Update();
        psu.Update();
        Assert.Equal(new[] { 3000, 250, 250 }, device.ReadTimeouts);

        device.Replies["FA51"] = "FA51" + Hex("MEG Ai1300P");
        device.Replies["51E0"] = "51E0" + "0000000000000000000000000000000000000000" + "06D348F084CA61E0AAC913E0" + "7308C0EA34006310";
        device.Replies["51D1"] = "51D1F0A00200";
        psu.Update();
        Assert.Equal(230, Value(psu, 9));

        // Once it has answered, reads wait as long as they always did.
        device.ReadTimeouts.Clear();
        psu.Update();
        Assert.Equal(new[] { 3000, 3000 }, device.ReadTimeouts);
    }

    [Theory]
    [InlineData("")] // silence, as after sleep
    [InlineData("00FE")] // no handshake yet
    public void Meg_keeps_its_values_for_one_failed_read_and_clears_them_on_the_next(string bad)
    {
        const string telemetry = "51E0" + "0000000000000000000000000000000000000000" + "06D348F084CA61E0AAC913E0" + "7308C0EA34006310";
        FakeDevice device = new(0x56d4, new()
        {
            ["FA51"] = "FA51" + Hex("MEG Ai1300P"),
            ["51E0"] = telemetry,
            ["51D1"] = "51D1F0A00200"
        });
        List<string> log = new();
        MsiPsu psu = new(device, new NoSettings(), 0, "MEG Ai1300P", false, log.Add);
        psu.Update();
        string[] before = Describe(psu);

        device.Replies["51E0"] = bad;
        Assert.ThrowsAny<Exception>(psu.Update);
        Assert.Equal(before, Describe(psu));
        Assert.Empty(log);

        // Only the first failed read may wait the long timeout.
        device.Sent.Clear();
        device.ReadTimeouts.Clear();
        psu.Update();
        Assert.Equal(new[] { "FA51", "51E0" }, device.Sent);
        Assert.Equal(new[] { 250, 250 }, device.ReadTimeouts);
        Assert.All(psu.Sensors, s => Assert.Null(s.Value));

        // One line per outage, not one per poll.
        psu.Update();
        Assert.Matches(@"^\[lhm\] MSI PSU read failed after \d+ ms \(limit 250 ms per reply\): MSI MEG Ai1300P: \w+; last good read took \d+ ms$", Assert.Single(log));

        device.Replies["51E0"] = telemetry;
        psu.Update();
        Assert.Equal(before, Describe(psu));

        device.Sent.Clear();
        device.ReadTimeouts.Clear();
        psu.Update();
        Assert.Equal(new[] { "51E0", "51D1" }, device.Sent);
        Assert.Equal(new[] { 3000, 3000 }, device.ReadTimeouts);
    }

    [Fact]
    public void Meg_that_answers_slowly_is_not_cut_off_after_one_failed_read()
    {
        FakeDevice device = new(0x56d4, new()
        {
            ["FA51"] = "FA51" + Hex("MEG Ai1300P"),
            ["51E0"] = "51E0" + "0000000000000000000000000000000000000000" + "06D348F084CA61E0AAC913E0" + "7308C0EA34006310",
            ["51D1"] = "51D1F0A00200"
        });
        MsiPsu psu = new(device, new NoSettings(), 0, "MEG Ai1300P", false);
        device.Opening = () => Thread.Sleep(300);
        psu.Update();

        string telemetry = device.Replies["51E0"];
        device.Replies["51E0"] = "";
        Assert.ThrowsAny<Exception>(psu.Update);
        device.Replies["51E0"] = telemetry;
        device.ReadTimeouts.Clear();
        psu.Update();

        Assert.All(device.ReadTimeouts, ms => Assert.InRange(ms, 600, 3000));
        Assert.Equal(230, Value(psu, 9));
    }

    private static FakeDevice TsDevice(string telemetry) => new(0xaa6f, new()
    {
        ["FA51"] = TsHandshake,
        ["51E0"] = telemetry,
        ["51D1"] = TsRuntime
    });

    private static MsiPsu TsPsu(FakeDevice device) => new(device, new NoSettings(), 0, "MPG Ai1300TS", true);

    private static float? Value(MsiPsu psu, int index) => psu.Sensors.Single(s => s.Index == index).Value;

    private static string[] Describe(MsiPsu psu) => psu.Sensors
        .OrderBy(s => s.Index)
        .Select(s => FormattableString.Invariant($"{s.Identifier} {s.Name} {s.Value}"))
        .ToArray();

    private static string Hex(string ascii) => Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(ascii));

    private sealed class NoSettings : ISettings
    {
        public bool Contains(string name) => false;
        public void SetValue(string name, string value) { }
        public string GetValue(string name, string value) => value;
        public void Remove(string name) { }
    }

    private sealed class FakeDevice(int productId, Dictionary<string, string> replies, string path = "fake") : HidDevice
    {
        public Dictionary<string, string> Replies { get; } = replies;
        public List<string> Sent { get; } = new();
        public List<int> ReadTimeouts { get; } = new();
        public override int ProductID => productId;
        public override int VendorID => 0x0db0;
        public override int ReleaseNumberBcd => 0;
        public Action Opening { get; set; }
        public override string DevicePath => path;
        public override string GetFileSystemName() => "fake";
        public override int GetMaxInputReportLength() => 65;
        public override int GetMaxOutputReportLength() => 65;
        public override int GetMaxFeatureReportLength() => 0;
        protected override DeviceStream OpenDeviceDirectly(OpenConfiguration openConfig)
        {
            Opening?.Invoke();
            return new FakeStream(this);
        }
    }

    private sealed class FakeStream(FakeDevice device) : HidStream(device)
    {
        private readonly Queue<byte[]> _pending = new();
        public override int ReadTimeout { get; set; } = 3000;
        public override int WriteTimeout { get; set; } = 3000;

        public override void Write(byte[] buffer, int offset, int count)
        {
            string command = Convert.ToHexString(buffer, offset + 1, 2);
            device.Sent.Add(command);
            if (!device.Replies.TryGetValue(command, out string replies) || replies == "")
                return;

            // "short:" keeps the reply's own length; everything else is a full zero-padded report.
            foreach (string reply in replies.Split('|'))
            {
                bool isShort = reply.StartsWith("short:");
                byte[] payload = Convert.FromHexString(isShort ? reply.Substring(6) : reply);
                byte[] report = new byte[isShort ? payload.Length + 1 : 65];
                payload.CopyTo(report, 1);
                _pending.Enqueue(report);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            device.ReadTimeouts.Add(ReadTimeout);
            if (_pending.Count == 0)
                throw new TimeoutException();

            byte[] report = _pending.Dequeue();
            report.CopyTo(buffer, offset);
            return report.Length;
        }

        public override void GetFeature(byte[] buffer, int offset, int count) => throw new IOException();
        public override void SetFeature(byte[] buffer, int offset, int count) => throw new IOException();
    }
}
