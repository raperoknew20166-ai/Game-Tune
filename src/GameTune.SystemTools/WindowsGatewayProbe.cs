using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GameTune.SystemTools;

internal sealed partial class WindowsGatewayProbe : IGatewayProbe
{
    private const uint InsufficientBuffer = 122;
    private const int MaxRouteTableBytes = 1024 * 1024;
    private const uint InterfaceStateWithoutStatistics = 2;
    private const byte HardwareInterface = 1;

    public GatewayTarget? FindTarget(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var routes = ReadRoutes(token);
        if (routes is null || Ipv4RouteSelection.SelectDefault(routes) is not { } selected)
            return null;

        token.ThrowIfCancellationRequested();
        if (GetBestRoute(selected.Address, 0, out var routeToGateway) != 0
            || !Ipv4RouteSelection.IsDirectUnicast(selected, routeToGateway))
            return null;

        token.ThrowIfCancellationRequested();
        var adapter = new InterfaceRow { Index = selected.InterfaceIndex };
        if (GetIfEntry2Ex(InterfaceStateWithoutStatistics, ref adapter) != 0
            || adapter.Luid == 0 || adapter.TunnelType != 0 || adapter.OperStatus != OperationalStatus.Up
            || (adapter.Flags & HardwareInterface) == 0
            || adapter.Type is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
            return null;

        return new GatewayTarget(selected.Address, selected.InterfaceIndex, adapter.Luid);
    }

    public async Task<GatewayEcho> PingAsync(GatewayTarget target, TimeSpan timeout, CancellationToken token)
    {
        var addressBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(addressBytes, target.Address);
        var address = new IPAddress(addressBytes);

        using var ping = new Ping();
        // Numeric IPv4 only, zero-filled payload, and no IP forwarding past the local link.
        // https://learn.microsoft.com/dotnet/api/system.net.networkinformation.pingoptions.ttl
        var reply = await ping.SendPingAsync(address, timeout, new byte[32],
            new PingOptions(ttl: 1, dontFragment: true), token).ConfigureAwait(false);
        if (reply.Status == IPStatus.Success && !address.Equals(reply.Address))
            return new(IPStatus.Unknown);

        return new(reply.Status, reply.RoundtripTime);
    }

    internal static unsafe Ipv4Route[]? ReadRoutes(CancellationToken token)
    {
        uint size = 4096;
        for (var attempt = 0; attempt < 3 && size is >= sizeof(uint) and <= MaxRouteTableBytes; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var bytes = new byte[size];
            uint status;
            fixed (byte* buffer = bytes)
                status = GetIpForwardTable(buffer, ref size, 0);

            if (status == 0)
                return size <= bytes.Length ? ParseRouteTable(bytes.AsSpan(0, (int)size)) : null;
            if (status != InsufficientBuffer || size <= bytes.Length)
                return null;
        }

        return null;
    }

    internal static Ipv4Route[]? ParseRouteTable(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < sizeof(uint))
            return null;

        // Both the count and every MIB_IPFORWARDROW field are 32-bit values.
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var rows = MemoryMarshal.Cast<byte, Ipv4Route>(bytes[sizeof(uint)..]);
        return count <= rows.Length ? rows[..(int)count].ToArray() : null;
    }

    // https://learn.microsoft.com/windows/win32/api/iphlpapi/nf-iphlpapi-getipforwardtable
    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetIpForwardTable(byte* table, ref uint size, int order);

    // https://learn.microsoft.com/windows/win32/api/iphlpapi/nf-iphlpapi-getbestroute
    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestRoute(uint destination, uint source, out Ipv4Route route);

    // https://learn.microsoft.com/windows/win32/api/netioapi/nf-netioapi-getifentry2ex
    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIfEntry2Ex(uint level, ref InterfaceRow row);

    // MIB_IF_ROW2 layout; names, hardware addresses, and counters are not used.
    // https://learn.microsoft.com/windows/win32/api/netioapi/ns-netioapi-mib_if_row2
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct InterfaceRow
    {
        public ulong Luid;
        public uint Index;
        private Guid interfaceGuid;
        private fixed ushort alias[257];
        private fixed ushort description[257];
        private uint physicalAddressLength;
        private fixed byte physicalAddress[32];
        private fixed byte permanentPhysicalAddress[32];
        private uint mtu;
        public NetworkInterfaceType Type;
        public uint TunnelType;
        private uint mediaType;
        private uint physicalMediumType;
        private uint accessType;
        private uint directionType;
        public byte Flags;
        public OperationalStatus OperStatus;
        private uint adminStatus;
        private uint mediaConnectState;
        private Guid networkGuid;
        private uint connectionType;
        private fixed ulong speedsAndCounters[20];
    }
}

internal static class Ipv4RouteSelection
{
    internal static Ipv4NextHop? SelectDefault(ReadOnlySpan<Ipv4Route> routes)
    {
        Ipv4Route? best = null;
        var tied = false;
        foreach (var route in routes)
        {
            if (route.Destination != 0 || route.Mask != 0 || route.Type == Ipv4Route.Invalid)
                continue;
            if (route.Metric == uint.MaxValue)
                return null; // An unknown effective metric cannot be compared safely.

            if (best is not { } current || route.Metric < current.Metric)
            {
                best = route;
                tied = false;
            }
            else if (route.Metric == current.Metric && (route.NextHop != current.NextHop
                || route.InterfaceIndex != current.InterfaceIndex || route.Type != current.Type))
            {
                tied = true;
            }
        }

        if (tied || best is not { Type: Ipv4Route.Indirect, InterfaceIndex: > 0 } selected)
            return null;

        var firstOctet = (byte)(selected.NextHop & 0xff);
        return firstOctet is 0 or 127 or >= 224 ? null : new(selected.NextHop, selected.InterfaceIndex);
    }

    internal static bool IsDirectUnicast(Ipv4NextHop target, Ipv4Route route)
    {
        if (route.InterfaceIndex != target.InterfaceIndex || route.Type != Ipv4Route.Direct
            || route.NextHop != 0 || route.Mask is 0 or uint.MaxValue
            || (target.Address & route.Mask) != route.Destination)
            return false;

        var hostMask = ~route.Mask;
        var host = target.Address & hostMask;
        // /31 is a point-to-point subnet; on wider subnets reject network and directed broadcast.
        return BitOperations.PopCount(hostMask) == 1 || (host != 0 && host != hostMask);
    }
}

internal readonly record struct Ipv4NextHop(uint Address, uint InterfaceIndex);

// https://learn.microsoft.com/windows/win32/api/ipmib/ns-ipmib-mib_ipforwardrow
[StructLayout(LayoutKind.Sequential)]
internal struct Ipv4Route
{
    internal const uint Invalid = 2;
    internal const uint Direct = 3;
    internal const uint Indirect = 4;

    public uint Destination;
    public uint Mask;
    private uint policy;
    public uint NextHop;
    public uint InterfaceIndex;
    public uint Type;
    private uint protocol;
    private uint age;
    private uint nextHopAs;
    public uint Metric;
    private uint metric2;
    private uint metric3;
    private uint metric4;
    private uint metric5;
}
