using System.Runtime.InteropServices;

namespace Attendance.WindowsAgent;

public record SessionUser(int SessionId, string Domain, string Username)
{
    /// <summary>DOMAIN\user, the form the server normalises.</summary>
    public string QualifiedName => string.IsNullOrEmpty(Domain) ? Username : $"{Domain}\\{Username}";
}

/// <summary>
/// Resolves which AD user owns a given terminal-services session.
///
/// This exists because WindowsIdentity.GetCurrent() is useless here: the agent
/// runs as LocalSystem, so it would report "SYSTEM" for every event regardless
/// of who actually logged on. The session id arrives with the service control
/// notification, and WTSQuerySessionInformation maps it to the real account.
/// </summary>
public static class WtsSessionResolver
{
    private static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;

    private enum WtsInfoClass
    {
        WTSUserName = 5,
        WTSDomainName = 7,
        WTSConnectState = 8
    }

    private enum WtsConnectState
    {
        Active = 0,
        Connected = 1,
        ConnectQuery = 2,
        Shadow = 3,
        Disconnected = 4,
        Idle = 5,
        Listen = 6,
        Reset = 7,
        Down = 8,
        Init = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        [MarshalAs(UnmanagedType.LPWStr)] public string pWinStationName;
        public WtsConnectState State;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, int sessionId, WtsInfoClass wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    /// <summary>Returns null when the session has no user (the logon screen, or a session already gone).</summary>
    public static SessionUser? Resolve(int sessionId)
    {
        var username = Query(sessionId, WtsInfoClass.WTSUserName);

        // Empty username means nobody is signed in on that session — the console
        // sitting at the logon screen reports session 1 with no user.
        if (string.IsNullOrWhiteSpace(username))
            return null;

        var domain = Query(sessionId, WtsInfoClass.WTSDomainName) ?? string.Empty;
        return new SessionUser(sessionId, domain, username);
    }

    /// <summary>
    /// Sessions with a signed-in user right now. Used at service start to catch
    /// people who were already logged on before the agent existed.
    /// </summary>
    public static IReadOnlyList<SessionUser> EnumerateActiveSessions()
    {
        var results = new List<SessionUser>();

        if (!WTSEnumerateSessions(WTS_CURRENT_SERVER_HANDLE, 0, 1, out var buffer, out var count))
            return results;

        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            var current = buffer;

            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(current);
                current += size;

                // Disconnected RDP sessions still hold a logged-on user, but the
                // user is not present; only Active counts as attendance.
                if (info.State != WtsConnectState.Active)
                    continue;

                var user = Resolve(info.SessionId);
                if (user is not null)
                    results.Add(user);
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }

        return results;
    }

    private static string? Query(int sessionId, WtsInfoClass infoClass)
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(WTS_CURRENT_SERVER_HANDLE, sessionId, infoClass, out buffer, out _))
                return null;

            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }
}
