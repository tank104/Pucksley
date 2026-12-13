using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Pucksley.Core.Pucks;

/// <summary>What became of a firmware update.</summary>
public sealed record FirmwareUpdateResult(bool Ok, string Message, string? Version = null);

/// <summary>
/// Firmware updates over Wi-Fi: the hub serves the image as a short-lived clip and tells the puck
/// where it is and its SHA-256 (<c>ota</c>); the puck fetches it, writes its other app slot, restarts
/// into it, and keeps it once this hub welcomes it again (see firmware/main/hub/ota.cpp).
/// </summary>
public sealed partial class PuckManager
{
    /// <summary>How long a puck gets to download and write an image, and then to come back running it. Tests shorten them.</summary>
    internal static TimeSpan UpdateWriteTimeout { get; set; } = TimeSpan.FromMinutes(4);
    internal static TimeSpan UpdateReturnTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Sends new firmware to a puck over Wi-Fi and waits until it's running it, or says why not.</summary>
    public async Task<FirmwareUpdateResult> UpdateFirmwareAsync(string puckId, byte[] image, CancellationToken cancel)
    {
        FirmwareImage info;
        try
        {
            info = FirmwareImage.Read(image);
        }
        catch (FormatException e)
        {
            return new(false, e.Message);
        }
        if (Session(puckId) is not { } s) return new(false, "That puck isn't connected.");
        var wifi = s.Connections.FirstOrDefault(c => c.Kind == "wifi" && !c.IsClosed);
        if (wifi is null) return new(false, $"{s.Name} isn't on Wi-Fi, and updates go over Wi-Fi. Over USB, flash it with idf.py.");
        if (!s.TryBeginUpdate(out var written)) return new(false, $"{s.Name} is already being updated.");
        try
        {
            var path = Plugins.Runtime.PublishClip(image, "application/octet-stream", TimeSpan.FromMinutes(15)).AbsolutePath;
            var sha = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
            _log.LogInformation("Updating {Puck} to {Version} ({Size} bytes, built {Built})", s.Name, info.Version, image.Length, info.Built);
            StatusChanged();
            wifi.Send(new JsonObject { ["t"] = "ota", ["url"] = path, ["size"] = image.Length, ["sha"] = sha });

            string? failure;
            try
            {
                failure = await written.WaitAsync(UpdateWriteTimeout, cancel).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new(false, $"{s.Name} didn't finish the update within {UpdateWriteTimeout.TotalMinutes:0} minutes.");
            }
            if (failure is not null) return new(false, $"{s.Name} couldn't update: {failure}.");

            // It restarts into the new firmware and says hello again
            var writtenAt = DateTimeOffset.UtcNow;
            var deadline = DateTime.UtcNow + UpdateReturnTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, cancel).ConfigureAwait(false);
                if (Session(puckId) is not { } back || back.HelloAt <= writtenAt) continue;
                if (back.Elf.Length > 0 && !info.Elf.StartsWith(back.Elf, StringComparison.OrdinalIgnoreCase))
                    return new(false, $"{back.Name} went back to the firmware it had ({back.Build}, {back.Elf}): the new one didn't start properly.");
                _log.LogInformation("{Puck} is running {Version}", back.Name, info.Version);
                return new(true, $"{back.Name} is running {info.Version} now.", info.Version);
            }
            return new(false, $"{s.Name} wrote the update and restarted, but isn't back yet. If the new firmware can't reach the hub, it goes back to the old one.");
        }
        finally
        {
            s.EndUpdate();
        }
    }
}
