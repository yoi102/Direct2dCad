using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Direct2dCad.Mcp;

/// <summary>Whether a loopback client may use the listener, and why.</summary>
internal readonly record struct CadMcpPeerCheck(bool Allowed, string Reason, int? ProcessId = null, bool RequiresAccessToken = false)
{
    /// <summary>
    /// Allows a client only when its process user is known and equals the user of this process. A lookup that
    /// failed, or a process whose token could not be read (access denied), is refused rather than trusted.
    /// </summary>
    public static CadMcpPeerCheck Decide(int? processId, ReadOnlySpan<byte> peerUser, ReadOnlySpan<byte> currentUser, string? failure)
    {
        if (failure is not null)
            return new(false, failure, processId);
        if (peerUser.IsEmpty || currentUser.IsEmpty)
            return new(false, "the Windows user of the client process is unknown", processId);
        return peerUser.SequenceEqual(currentUser)
            ? new(true, "the client runs as the same Windows user", processId)
            : new(false, "the client runs as a different Windows user", processId);
    }

    /// <summary>
    /// For a client whose user could not be read due to access denied: a process of this user that runs elevated
    /// has a token a non-elevated process may not open, yet it shares this interactive session. Because another
    /// user started in the same session (for example via runas) also causes access denied, same-session fallback
    /// requires a configured MCP access token and refuses other sessions or session 0.
    /// </summary>
    public static CadMcpPeerCheck DecideUnreadable(int processId, string failure, uint? peerSession, uint? currentSession) =>
        peerSession is { } peer && currentSession is { } current && peer == current && peer != 0
            ? new(true, $"the client runs in this Windows session; its user could not be read ({failure})", processId, RequiresAccessToken: true)
            : new(false, failure, processId);
}

/// <summary>
/// Finds the Windows user behind a loopback TCP client. Loopback is shared by every session on the machine,
/// so on a Remote Desktop host another signed-in user could otherwise drive this user's workspace. The client
/// endpoint is looked up in the TCP tables (IPv4 and IPv6) to find its owning process, and that process's token
/// user is compared with this process's user.
/// </summary>
internal static partial class CadMcpLoopbackPeer
{
    private const uint AfInet = 2;
    private const uint AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUser = 1;
    private const int Ipv4RowSize = 24;
    private const int Ipv6RowSize = 56;

    private static readonly Lazy<byte[]?> CurrentUser = new(() =>
        OperatingSystem.IsWindows() ? TryGetProcessUser(Environment.ProcessId, out _) : null);

    /// <summary>Checks the client of a connection accepted with these endpoints (remote = client, local = listener).</summary>
    public static CadMcpPeerCheck Verify(EndPoint? remote, EndPoint? local)
    {
        if (remote is not IPEndPoint client || local is not IPEndPoint server)
            return CadMcpPeerCheck.Decide(null, [], [], "the connection has no TCP endpoints");
        client = Unmap(client);
        server = Unmap(server);
        if (!IPAddress.IsLoopback(client.Address))
            return CadMcpPeerCheck.Decide(null, [], [], "the client is not on loopback");
        if (!OperatingSystem.IsWindows())
            return CadMcpPeerCheck.Decide(null, [], [], "the client user can only be verified on Windows");
        try
        {
            if (FindOwningProcess(client, server) is not { } processId)
                return CadMcpPeerCheck.Decide(null, [], [], "no process owns the client endpoint");
            var peer = TryGetProcessUser(processId, out var failure, out var accessDenied);
            if (peer is null && accessDenied && CurrentUser.Value is not null)
                return CadMcpPeerCheck.DecideUnreadable(processId, failure ?? "the client user is unknown",
                    SessionOf(processId), SessionOf(Environment.ProcessId));
            return CadMcpPeerCheck.Decide(processId, peer, CurrentUser.Value, failure ??
                (CurrentUser.Value is null ? "the Windows user of this process could not be read" : null));
        }
        catch (Exception exception)
        {
            // Whatever went wrong, an unverified client is refused.
            return CadMcpPeerCheck.Decide(null, [], [], $"the client could not be verified: {exception.Message}");
        }
    }

