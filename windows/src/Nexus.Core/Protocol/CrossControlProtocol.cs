namespace Nexus.Core.Protocol;

/// <summary>Seamless mouse sharing protocol for Cross Control.</summary>
public static class CrossControlProtocol
{
    public const string Capability = "cross.control.v1";
    public const string SessionRequest = "cross.control.session.request";
    public const string SessionAck = "cross.control.session.ack";
    public const string SessionStop = "cross.control.session.stop";
    public const string Input = "cross.control.input";
    public const string Key = "cross.control.key";
    public const string EdgeReturn = "cross.control.edge.return";
    public const string Status = "cross.control.status";
    public const string Ack = "cross.control.ack";
    public const int MaxEnvelopeBytes = 2048;

    public static bool IsValidAction(string action) =>
        action is "move" or "click" or "double_click" or "long_press" or "right_click" or "middle_click" or "scroll" or "drag" or "home" or "recents" or "notifications" or "stop";

    public static bool IsValidEdge(string edge) =>
        edge is "left" or "right";

    public static bool IsValidDelta(double dx, double dy) =>
        double.IsFinite(dx) && double.IsFinite(dy) &&
        dx >= -4096 && dx <= 4096 &&
        dy >= -4096 && dy <= 4096;

    public static bool IsValidNormalized(double x, double y) =>
        double.IsFinite(x) && double.IsFinite(y) &&
        x >= 0 && x <= 1 && y >= 0 && y <= 1;

    public static bool IsValid(string action, double x, double y) =>
        IsValidAction(action) && IsValidNormalized(x, y);
}
