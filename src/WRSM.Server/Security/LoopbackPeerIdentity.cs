using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace WRSM.Server.Security;

/// <summary>
/// Outcome of mapping a loopback TCP peer to the Windows account that owns the connecting process.
/// <see cref="Failure"/> explains why a peer could not be identified; callers must treat that as "unknown".
/// </summary>
public sealed record LoopbackPeerLookup(bool Identified, int ProcessId, string? Sid, string? Failure)
{
    public static LoopbackPeerLookup Found(int processId, string sid)
    {
        return new LoopbackPeerLookup(true, processId, sid, null);
    }

    public static LoopbackPeerLookup NotIdentified(string failure)
    {
        return new LoopbackPeerLookup(false, 0, null, failure);
    }
}

/// <summary>
/// Identifies which Windows account a loopback connection belongs to. Loopback is shared by every Windows
/// session on the host, so the TCP bind alone does not tell WRSM who is talking to it.
/// </summary>
public interface ILoopbackPeerIdentityResolver
{
    /// <summary>SID of the Windows account running this WRSM process; empty when it cannot be determined.</summary>
    string AccountSid { get; }

    /// <summary>
    /// Finds the process that owns the client side of a connection that WRSM accepted. <paramref name="peer"/> is
    /// the client's endpoint and <paramref name="server"/> is WRSM's endpoint, both as seen by the accepting socket.
    /// </summary>
    LoopbackPeerLookup Resolve(IPEndPoint peer, IPEndPoint server);
}

/// <summary>
/// Maps a loopback peer to its owning process with GetExtendedTcpTable and reads that process's token user SID.
/// Every failure is reported as "not identified" so the caller can fail closed.
/// </summary>
public sealed class WindowsLoopbackPeerIdentityResolver : ILoopbackPeerIdentityResolver
{
    private const uint AfInet = 2;
    private const uint AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint NoError = 0;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int MibTcpStateTimeWait = 11;
    private const int MaxTableReadAttempts = 8;
    private const int Ipv4RowSize = 24;
    private const int Ipv6RowSize = 56;

    public WindowsLoopbackPeerIdentityResolver()
    {
        AccountSid = ReadCurrentAccountSid();
    }

    public string AccountSid { get; }

    public LoopbackPeerLookup Resolve(IPEndPoint peer, IPEndPoint server)
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(server);

        if (!OperatingSystem.IsWindows())
        {
            return LoopbackPeerLookup.NotIdentified("Local peer identification requires Windows.");
        }

        var peerAddress = Normalize(peer.Address);
        var serverAddress = Normalize(server.Address);
        if (peerAddress.AddressFamily != serverAddress.AddressFamily ||
            peerAddress.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            return LoopbackPeerLookup.NotIdentified("The connection is not an IP connection.");
        }

        var processIds = new HashSet<int>();
        try
        {
            foreach (var row in ReadTcpTable(peerAddress.AddressFamily))
            {
                if (row.State == MibTcpStateTimeWait || row.ProcessId == 0)
                {
                    continue;
                }

                // The accepted socket's remote endpoint is the client socket's local endpoint, and the client
                // socket's remote endpoint is the endpoint WRSM accepted on. Matching both sides excludes WRSM's
                // own row for the same connection.
                if (row.LocalPort == peer.Port &&
                    row.RemotePort == server.Port &&
                    SameAddress(row.LocalAddress, peerAddress) &&
                    SameAddress(row.RemoteAddress, serverAddress))
                {
                    processIds.Add(row.ProcessId);
                }
            }
        }
        catch (Win32Exception ex)
        {
            return LoopbackPeerLookup.NotIdentified($"The TCP connection table could not be read: {ex.Message}");
        }

        if (processIds.Count == 0)
        {
            return LoopbackPeerLookup.NotIdentified("No process owns the client side of the connection.");
        }

        if (processIds.Count > 1)
        {
            return LoopbackPeerLookup.NotIdentified("More than one process claims the client side of the connection.");
        }

