using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Pucksley.Plugins.SplashMe;

/// <summary>
/// SplashMe command protocol v2, the part the hub uses: the signed envelope, the state frame, and
/// the <c>aux_names</c> answer. Ported from <c>pv2.py</c> of the SplashMe Home Assistant integration
/// (github.com/laboratoryyingong/splashme-home-assistant, commit 84bdb40, Apache-2.0). Every integer
/// on the wire is little-endian.
/// </summary>
internal static class Pv2
{
    public const byte EnvelopeVersion = 0x01;
    const int CmacLength = 4;
    const int EnvelopeOverhead = 1 + 4 + CmacLength;

    const byte SectionA = 0x01, SectionB = 0x02, SectionTail = 0x04;

    /// <summary>AES-128-CMAC (RFC 4493) truncated to 4 bytes.</summary>
    public static byte[] Cmac4(byte[] key, ReadOnlySpan<byte> data) => Cmac(key, data)[..CmacLength];

    /// <summary>AES-128-CMAC (RFC 4493).</summary>
    public static byte[] Cmac(byte[] key, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var l = aes.EncryptEcb(new byte[16], PaddingMode.None);
        var k1 = Shift(l);
        var k2 = Shift(k1);

        int blocks = Math.Max(1, (data.Length + 15) / 16);
        bool whole = data.Length > 0 && data.Length % 16 == 0;
        var last = new byte[16];
        var tail = data[((blocks - 1) * 16)..];
        tail.CopyTo(last);
        if (!whole) last[tail.Length] = 0x80;
        var sub = whole ? k1 : k2;
        for (int i = 0; i < 16; i++) last[i] ^= sub[i];

        var x = new byte[16];
        var block = new byte[16];
        for (int b = 0; b < blocks - 1; b++)
        {
            for (int i = 0; i < 16; i++) block[i] = (byte)(x[i] ^ data[b * 16 + i]);
            x = aes.EncryptEcb(block, PaddingMode.None);
        }
        for (int i = 0; i < 16; i++) block[i] = (byte)(x[i] ^ last[i]);
        return aes.EncryptEcb(block, PaddingMode.None);

        static byte[] Shift(byte[] v)
        {
            var o = new byte[16];
            for (int i = 0; i < 16; i++) o[i] = (byte)((v[i] << 1) | (i < 15 ? v[i + 1] >> 7 : 0));
            if ((v[0] & 0x80) != 0) o[15] ^= 0x87;
            return o;
        }
    }

