using System;
using System.Collections.Generic;
using System.Globalization;

namespace V12.Core.Networking;

/// <summary>
/// The host/client launch switches shared by the multiplayer samples. One parser
/// for both keeps the command line identical across gamepaks instead of each one
/// growing its own precedence rules.
/// <para>
/// Supported forms:
/// <code>
///   --host                     host on all interfaces (0.0.0.0)
///   --host 192.168.0.107       host, listening only on that address
///   --host 192.168.0.107:7788  host on that address and port
///   --host [::1]:7788          host on that IPv6 address and port
///   --bind 192.168.0.107       explicit spelling of the host bind address
///   --join 10.0.0.5            join a host on the default port
///   --join 10.0.0.5:7788       join a host on a specific port
///   --join [::1]:7788          IPv6 endpoint
///   --server 10.0.0.5          alias for --join
///   --HostAddress 10.0.0.5     the run scripts' spelling, also accepted
///   --mode host|client|solo    explicit mode
///   --port 7788                UDP port
///   --solo / --off             local only
/// </code>
/// <c>--host &lt;address&gt;</c> used to read as a join shorthand. It now binds the
/// host, which is what the switch name says; add <c>--mode client</c> (or use
/// <c>--join</c>) to keep the old client meaning.
/// <para>
/// The <c>V12_MP_MODE</c>, <c>V12_MP_HOST</c>, <c>V12_MP_BIND</c> and
/// <c>V12_MP_PORT</c> environment variables are still read as fallbacks, and
/// the host and bind variables may carry a port (<c>192.168.0.107:7788</c>)
/// like the switches do. An explicit port in the address wins over
/// <c>--port</c>, so <c>--join host:7788</c> means what it says.
/// </para>
/// </para>
/// </summary>
public sealed class MultiplayerLaunchOptions
{
    public const int DefaultPort = 7777;
    public const string DefaultHost = "127.0.0.1";

    /// <summary>Bind every IPv4 interface when a host names no address.</summary>
    public const string AnyBindAddress = "0.0.0.0";

    /// <summary>Normalised mode: <c>host</c>, <c>client</c>, <c>solo</c> or an unknown value.</summary>
    public string Mode { get; init; } = "host";

    /// <summary>Address a client dials. Unused when hosting.</summary>
    public string Host { get; init; } = DefaultHost;

    /// <summary>
    /// Address a host listens on. <c>0.0.0.0</c> is every IPv4 interface (the
    /// transport also opens its IPv6 socket then). Unused when joining.
    /// </summary>
    public string BindAddress { get; init; } = AnyBindAddress;

    public int Port { get; init; } = DefaultPort;

    public bool IsOff => Mode is "off" or "none" or "solo";
    public bool IsHost => Mode == "host";
    public bool IsClient => Mode == "client";

