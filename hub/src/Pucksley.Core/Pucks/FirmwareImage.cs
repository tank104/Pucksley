using System.Buffers.Binary;
using System.Text;

namespace Pucksley.Core.Pucks;

/// <summary>
/// A puck firmware image (<c>firmware/build/pucksley.bin</c>), read before it goes to a puck: an
/// ESP32-S3 app of the <c>pucksley</c> project that fits one of the puck's app slots. Other ESP32
/// projects' images are refused by their chip or project name.
/// </summary>
/// <param name="Version">The build's <c>git describe</c>, e.g. <c>v1.2.1-13-gb18b3a5</c>.</param>
/// <param name="Elf">The start of the build's ELF SHA-256 (8 hex characters), as the puck reports it in <c>hello</c>.</param>
public sealed record FirmwareImage(string Project, string Version, string Built, string Elf)
{
    /// <summary>One app slot (firmware/partitions.csv).</summary>
    public const int MaxSize = 0x600000;

    const byte ImageMagic = 0xE9;
    const uint AppDescMagic = 0xABCD5432;
    const ushort Esp32S3 = 9;

    /// <exception cref="FormatException">Not puck firmware: says why in a sentence.</exception>
    public static FirmwareImage Read(byte[] b)
    {
        if (b.Length < 256) throw new FormatException("That's too small to be firmware.");
        if (b.Length > MaxSize) throw new FormatException($"That's bigger than the puck's app slot ({MaxSize / (1024 * 1024)} MB).");
        if (b[0] != ImageMagic) throw new FormatException("That isn't an ESP32 firmware image. Send firmware/build/pucksley.bin.");
        var chip = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(12));
        if (chip != Esp32S3) throw new FormatException($"That firmware is for an {ChipName(chip)}, not the puck's ESP32-S3.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(32)) != AppDescMagic)
            throw new FormatException("That image has no app description. Send firmware/build/pucksley.bin.");
        var project = Text(b, 80, 32);
        if (project != "pucksley") throw new FormatException($"That's firmware for \"{project}\", not the puck.");
        return new FirmwareImage(project, Text(b, 48, 32), $"{Text(b, 128, 16)} {Text(b, 112, 16)}", Convert.ToHexString(b, 176, 4).ToLowerInvariant());
    }

    static string Text(byte[] b, int offset, int length)
    {
        var span = b.AsSpan(offset, length);
        int end = span.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? span : span[..end]).Trim();
    }

    static string ChipName(ushort chip) => chip switch
    {
        0 => "ESP32",
        2 => "ESP32-S2",
        5 => "ESP32-C3",
        12 => "ESP32-C2",
        13 => "ESP32-C6",
        16 => "ESP32-H2",
        18 => "ESP32-P4",
        _ => $"unknown chip ({chip})",
    };
}