    /// <summary>Sign a payload: <c>[ver][counter u32][payload][cmac4]</c>.</summary>
    public static byte[] Wrap(byte[] key, uint counter, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[payload.Length + EnvelopeOverhead];
        buf[0] = EnvelopeVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), counter);
        payload.CopyTo(buf.AsSpan(5));
        Cmac4(key, buf.AsSpan(0, 5 + payload.Length)).CopyTo(buf.AsSpan(5 + payload.Length));
        return buf;
    }

    /// <summary>The payload of an envelope, checked against <paramref name="key"/> when there is one.</summary>
    /// <exception cref="FormatException">Too short, an unknown version, or (with a key) a signature that doesn't match.</exception>
    public static byte[] Unwrap(byte[]? key, byte[] envelope)
    {
        if (envelope.Length < EnvelopeOverhead) throw new FormatException($"envelope too short ({envelope.Length} bytes)");
        if (envelope[0] != EnvelopeVersion) throw new FormatException($"unsupported envelope version {envelope[0]}");
        if (key is not null)
        {
            var tag = Cmac4(key, envelope.AsSpan(0, envelope.Length - CmacLength));
            if (!CryptographicOperations.FixedTimeEquals(tag, envelope.AsSpan(envelope.Length - CmacLength)))
                throw new FormatException("the signature doesn't match the key");
        }
        return envelope[5..^CmacLength];
    }

    /// <summary>The <c>cmd</c> passthrough payload: <c>[name length u8][name][json]</c>.</summary>
    public static byte[] EncodeCmd(string name, string json = "")
    {
        var n = Encoding.UTF8.GetBytes(name);
        var j = Encoding.UTF8.GetBytes(json);
        if (n.Length is 0 or > 255) throw new ArgumentException("bad command name", nameof(name));
        return [(byte)n.Length, .. n, .. j];
    }

    /// <summary>The <c>aux_names</c> answer: <c>count u8</c>, then per slot <c>[len u8][utf8]</c>.</summary>
    public static IReadOnlyList<string> DecodeAuxNames(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1) throw new FormatException("aux_names: empty answer");
        int count = payload[0], off = 1;
        var names = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            if (off >= payload.Length) throw new FormatException($"aux_names: cut short at slot {i}");
            int len = payload[off++];
            if (off + len > payload.Length) throw new FormatException($"aux_names: cut short at slot {i}");
            names.Add(Encoding.UTF8.GetString(payload.Slice(off, len)));
            off += len;
        }
        return names;
    }

    /// <summary>
    /// A state frame (<c>op=state</c>): telemetry (section A), the numeric configuration (B) and the
    /// running output countdowns (the tail). A section the mask leaves out is null.
    /// </summary>
    public static StateFrame DecodeFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2) throw new FormatException($"state frame too short ({payload.Length} bytes)");
        byte mask = payload[1];
        int off = 2;
        Telemetry? telemetry = null;
        FrameConfig? config = null;
        var timers = new List<AuxCountdown>();

        if ((mask & SectionA) != 0)
        {
            if (off >= payload.Length) throw new FormatException("cut short before section A");
            int length = payload[off++];
            if (off + length > payload.Length) throw new FormatException("section A overruns the frame");
            telemetry = DecodeTelemetry(new Reader(payload.Slice(off, length)));
            off += length;
        }
        if ((mask & SectionB) != 0)
        {
            if (off + 2 > payload.Length) throw new FormatException("cut short before section B");
            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[off..]);
            off += 2;
            if (off + length > payload.Length) throw new FormatException("section B overruns the frame");
            config = DecodeConfig(new Reader(payload.Slice(off, length)));
            off += length;
        }
        if ((mask & SectionTail) != 0)
        {
            if (off >= payload.Length) throw new FormatException("cut short before the tail");
            int length = payload[off++];
            if (off + length > payload.Length) throw new FormatException("the tail overruns the frame");
            var r = new Reader(payload.Slice(off, length));
            int n = r.U8() ?? 0;
            for (int i = 0; i < n; i++)
            {
                var (slot, remain, duration) = (r.U8(), r.U16(), r.U16());
                if (slot is null || remain is null || duration is null) break;
                timers.Add(new AuxCountdown(slot.Value, remain.Value, duration.Value));
            }
        }
        return new StateFrame(telemetry, config, timers);
    }

    static Telemetry DecodeTelemetry(Reader r)
    {
        int flags = r.U16() ?? 0;
        double water = (r.U16() ?? 0) / 10.0;
        double ambient = (r.U16() ?? 0) / 100.0;
        double ph = (r.U8() ?? 0) / 10.0;
        int orp = r.U16() ?? 0;
        r.Skip(2);                     // tds
        int flow = r.U16() ?? 0;
        int pressure = r.U16() ?? 0;
        r.Skip(2);                     // prime pressure
        int speed = r.U8() ?? 0;
        int power = r.U16() ?? 0;
        r.Skip(2);                     // pump current
        r.Skip(1);                     // drive temperature
        int mainPump = r.U8() ?? 0;
        r.Skip(2);                     // san
        r.Skip(16);                    // cost[4]

        int flags2 = 0;
        var modes = new List<int>();
        var trump = new HashSet<int>();
        if (r.U16() is int f2)
        {
            flags2 = f2;
            if (r.U8() is int n)
            {
                for (int i = 0; i < n; i++)
                {
                    if (r.U8() is not int m) break;
                    modes.Add(m);
                }
                for (int b = 0; b < (n + 7) / 8; b++)
                {
                    if (r.U8() is not int bits) break;
                    for (int bit = 0; bit < 8; bit++)
                        if (b * 8 + bit < n && (bits & (1 << bit)) != 0) trump.Add(b * 8 + bit);
                }
            }
        }
        return new Telemetry(flags, flags2, water, ambient, ph, orp, flow, pressure, speed, power, mainPump, modes, trump);
    }

    static FrameConfig DecodeConfig(Reader r)
    {
        r.Skip(1 + 2 + 1 + 2);         // pool size, electricity cost, max run current, prime time
        r.Skip(6);                     // pump speeds
        r.Skip(2 + 1 + 1 + 2 + 2);     // backwash pressure, flow retry time and cycles, min flow, min pressure
        int poolTarget = r.U8() ?? 0;
        int spaTarget = r.U8() ?? 0;
        int cfgFlags = r.U8() ?? 0;
        r.Skip(2 + 2 + 1 + 2 + 2 + 2); // heater cooldowns, solar hysteresis, ambient hysteresis, collector flush
        r.Skip(1 + 2);                 // pH dosing, pH dosing time
        int phTarget = r.U8() ?? 0;
        long acidDrum = r.U32() ?? 0;
        long acidLeft = r.U32() ?? 0;
        r.Skip(1 + 2 + 2);             // pH max dose a day, intervals, rate
        r.Skip(1);                     // ORP flags
        int orpMineral = r.U16() ?? 0;
        r.Skip(4);                     // mineral max duration a day
        int orpLiquid = r.U16() ?? 0;
        r.Skip(2);                     // liquid dose time
        long chlorineDrum = r.U32() ?? 0;
        long chlorineLeft = r.U32() ?? 0;
        r.Skip(2 + 2 + 2 + 1 + 1 + 2 + 2); // liquid dose rate, chlorine/ozone save, light modes, temperature offsets
        r.Skip(4);                     // schedules enabled
        string firmware = $"{r.U8() ?? 0}.{r.U8() ?? 0}.{r.U8() ?? 0}";
        var types = new List<int>();
        int n = r.U8() ?? 0;
        for (int i = 0; i < n; i++)
        {
            if (r.U8() is not int t) break;
            types.Add(t);
        }
        return new FrameConfig(poolTarget, spaTarget, cfgFlags, phTarget / 10.0, acidDrum, acidLeft, orpMineral, orpLiquid,
            chlorineDrum, chlorineLeft, firmware, types);
    }

    /// <summary>Reads past the section's end give null and don't move on: older frames lack trailing fields.</summary>
    ref struct Reader(ReadOnlySpan<byte> buf)
    {
        readonly ReadOnlySpan<byte> _buf = buf;
        int _off;

        public int? U8() => _off + 1 <= _buf.Length ? _buf[_off++] : null;

        public int? U16()
        {
            if (_off + 2 > _buf.Length) return null;
            int v = BinaryPrimitives.ReadUInt16LittleEndian(_buf[_off..]);
            _off += 2;
            return v;
        }

        public long? U32()
        {
            if (_off + 4 > _buf.Length) return null;
            long v = BinaryPrimitives.ReadUInt32LittleEndian(_buf[_off..]);
            _off += 4;
            return v;
        }

        public void Skip(int n) => _off = Math.Min(_off + n, _buf.Length);
    }
}

