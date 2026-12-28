using System.Text.Json;
using Nexus.Core.Protocol;
using Nexus.Runtime;
using Nexus.Runtime.CrossControl;

namespace Nexus.Desktop.Tests;

internal static class MirrorInputTests
{
    public static void Run(Action<string> pass, Action<bool, string> assert)
    {
        assert(MirrorInput.Map(500, 500, 1000, 1000, 540, 1200) == (.5, .5), "Center tap");
        assert(MirrorInput.Map(100, 500, 1000, 1000, 540, 1200) == null, "Pillarbox ignored");
        assert(MirrorInput.Map(500, 50, 1000, 1000, 1200, 540) == null, "Letterbox ignored");
        assert(!new MirrorInput("click", double.NaN).Valid && !new MirrorInput("shell").Valid &&
            !new MirrorInput("text", Text: new string('x', 65)).Valid, "Reject malformed input");
        pass("Mirror coordinates and input bounds");

        var sent = new List<(string Type, JsonElement Body)>();
        using var service = new CrossControlService((dev, session, type, payload) =>
        {
            sent.Add((type, payload));
            return true;
        }, () => [new AuthenticatedSessionInfo("link", "phone", "test", "android", DateTimeOffset.UtcNow,
            [CrossControlProtocol.Capability])], _ => { });
        bool Tap() => service.SendMirrorInput("phone", "mirror", new("click", .23, .8));
        assert(!Tap() && service.StartMirrorControl("phone", "mirror") && !Tap(), "Require an accepted handshake");
        var nonce = sent.Last().Body.GetProperty("nonce").GetString();
        void Accept(string link, string id) => service.HandleIncomingMessage("phone", link, CrossControlProtocol.SessionAck,
            JsonSerializer.SerializeToElement(new { nonce, accepted = true, mirrorId = id }));
        Accept("stale", "mirror");
        assert(!Tap(), "Wrong connection rejected");
        Accept("link", "mirror");
        assert(Tap() && sent.Last().Body.GetProperty("x").GetDouble() == .23, "Tap after approval");
        assert(!service.SendMirrorInput("phone", "other", new("click")) &&
            !service.SendMirrorInput("other", "mirror", new("click")), "Bind to one device and mirror");
        assert(service.SendMirrorInput("phone", "mirror", new("text", Text: "Hello")) &&
            sent.Last().Type == CrossControlProtocol.Key, "Focused keyboard input");
        service.StopMirrorControl("mirror");
        assert(!Tap() && sent.Last().Type == CrossControlProtocol.SessionStop, "Stop blocks input");
        assert(service.StartMirrorControl("phone", "mirror"), "New request");
        nonce = sent.Last().Body.GetProperty("nonce").GetString();
        Accept("link", "wrong");
        assert(!Tap(), "Require matching mirror support");
        pass("Mirror control handshake, keyboard, device isolation and stop");
    }
}
