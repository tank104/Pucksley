using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pucksley.Core.Pucks;
using Pucksley.Core.Tests.Support;
using static Pucksley.Core.Tests.Support.Claude;

namespace Pucksley.Core.Tests;

/// <summary>New firmware for a puck over Wi-Fi, through the hub.</summary>
public sealed class HubFirmwareTests(HubFixture hub) : HubTestBase(hub)
{
    /// <summary>An image with the header and app description of an ESP-IDF build (what the hub reads).</summary>
    internal static byte[] Image(ushort chip = 9, string project = "pucksley", int size = 8192)
    {
        var b = new byte[size];
        b[0] = 0xE9;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), chip);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(32), 0xABCD5432);
        Encoding.ASCII.GetBytes("v9.9.9-test").CopyTo(b, 48);
        Encoding.ASCII.GetBytes(project).CopyTo(b, 80);
        Encoding.ASCII.GetBytes("12:00:00").CopyTo(b, 112);
        Encoding.ASCII.GetBytes("Dec  9 2026").CopyTo(b, 128);
        new byte[] { 0x1d, 0xd0, 0xd8, 0xc0 }.CopyTo(b, 176);
        for (int i = 256; i < size; i++) b[i] = (byte)(i * 7);
        return b;
    }

    [Fact]
    public void Reads_a_puck_image_and_refuses_other_firmware()
    {
        var info = FirmwareImage.Read(Image());
        Assert.Equal(("pucksley", "v9.9.9-test", "Dec  9 2026 12:00:00", "1dd0d8c0"), (info.Project, info.Version, info.Built, info.Elf));

        Assert.Equal("That firmware is for an ESP32-C3, not the puck's ESP32-S3.", Assert.Throws<FormatException>(() => FirmwareImage.Read(Image(chip: 5))).Message);
        Assert.Equal("That's firmware for \"spa_heat\", not the puck.", Assert.Throws<FormatException>(() => FirmwareImage.Read(Image(project: "spa_heat"))).Message);
        Assert.Contains("isn't an ESP32 firmware image", Assert.Throws<FormatException>(() => FirmwareImage.Read(new byte[4096])).Message);
        Assert.Contains("too small", Assert.Throws<FormatException>(() => FirmwareImage.Read(new byte[10])).Message);
        Assert.Contains("bigger than", Assert.Throws<FormatException>(() => FirmwareImage.Read(Image(size: FirmwareImage.MaxSize + 1))).Message);
    }

    Task<HttpResponseMessage> UploadAsync(string puckId, byte[] image)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"api/pucks/{puckId}/firmware") { Content = new ByteArrayContent(image) };
        req.Headers.Add("X-Puck-Ui", "1");
        return Hub.Http.SendAsync(req);
    }

    [Fact]
    public async Task The_puck_fetches_the_image_from_the_hub_and_the_answer_comes_once_it_runs_it()
    {
        await using var puck = await Hub.ConnectApprovedAsync();
        var image = Image();
        var answer = UploadAsync(puck.Id, image);

        var ota = await puck.WaitForAsync("ota");
        Assert.Equal(image.Length, ota["size"]!.GetValue<int>());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant(), S(ota, "sha"));
        var url = S(ota, "url")!;
        Assert.StartsWith("/clips/", url);   // a path: the puck adds the hub's address it already uses
        using (var plain = new HttpClient { BaseAddress = Hub.Http.BaseAddress })
            Assert.Equal(image, await plain.GetByteArrayAsync(url.TrimStart('/')));   // no key or header to fetch it

        await puck.SendAsync("""{"t":"ota","s":"start"}""");
        await puck.SendAsync("""{"t":"ota","s":"progress","p":40}""");
        await HubFixture.WaitUntilAsync(() => PuckUpdate(puck.Id) == "Updating: 40%", "progress on the page");
        await puck.SendAsync("""{"t":"ota","s":"done"}""");
        Assert.False(answer.IsCompleted);   // written, but not running it yet

        // it restarts, and says hello on the new build
        await Task.Delay(300);
        await puck.SendAsync(new JsonObject { ["t"] = "hello", ["fw"] = "1.0.0", ["build"] = "v9.9.9-test", ["elf"] = "1dd0d8c0", ["id"] = puck.Id });
        var r = await answer;
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("Puck-TEST is running v9.9.9-test now.", S(json, "message"));
        Assert.Null(PuckUpdate(puck.Id));
    }

    [Fact]
    public async Task A_puck_that_couldnt_update_says_why()
    {
        await using var puck = await Hub.ConnectApprovedAsync();
        var answer = UploadAsync(puck.Id, Image());
        await puck.WaitForAsync("ota");
        await puck.SendAsync("""{"t":"ota","s":"failed","m":"the download didn't match its SHA-256"}""");
        var r = await answer;
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Puck-TEST couldn't update: the download didn't match its SHA-256.", S(JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject(), "error"));
    }

    [Fact]
    public async Task Other_firmware_never_reaches_the_puck()
    {
        await using var puck = await Hub.ConnectApprovedAsync();
        var r = await UploadAsync(puck.Id, Image(chip: 5, project: "spa_heat"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("ESP32-C3", await r.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await puck.DrainAsync(TimeSpan.FromMilliseconds(300)), f => f.Type == "ota");

        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync("0000000000000000", Image())).StatusCode);
    }

    string? PuckUpdate(string id)
    {
        var status = Hub.GetJsonAsync("api/status").GetAwaiter().GetResult();
        var p = status["pucks"]!.AsArray().First(x => S(x!.AsObject(), "id") == id)!.AsObject();
        return S(p, "update");
    }
}