        var processId = processIds.First();
        return TryReadProcessSid(processId, out var sid, out var failure)
            ? LoopbackPeerLookup.Found(processId, sid)
            : LoopbackPeerLookup.NotIdentified(failure);
    }

    private static string ReadCurrentAccountSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "";
        }

        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value
               ?? throw new InvalidOperationException("The Windows account running WRSM has no user SID.");
    }

    private static IPAddress Normalize(IPAddress address)
    {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    // IPAddress.Equals also compares the IPv6 scope id, which the TCP table reports differently.
    private static bool SameAddress(IPAddress left, IPAddress right)
    {
        return left.AddressFamily == right.AddressFamily &&
               left.GetAddressBytes().AsSpan().SequenceEqual(right.GetAddressBytes());
    }

    private static bool TryReadProcessSid(int processId, out string sid, out string failure)
    {
        sid = "";
        failure = "";
        if (!OperatingSystem.IsWindows())
        {
            failure = "Local peer identification requires Windows.";
            return false;
        }

        // PROCESS_QUERY_LIMITED_INFORMATION is enough to open the token and is granted even for most protected
        // processes of the same account; a process that still refuses is reported as unidentified.
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            failure = $"Process {processId} could not be opened (error {Marshal.GetLastWin32Error()}).";
            return false;
        }

        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            failure = $"The token of process {processId} could not be opened (error {Marshal.GetLastWin32Error()}).";
            return false;
        }

        using (token)
        {
            GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var required);
            if (required == 0)
            {
                failure = $"The token user of process {processId} could not be sized (error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            var buffer = Marshal.AllocHGlobal((int)required);
            try
            {
                if (!GetTokenInformation(token, TokenUserClass, buffer, required, out _))
                {
                    failure = $"The token user of process {processId} could not be read (error {Marshal.GetLastWin32Error()}).";
                    return false;
                }

                // TOKEN_USER starts with SID_AND_ATTRIBUTES, whose first field is the SID pointer.
                sid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static List<TcpRow> ReadTcpTable(AddressFamily family)
    {
        var ipv4 = family == AddressFamily.InterNetwork;
        var buffer = IntPtr.Zero;
        try
        {
            uint size = 0;
            for (var attempt = 0; attempt < MaxTableReadAttempts; attempt++)
            {
                var status = GetExtendedTcpTable(
                    buffer,
                    ref size,
                    false,
                    ipv4 ? AfInet : AfInet6,
                    TcpTableOwnerPidConnections,
                    0);
                if (status == NoError)
                {
                    return ParseTable(buffer, ipv4);
                }

                if (status != ErrorInsufficientBuffer)
                {
                    throw new Win32Exception((int)status);
                }

                // The table can grow between the sizing call and the read, so leave headroom for new rows.
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                }

                size += (uint)(64 * (ipv4 ? Ipv4RowSize : Ipv6RowSize));
                buffer = Marshal.AllocHGlobal((int)size);
            }

            throw new Win32Exception((int)ErrorInsufficientBuffer);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static List<TcpRow> ParseTable(IntPtr table, bool ipv4)
    {
        var count = Marshal.ReadInt32(table);
        var rows = new List<TcpRow>(count);
        var rowSize = ipv4 ? Ipv4RowSize : Ipv6RowSize;
        for (var i = 0; i < count; i++)
        {
            var row = IntPtr.Add(table, sizeof(int) + i * rowSize);
            rows.Add(ipv4 ? ParseIpv4Row(row) : ParseIpv6Row(row));
        }

        return rows;
    }

    // MIB_TCPROW_OWNER_PID: state, local addr, local port, remote addr, remote port, owning pid (all DWORD).
    private static TcpRow ParseIpv4Row(IntPtr row)
    {
        return new TcpRow(
            Marshal.ReadInt32(row, 0),
            ReadAddress(row, 4, 4),
            ReadPort(Marshal.ReadInt32(row, 8)),
            ReadAddress(row, 12, 4),
            ReadPort(Marshal.ReadInt32(row, 16)),
            Marshal.ReadInt32(row, 20));
    }

    // MIB_TCP6ROW_OWNER_PID: local addr[16], local scope, local port, remote addr[16], remote scope, remote port,
    // state, owning pid.
    private static TcpRow ParseIpv6Row(IntPtr row)
    {
        return new TcpRow(
            Marshal.ReadInt32(row, 48),
            ReadAddress(row, 0, 16),
            ReadPort(Marshal.ReadInt32(row, 20)),
            ReadAddress(row, 24, 16),
            ReadPort(Marshal.ReadInt32(row, 44)),
            Marshal.ReadInt32(row, 52));
    }

    private static IPAddress ReadAddress(IntPtr row, int offset, int length)
    {
        var bytes = new byte[length];
        Marshal.Copy(IntPtr.Add(row, offset), bytes, 0, length);
        return new IPAddress(bytes);
    }

    // Ports are stored in network byte order in the low 16 bits of a DWORD.
    private static int ReadPort(int value)
    {
        var raw = (ushort)(value & 0xFFFF);
        return (ushort)((raw >> 8) | (raw << 8));
    }

    private readonly record struct TcpRow(
        int State,
        IPAddress LocalAddress,
        int LocalPort,
        IPAddress RemoteAddress,
        int RemotePort,
        int ProcessId);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref uint size,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        uint addressFamily,
        int tableClass,
        uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        SafeProcessHandle processHandle,
        uint desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);
}
