// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) 2024 demorfi<demorfi@gmail.com>
// Copyright (C) LibreHardwareMonitor and Contributors.
// All Rights Reserved.

using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using HidSharp;

namespace LibreHardwareMonitor.Hardware.Psu.Msi;

internal static class UsbApi
{
    public enum IndexInfo : int
    {
        VOLTS_12V1 = 0,
        VOLTS_12V2 = 2,
        VOLTS_12V3 = 4,
        VOLTS_12V4 = 6,
        VOLTS_12V5 = 8,
        VOLTS_12 = 10,
        VOLTS_5 = 12,
        VOLTS_3V3 = 14,
        AMPS_12V1 = 1,
        AMPS_12V2 = 3,
        AMPS_12V3 = 5,
        AMPS_12V4 = 7,
        AMPS_12V5 = 9,
        AMPS_12 = 11,
        AMPS_5 = 13,
        AMPS_3V3 = 15,

        PSU_OUT = 16,
        EFFICIENCY = 17,
        TEMP = 18,
        FAN_RPM = 19,
        RUNTIME = 20,

        /// <summary>Connector 1 pin 1; the other pins follow, connector 2 after connector 1.</summary>
        AMPS_PIN_FIRST = 21
    }

    public const int PinCount = 12;

    private const int TimeoutMs = 250;
    private const int ReportLength = 65;

    // Report ID, command echo and register echo come before the payload.
    private const int PayloadOffset = 3;

    public static FirmwareInfo FwInfo(HidStream stream)
    {
        if (!Request(stream, new byte[2] { 0xFA, 0x51 }, out byte[] productArr, 1))
            throw new ProtocolError(stream.Device, "Can't read product name");

        return new FirmwareInfo { Vendor = "MSI", Product = ArrayToString(productArr) };
    }

    private static string ArrayToString(byte[] ar)
    {
        return Encoding.ASCII.GetString(ar.TakeWhile(x => x != 0).ToArray());
    }

    private static float Linear11ToFloat32(ushort val)
    {
        int exp = (short)val >> 11;
        int mant = ((short)(val & 0x7ff) << 5) >> 5;
        return mant * (float)Math.Pow(2, exp);
    }

    private static bool Request(HidStream stream, byte[] command, out byte[] response, int offset = 0)
    {
        byte[] buffer = new byte[64];
        Array.Copy(command, 0, buffer, 1, 2);
        stream.Write(buffer);

        byte[] reply = stream.Read();
        response = new byte[42];
        Array.Copy(reply, 2 + offset, response, 0, 42);

        return reply[0] == buffer[0] && reply[1] == buffer[1];
    }

    public static float[] InfoList(HidStream stream)
    {
        int length = Enum.GetNames(typeof(IndexInfo)).Length;
        float[] info = new float[length];

        if (!Request(stream, new byte[2] { 0x51, 0xE0 }, out byte[] basic))
            throw new ProtocolError(stream.Device, "Can't read basic info");

        // basic has information only about the first 20 sensors
        for (int i = 0; i < 20; i++)
        {
            byte[] replyData = new byte[4];
            Array.Copy(basic, (i * 2) + 1, replyData, 0, 2);
            info[i] = Linear11ToFloat32((ushort)BitConverter.ToInt32(replyData, 0));
        }

        // runtime info
        Request(stream, new byte[2] { 0x51, 0xD1 }, out byte[] runtime);
        info[(int)IndexInfo.RUNTIME] = BitConverter.ToInt32(runtime, 0) / 100;

        return info;
    }

    /// <summary>Wakes a TS model's telemetry and returns its product name.</summary>
    public static string Handshake(HidStream stream)
    {
        if (!TryRequest(stream, 0xFA, 0x51, out byte[] reply))
            throw new ProtocolError(stream.Device, "Can't read product name");

        return ArrayToString(reply.Skip(PayloadOffset).ToArray());
    }

    /// <summary>Reads the TS models, whose layout differs from <see cref="InfoList" />. Null when there is no valid reply; a missing runtime is NaN.</summary>
    public static float[] PinCurrentsInfoList(HidStream stream)
    {
        if (!TryRequest(stream, 0x51, 0xE0, out byte[] reply))
            return null;

        float[] info = new float[(int)IndexInfo.AMPS_PIN_FIRST + PinCount];
        info[(int)IndexInfo.AMPS_12] = Word(0);
        info[(int)IndexInfo.AMPS_5] = Word(2);
        info[(int)IndexInfo.AMPS_3V3] = Word(4);

        for (int pin = 0; pin < PinCount; pin++)
            info[(int)IndexInfo.AMPS_PIN_FIRST + pin] = Word(6 + (pin * 2));

        info[(int)IndexInfo.PSU_OUT] = Word(30);
        info[(int)IndexInfo.EFFICIENCY] = Word(32);
        info[(int)IndexInfo.TEMP] = Word(34);
        info[(int)IndexInfo.FAN_RPM] = Word(36);
        info[(int)IndexInfo.VOLTS_12] = Word(38);
        info[(int)IndexInfo.VOLTS_5] = Word(40);
        info[(int)IndexInfo.VOLTS_3V3] = Word(42);

        // A running PC always has +12V, so a blank report is not a reading.
        if (info[(int)IndexInfo.VOLTS_12] <= 0)
            return null;

        info[(int)IndexInfo.RUNTIME] = TryRequest(stream, 0x51, 0xD1, out byte[] runtime)
            ? BitConverter.ToUInt32(runtime, PayloadOffset)
            : float.NaN;

        return info;

        // Linear11ToFloat32 never sign-extends the mantissa, which would turn a slightly negative pin current into 128 A.
        float Word(int offset)
        {
            short val = BitConverter.ToInt16(reply, PayloadOffset + offset);
            return ((short)(val << 5) >> 5) * (float)Math.Pow(2, val >> 11);
        }
    }

    // Windows hands every open handle all input reports, so replies to other apps polling the same device are skipped here.
    private static bool TryRequest(HidStream stream, byte command, byte register, out byte[] reply)
    {
        byte[] buffer = new byte[ReportLength];
        buffer[1] = command;
        buffer[2] = register;

        stream.WriteTimeout = TimeoutMs;
        Stopwatch elapsed = Stopwatch.StartNew();

        try
        {
            stream.Write(buffer);

            int remaining;
            while ((remaining = TimeoutMs - (int)elapsed.ElapsedMilliseconds) > 0)
            {
                stream.ReadTimeout = remaining;
                reply = stream.Read();
                if (IsReplyTo(reply, command, register))
                    return true;
            }
        }
        catch (TimeoutException)
        {
            // No reply in time.
        }

        reply = null;
        return false;
    }

    private static bool IsReplyTo(byte[] reply, byte command, byte register)
    {
        if (reply.Length != ReportLength || reply[0] != 0 || reply[1] != command || reply[2] != register)
            return false;

        // A refused read is FE followed only by padding.
        return reply[PayloadOffset] != 0xFE || reply.Skip(PayloadOffset + 1).Any(x => x != 0);
    }

    public struct FirmwareInfo
    {
        public string Vendor;
        public string Product;
    }
}
