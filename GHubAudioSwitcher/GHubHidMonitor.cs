using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GHubAudioSwitcher;

// Monitors the G Pro X headset's HID++ long-message interface for power state events.
// When the headset powers on or off it emits a report: 11 FF 06 00 <payload>
//   payload non-zero -> powered on
//   payload all-zero -> powered off
// Detection latency: <100 ms.
public sealed class GHubHidMonitor
{
    private readonly ILogger<GHubHidMonitor> _logger;
    private readonly AudioSwitchService _audioSwitchService;

    // G Pro X Wireless headset: VID=046D PID=0ABA, interface MI_03 carries HID++ long msgs
    private const string HeadsetFilter = "vid_046d&pid_0aba&mi_03";

    // HID++ 2.0 long report, device=FF, feature-index=06, function-code=00
    private const byte Hidpp2Long  = 0x11;
    private const byte Hidpp2DevFF = 0xFF;
    private const byte FeatureIdx  = 0x06;
    private const byte FunctionCode = 0x00;

    // null = unknown (service just started); true/false = last known state
    private bool? _headsetState;

    public GHubHidMonitor(ILogger<GHubHidMonitor> logger, AudioSwitchService audioSwitchService)
    {
        _logger = logger;
        _audioSwitchService = audioSwitchService;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        // If headset audio is already the default at startup, store a fallback device
        // so we can revert when the headset powers off.
        _audioSwitchService.InitializePreviousDeviceIfHeadsetIsDefault();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndListenAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HID read loop error -- retrying in 5 s");
                await Task.Delay(5_000, ct);
            }
        }
    }

    private async Task ConnectAndListenAsync(CancellationToken ct)
    {
        var paths = HidEnumerator.EnumeratePaths(HeadsetFilter);
        if (paths.Count == 0)
        {
            _logger.LogWarning("No G Pro X headset HID paths found -- retrying in 10 s");
            await Task.Delay(10_000, ct);
            return;
        }

        _logger.LogInformation("G Pro X HID paths found: {Count}", paths.Count);

        var streams = new List<(string name, FileStream fs)>();
        foreach (var path in paths)
        {
            var name = ShortName(path);
            try
            {
                var sfh = Kernel32.CreateFile(path,
                    Kernel32.GENERIC_READ,
                    Kernel32.FILE_SHARE_READ | Kernel32.FILE_SHARE_WRITE,
                    IntPtr.Zero, Kernel32.OPEN_EXISTING,
                    Kernel32.FILE_FLAG_OVERLAPPED, IntPtr.Zero);

                if (sfh.IsInvalid)
                {
                    _logger.LogDebug("Cannot open HID {Name}: Win32 error {Err}",
                        name, Marshal.GetLastWin32Error());
                    sfh.Dispose();
                    continue;
                }

                var fs = new FileStream(sfh, FileAccess.Read, 64, isAsync: true);
                streams.Add((name, fs));
                _logger.LogInformation("Opened HID: {Name}", name);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Cannot open HID {Name}: {Msg}", name, ex.Message);
            }
        }

        if (streams.Count == 0)
        {
            _logger.LogWarning("No headset HID paths opened -- retrying in 10 s");
            await Task.Delay(10_000, ct);
            return;
        }

        try
        {
            var tasks = streams.Select(s => ReadLoopAsync(s.name, s.fs, ct)).ToArray();
            await Task.WhenAll(tasks);
        }
        finally
        {
            foreach (var (_, fs) in streams)
                fs.Dispose();
        }
    }

    private async Task ReadLoopAsync(string name, FileStream fs, CancellationToken ct)
    {
        var buf = new byte[64];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try
            {
                n = await fs.ReadAsync(buf, 0, buf.Length, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Read error on {Name}", name);
                break;
            }

            if (n <= 0) continue;

            _logger.LogDebug("[{Name}] {Bytes}", name,
                string.Join(" ", buf.Take(n).Select(b => b.ToString("X2"))));

            await ProcessReportAsync(buf, n);
        }
    }

    private async Task ProcessReportAsync(byte[] buf, int len)
    {
        // Only care about: 11 FF 06 00 <payload>
        // payload non-zero = headset on; payload all-zero = headset off
        if (len < 5
            || buf[0] != Hidpp2Long
            || buf[1] != Hidpp2DevFF
            || buf[2] != FeatureIdx
            || buf[3] != FunctionCode)
            return;

        bool isConnected = buf[4] != 0x00;

        // Only act on genuine state transitions; ignore the burst of repeated ON reports
        if (isConnected)
        {
            if (_headsetState == true) return;
            _headsetState = true;
            _logger.LogInformation("Headset powered on -- switching audio");
            await _audioSwitchService.OnHeadsetConnectedAsync();
        }
        else
        {
            if (_headsetState == false) return; // already off (including startup)
            _headsetState = false;
            _logger.LogInformation("Headset powered off -- reverting audio");
            await _audioSwitchService.OnHeadsetDisconnectedAsync();
        }
    }

    private static string ShortName(string path) =>
        path.Split('#') is { Length: > 1 } p ? p[1] : path;
}

internal static class Kernel32
{
    public const uint GENERIC_READ         = 0x80000000;
    public const uint FILE_SHARE_READ      = 0x00000001;
    public const uint FILE_SHARE_WRITE     = 0x00000002;
    public const uint OPEN_EXISTING        = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);
}

internal static class HidEnumerator
{
    private static readonly Guid HidClassGuid = new("4d1e55b2-f16f-11cf-88cb-001111000030");
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid interfaceClassGuid;
        public uint flags;
        public IntPtr reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid,
        uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData,
        IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize,
        out uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;

    public static List<string> EnumeratePaths(string filter)
    {
        var result = new List<string>();
        var guid = HidClassGuid;

        var devInfo = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == InvalidHandle) return result;

        try
        {
            uint memberIdx = 0;
            var ifaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, memberIdx++, ref ifaceData))
            {
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData,
                    IntPtr.Zero, 0, out uint required, IntPtr.Zero);
                if (required == 0) continue;

                var detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA: 8 on 64-bit, 6 on 32-bit
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);

                    if (SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData,
                        detail, required, out _, IntPtr.Zero))
                    {
                        var path = Marshal.PtrToStringAuto(detail + 4) ?? string.Empty;
                        if (path.Contains(filter, StringComparison.OrdinalIgnoreCase))
                            result.Add(path);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return result;
    }
}
