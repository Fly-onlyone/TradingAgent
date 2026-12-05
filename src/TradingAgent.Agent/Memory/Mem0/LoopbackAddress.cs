using System.Net;
using System.Net.Sockets;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>Tells whether an address points at a server on this computer.</summary>
/// <remarks>
/// <para>
/// The memory kit sends every memory, every chat turn and every question to the embedding server and
/// the chat model it is given. Those must be on this computer, or the user's memories leave it. So the
/// kit is never started with any other address; the kit checks the same rule again on its side.
/// </para>
/// <para>
/// Judged on the text alone, with no DNS lookup: a name that resolves to 127.0.0.1 today can resolve
/// elsewhere tomorrow. Only the name <c>localhost</c> itself is taken as a name. An address with a user
/// name or password in it is refused: <c>http://127.0.0.1@evil.com</c> goes to evil.com, and nothing
/// local needs one.
/// </para>
/// </remarks>
public static class LoopbackAddress
{
    /// <summary>
    /// True when <paramref name="address"/> is an http or https address whose host is
    /// <c>localhost</c>, in 127.0.0.0/8, or <c>::1</c>.
    /// </summary>
    public static bool IsLocal(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)
            || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        switch (uri.HostNameType)
        {
            case UriHostNameType.Dns:
                // Exactly the name: "localhost.evil.com" and "127.0.0.1.evil.com" are names of other machines.
                return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
            case UriHostNameType.IPv4:
                return IPAddress.TryParse(uri.Host, out var v4)
                    && v4.AddressFamily == AddressFamily.InterNetwork
                    && v4.GetAddressBytes()[0] == 127;
            case UriHostNameType.IPv6:
                // DnsSafeHost is the address without its brackets.
                return IPAddress.TryParse(uri.DnsSafeHost, out var v6) && v6.Equals(IPAddress.IPv6Loopback);
            default:
                return false;
        }
    }
}
