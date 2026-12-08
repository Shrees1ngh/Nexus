namespace Nexus.Core.Protocol;

/// <summary>
/// Represents a peer's supported protocol version range.
/// </summary>
public readonly record struct VersionRange(int ProtocolVersion, int MinProtocolVersion)
{
    public bool IsValid => ProtocolVersion >= 1 && MinProtocolVersion >= 1 && MinProtocolVersion <= ProtocolVersion;
}

/// <summary>
/// Outcome of negotiating a mutually supported protocol version between two peers.
/// </summary>
public sealed record VersionNegotiationResult(
    bool IsCompatible,
    int? SelectedVersion,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Negotiates the highest mutually supported protocol version between local and remote peers.
/// </summary>
public static class ProtocolNegotiator
{
    public const int CurrentProtocolVersion = 1;
    public const int CurrentMinProtocolVersion = 1;

    public static VersionNegotiationResult Negotiate(VersionRange local, VersionRange remote)
    {
        if (!local.IsValid)
        {
            return new VersionNegotiationResult(
                false,
                null,
                ProtocolErrorCodes.InvalidEnvelope,
                "Local protocol version range is invalid.");
        }

        if (!remote.IsValid)
        {
            return new VersionNegotiationResult(
                false,
                null,
                ProtocolErrorCodes.IncompatibleVersion,
                "Remote protocol version range is invalid.");
        }

        var selected = Math.Min(local.ProtocolVersion, remote.ProtocolVersion);
        if (selected < local.MinProtocolVersion || selected < remote.MinProtocolVersion)
        {
            return new VersionNegotiationResult(
                false,
                null,
                ProtocolErrorCodes.IncompatibleVersion,
                $"No mutually supported protocol version (local={local.MinProtocolVersion}..{local.ProtocolVersion}, remote={remote.MinProtocolVersion}..{remote.ProtocolVersion}).");
        }

        return new VersionNegotiationResult(true, selected, null, null);
    }
}