internal sealed record StateFrame(Telemetry? Telemetry, FrameConfig? Config, IReadOnlyList<AuxCountdown> Timers);

/// <summary>Section A, in units. Output modes: 0 off, 1–20 the schedule running it, 99 switched on by hand.</summary>
internal sealed record Telemetry(
    int Flags, int Flags2, double WaterC, double AmbientC, double Ph, int OrpMv, int FlowLpm, int PressureKpa,
    int PumpSpeedPct, int PumpPowerW, int MainPumpMode, IReadOnlyList<int> AuxModes, IReadOnlySet<int> AuxTrump)
{
    public const int FlagHeater = 0, FlagSolar = 1, FlagSpaHeater = 2, FlagPhDosing = 3, FlagOrpDosing = 4, FlagFlowOk = 15;
    public const int Flag2PumpCooling = 0, Flag2PumpPriming = 1, Flag2HasSpa = 6;

    public bool Flag(int bit) => (Flags & (1 << bit)) != 0;
    public bool Flag2(int bit) => (Flags2 & (1 << bit)) != 0;

    /// <summary>The dry-run state (flags bits 13–14): 3 is normal, anything else needs a look.</summary>
    public bool DryRun => ((Flags >> 13) & 3) != 3;

    public int AuxMode(int slot) => slot >= 0 && slot < AuxModes.Count ? AuxModes[slot] : 0;
}

/// <summary>Section B: targets, chemistry stock, firmware and what each output is (its type code).</summary>
internal sealed record FrameConfig(
    int PoolTargetC, int SpaTargetC, int CfgFlags, double PhTarget, long AcidDrumMl, long AcidLeftMl, int OrpMineralMv, int OrpLiquidMv,
    long ChlorineDrumMl, long ChlorineLeftMl, string Firmware, IReadOnlyList<int> AuxTypes)
{
    public int AuxType(int slot) => slot >= 0 && slot < AuxTypes.Count ? AuxTypes[slot] : -1;
}

/// <summary>A running countdown on an output (its run timer).</summary>
internal sealed record AuxCountdown(int Slot, int RemainingS, int DurationS);

/// <summary>Output type codes (the integration's lan.py).</summary>
internal static class AuxTypes
{
    public const int Empty = 0, PhDoser = 6, SpaHeater = 19, SpaAndPoolHeater = 32, MainPump = 31;

    public static bool HeatsSpa(int type) => type is SpaHeater or SpaAndPoolHeater;
}