    /// <summary>
    /// Parses the launched game's switches. <paramref name="defaultMode"/> is what
    /// an empty command line means for this gamepak (the multiplayer samples
    /// default to host, the physics playground defaults to off).
    /// </summary>
    /// <param name="environment">
    /// Optional variable lookup, for tests. Pass null to read the process
    /// environment. Keys are the <c>V12_MP_*</c> names.
    /// </param>
    public static MultiplayerLaunchOptions Parse(
        LaunchArguments? args,
        string defaultMode = "host",
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        args ??= LaunchArguments.Empty;
        defaultMode = NormalizeMode(defaultMode);

        string explicitMode = NormalizeMode(args.Get("mode"));

        bool modeChosen = false;
        string mode = defaultMode;
        string? address = null;
        string? bindEndpoint = null;

        bool hasBind =
            TryReadValue(args, "bind", out string bindValue) ||
            TryReadValue(args, "bind-address", out bindValue) ||
            TryReadValue(args, "bindaddress", out bindValue);
        bool hasHostValue = TryReadValue(args, "host", out string hostValue);

        // --join is the one-switch client form. --server is the older spelling and
        // --HostAddress is what the PowerShell run scripts call the same value.
        if (TryReadValue(args, "join", out string join) ||
            TryReadValue(args, "server", out join) ||
            TryReadValue(args, "hostaddress", out join))
        {
            mode = "client";
            modeChosen = true;
            address = join;
        }
        // --bind is the explicit host-bind spelling; on its own it hosts.
        else if (hasBind && explicitMode != "client")
        {
            mode = "host";
            modeChosen = true;
            bindEndpoint = bindValue;
        }
        // "--mode client --host 10.0.0.5" keeps the old join-shorthand meaning.
        else if (hasHostValue && explicitMode == "client")
        {
            mode = "client";
            modeChosen = true;
            address = hostValue;
        }
        // "--host 192.168.0.107" hosts on that one address.
        else if (hasHostValue)
        {
            mode = "host";
            modeChosen = true;
            bindEndpoint = hostValue;
        }
        // "--mode client --bind 10.0.0.5" reads symmetrically as a join target.
        else if (hasBind)
        {
            mode = "client";
            modeChosen = true;
            address = bindValue;
        }
        else if (args.GetBool("host"))
        {
            mode = "host";
            modeChosen = true;
        }
        else if (args.GetBool("solo") || args.GetBool("off"))
        {
            mode = "solo";
            modeChosen = true;
        }

        if (!modeChosen)
        {
            mode = NormalizeMode(
                args.Get("mode")
                ?? ReadEnvironment(environment, "V12_MP_MODE")
                ?? defaultMode);
        }

        if (mode.Length == 0)
            mode = defaultMode;

        string host = DefaultHost;
        string bindAddress = AnyBindAddress;
        int? addressPort = null;

        if (bindEndpoint != null)
        {
            ParseEndpoint(bindEndpoint, out bindAddress, out addressPort);
        }
        else if (address != null)
        {
            ParseEndpoint(address, out host, out addressPort);
        }
        else if (mode == "client")
        {
            ParseEndpoint(
                ReadEnvironment(environment, "V12_MP_HOST") ?? DefaultHost,
                out host,
                out addressPort);
        }
        else if (mode == "host")
        {
            // A stale V12_MP_HOST from an earlier client session must not move
            // the port a host listens on; the bind variable is the host's own.
            string? envBind = ReadEnvironment(environment, "V12_MP_BIND")
                ?? ReadEnvironment(environment, "V12_MP_BIND_ADDRESS");
            if (!string.IsNullOrWhiteSpace(envBind))
                ParseEndpoint(envBind, out bindAddress, out addressPort);
        }

        if (host.Length == 0)
            host = DefaultHost;

        if (bindAddress.Length == 0)
            bindAddress = AnyBindAddress;

        int port = addressPort
            ?? (args.TryGet("port", out string portValue) &&
                int.TryParse(portValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int switchPort)
                    ? switchPort
                    : (ParsePort(ReadEnvironment(environment, "V12_MP_PORT")) ?? DefaultPort));

        return new MultiplayerLaunchOptions
        {
            Mode = mode,
            Host = host,
            BindAddress = bindAddress,
            Port = port,
        };
    }

    /// <summary>
    /// Splits <c>host:port</c> and <c>[ipv6]:port</c>. A bare IPv6 address keeps
    /// its colons and gets no port, so <c>::1</c> is not mistaken for a port split.
    /// </summary>
    public static void ParseEndpoint(string? endpoint, out string host, out int? port)
    {
        host = (endpoint ?? string.Empty).Trim();
        port = null;

        if (host.Length == 0)
            return;

        if (host[0] == '[')
        {
            int close = host.IndexOf(']');
            if (close <= 0)
                return;

            string inside = host[1..close];
            string tail = host[(close + 1)..];
            if (tail.StartsWith(':') && ParsePort(tail[1..]) is int bracketPort)
                port = bracketPort;

            host = inside;
            return;
        }

        int colon = host.LastIndexOf(':');
        // More than one colon is a bare IPv6 address; only [addr]:port carries a
        // port, so leave the address untouched here.
        if (colon < 0 || colon != host.IndexOf(':'))
            return;

        string candidate = host[(colon + 1)..];
        if (candidate.Length == 0)
        {
            host = host[..colon];
            return;
        }

        if (ParsePort(candidate) is int value)
        {
            port = value;
            host = host[..colon];
        }
    }

    private static int? ParsePort(string? value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
           port is > 0 and <= 65535
            ? port
            : null;

    private static string NormalizeMode(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    private static bool TryReadValue(LaunchArguments args, string name, out string value)
    {
        if (!args.TryGet(name, out string raw))
        {
            value = string.Empty;
            return false;
        }

        value = raw.Trim();
        if (value.Length == 0 || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            value = string.Empty;
            return false;
        }

        return true;
    }

    private static string? ReadEnvironment(
        IReadOnlyDictionary<string, string?>? environment,
        string name)
    {
        if (environment != null)
            return environment.TryGetValue(name, out string? value) ? value : null;

        return Environment.GetEnvironmentVariable(name);
    }
}