    private static IPEndPoint Unmap(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6 ? new(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;

    /// <summary>The process whose connection runs from <paramref name="client"/> to <paramref name="server"/>.</summary>
    [SupportedOSPlatform("windows")]
    internal static int? FindOwningProcess(IPEndPoint client, IPEndPoint server)
    {
        var ipv6 = client.AddressFamily == AddressFamily.InterNetworkV6;
        if (ipv6 != (server.AddressFamily == AddressFamily.InterNetworkV6))
            return null;
        var table = ReadTable(ipv6 ? AfInet6 : AfInet);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        var rowSize = ipv6 ? Ipv6RowSize : Ipv4RowSize;
        Span<byte> clientAddress = stackalloc byte[16];
        Span<byte> serverAddress = stackalloc byte[16];
        var addressLength = ipv6 ? 16 : 4;
        if (!client.Address.TryWriteBytes(clientAddress, out _) || !server.Address.TryWriteBytes(serverAddress, out _))
            return null;
        // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, pid.
        // MIB_TCP6ROW_OWNER_PID: local address[16], scope, local port, remote address[16], scope, remote port, state, pid.
        var (localAddress, localPort, remoteAddress, remotePort, pid) = ipv6 ? (0, 20, 24, 44, 52) : (4, 8, 12, 16, 20);
        for (var index = 0L; index < count && 4 + (index + 1) * rowSize <= table.Length; index++)
        {
            var row = table.AsSpan(4 + (int)index * rowSize, rowSize);
            // The client's own row has the client endpoint as its local end and the listener as its remote end.
            if (Port(row[localPort..]) == client.Port && Port(row[remotePort..]) == server.Port &&
                row.Slice(localAddress, addressLength).SequenceEqual(clientAddress[..addressLength]) &&
                row.Slice(remoteAddress, addressLength).SequenceEqual(serverAddress[..addressLength]))
                return checked((int)BinaryPrimitives.ReadUInt32LittleEndian(row[pid..]));
        }
        return null;
    }

    // Ports are stored in network byte order in the low 16 bits of the DWORD.
    private static int Port(ReadOnlySpan<byte> value) => value[0] << 8 | value[1];

    [SupportedOSPlatform("windows")]
    private static unsafe byte[] ReadTable(uint addressFamily)
    {
        uint size = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var table = new byte[Math.Max(size, 4u)];
            uint result;
            fixed (byte* pointer = table)
                result = GetExtendedTcpTable(pointer, ref size, false, addressFamily, TcpTableOwnerPidAll, 0);
            if (result == 0)
                return table;
            if (result != ErrorInsufficientBuffer)
                throw new Win32Exception((int)result);
            // Connections opened between the calls can grow the table; leave some room.
            size += 16 * Ipv6RowSize;
        }
        throw new Win32Exception((int)ErrorInsufficientBuffer);
    }

    /// <summary>The binary SID of the user a process runs as, or null with the reason.</summary>
    [SupportedOSPlatform("windows")]
    internal static byte[]? TryGetProcessUser(int processId, out string? failure) =>
        TryGetProcessUser(processId, out failure, out _);

    [SupportedOSPlatform("windows")]
    private static unsafe byte[]? TryGetProcessUser(int processId, out string? failure, out bool accessDenied)
    {
        accessDenied = false;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            accessDenied = error == ErrorAccessDenied;
            failure = $"process {processId} could not be opened (error {error})";
            return null;
        }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token))
            {
                var error = Marshal.GetLastPInvokeError();
                accessDenied = error == ErrorAccessDenied;
                failure = $"the token of process {processId} could not be opened (error {error})";
                return null;
            }
            try
            {
                GetTokenInformation(token, TokenUser, null, 0, out var length);
                if (length == 0)
                {
                    failure = $"the user of process {processId} could not be read (error {Marshal.GetLastPInvokeError()})";
                    return null;
                }
                var buffer = new byte[length];
                fixed (byte* information = buffer)
                {
                    if (!GetTokenInformation(token, TokenUser, information, length, out _))
                    {
                        failure = $"the user of process {processId} could not be read (error {Marshal.GetLastPInvokeError()})";
                        return null;
                    }
                    // TOKEN_USER starts with SID_AND_ATTRIBUTES, whose first field points at the SID.
                    var sid = *(nint*)information;
                    if (sid == 0 || !IsValidSid(sid))
                    {
                        failure = $"process {processId} has no valid user SID";
                        return null;
                    }
                    failure = null;
                    return new ReadOnlySpan<byte>((void*)sid, (int)GetLengthSid(sid)).ToArray();
                }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [SupportedOSPlatform("windows")]
    private static uint? SessionOf(int processId) =>
        ProcessIdToSessionId((uint)processId, out var session) ? session : null;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial uint GetExtendedTcpTable(void* table, ref uint size,
        [MarshalAs(UnmanagedType.Bool)] bool order, uint addressFamily, int tableClass, uint reserved);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(nint token, int informationClass, void* information, uint length, out uint returnLength);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsValidSid(nint sid);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetLengthSid(nint sid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
