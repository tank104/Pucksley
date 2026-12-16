using Pucksley.Core.Tests.Support;

namespace Pucksley.Core.Tests;

/// <summary>
/// The talking face gets a head start: a face that stopped while unused (Openspline) starts again as
/// soon as someone starts talking to a puck that can show it, not only once the answer is ready.
/// </summary>
public sealed class HubTalkingFaceTests(HubFixture hub) : HubTestBase(hub)
{
    [Fact]
    public async Task Starting_to_talk_to_a_puck_that_shows_video_gets_the_face_ready()
    {
        Hub.Face.Ready = true;
        await using var puck = await Hub.ConnectApprovedAsync(caps: ["mic", "spk", "video"]);

        await puck.TalkAsync("start");
        await puck.WaitForAsync("ai", m => IsAi(m, "listening"));
        Assert.Equal(1, Hub.Face.Prepared);
        await puck.TalkAsync("cancel");
    }

    [Fact]
    public async Task A_puck_without_video_leaves_the_face_alone()
    {
        Hub.Face.Ready = true;
        await using var puck = await Hub.ConnectApprovedAsync(caps: ["mic", "spk"]);

        await puck.TalkAsync("start");
        await puck.WaitForAsync("ai", m => IsAi(m, "listening"));
        Assert.Equal(0, Hub.Face.Prepared);
        await puck.TalkAsync("cancel");
    }
}
