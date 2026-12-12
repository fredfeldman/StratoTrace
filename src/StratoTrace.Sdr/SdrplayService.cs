using System.Runtime.InteropServices;

namespace StratoTrace.Sdr;

/// <summary>What Windows reports about SDRplay's API service.</summary>
public enum SdrplayServiceState
{
    /// <summary>The SDRplay API isn't installed (or this isn't Windows).</summary>
    NotInstalled,

    Running,

    Starting,

    /// <summary>Stopped or stopping. It stops for good when it crashes, since it has no restart action.</summary>
    Stopped,

    /// <summary>Paused, or the query failed.</summary>
    Unknown,
}

/// <summary>
/// Checks SDRplay's API service. Every program reaches SDRplay radios through it, so while it is
/// stopped (it can crash, and Windows doesn't restart it) the radios vanish from the device list and
/// can't be opened, with nothing in SoapySDR's errors to say why.
/// </summary>
public static class SdrplayService
{
    public const string ServiceName = "SDRplayAPIService";

    public static bool IsSdrplayDriver(string? driver) =>
        string.Equals(driver, "sdrplay", StringComparison.OrdinalIgnoreCase);

    public static SdrplayServiceState Query() => Query(ServiceName);

    /// <summary>A sentence to show the user, or null when the service is fine or not installed.</summary>
    public static string? Problem(SdrplayServiceState state) => state switch
    {
        SdrplayServiceState.Stopped =>
            "SDRplay's API service (SDRplayAPIService) isn't running, so SDRplay radios can't be found or " +
            "opened; it may have crashed. Restart it in an administrator PowerShell with " +
            "'Restart-Service SDRplayAPIService', then click Refresh. If the radio still doesn't appear, " +
            "restart StratoTrace.",
        SdrplayServiceState.Starting =>
            "SDRplay's API service is still starting. Wait a few seconds, then click Refresh.",
        _ => null,
    };

    /// <summary>The problem to show for this driver right now, or null.</summary>
    public static string? ProblemFor(string? driver) => IsSdrplayDriver(driver) ? Problem(Query()) : null;

    internal static SdrplayServiceState Query(string serviceName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return SdrplayServiceState.NotInstalled;
        }

        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            return SdrplayServiceState.Unknown;
        }

        try
        {
            var service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist
                    ? SdrplayServiceState.NotInstalled
                    : SdrplayServiceState.Unknown;
            }

            try
            {
                if (!QueryServiceStatus(service, out var status))
                {
                    return SdrplayServiceState.Unknown;
                }

                return status.CurrentState switch
                {
                    ServiceRunning => SdrplayServiceState.Running,
                    ServiceStartPending => SdrplayServiceState.Starting,
                    ServiceStopped or ServiceStopPending => SdrplayServiceState.Stopped,
                    _ => SdrplayServiceState.Unknown,
                };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ErrorServiceDoesNotExist = 1060;
    private const uint ServiceStopped = 1;
    private const uint ServiceStartPending = 2;
    private const uint ServiceStopPending = 3;
    private const uint ServiceRunning = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

#pragma warning disable SYSLIB1054 // DllImport keeps this project free of unsafe code.
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
#pragma warning restore SYSLIB1054
}
