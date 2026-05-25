# HidProbe.ps1 - reads raw HID reports from Logitech receiver & headset paths
# Usage: .\HidProbe.ps1 [-Seconds 90]
param([int]$Seconds = 90)

$ErrorActionPreference = 'Stop'

# P/Invoke CreateFile so we can open HID device paths (FileStream rejects them directly)
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class HidNative {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern SafeFileHandle CreateFile(
        string fileName, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr templateFile);
    public const uint GENERIC_READ        = 0x80000000;
    public const uint FILE_SHARE_READ     = 0x00000001;
    public const uint FILE_SHARE_WRITE    = 0x00000002;
    public const uint OPEN_EXISTING       = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
}
'@

$testPaths = @(
    @{ Name = "rcv-col01"; Path = "\\?\hid#vid_046d&pid_c52b&mi_02&col01#c&38aa98c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}" },
    @{ Name = "rcv-col02"; Path = "\\?\hid#vid_046d&pid_c52b&mi_02&col02#c&38aa98c&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}" },
    @{ Name = "rcv-col03"; Path = "\\?\hid#vid_046d&pid_c52b&mi_02&col03#c&38aa98c&0&0002#{4d1e55b2-f16f-11cf-88cb-001111000030}" },
    @{ Name = "hset-col01"; Path = "\\?\hid#vid_046d&pid_0aba&mi_03&col01#b&10ad0cb7&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}" },
    @{ Name = "hset-col02"; Path = "\\?\hid#vid_046d&pid_0aba&mi_03&col02#b&10ad0cb7&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}" },
    @{ Name = "hset-col03"; Path = "\\?\hid#vid_046d&pid_0aba&mi_03&col03#b&10ad0cb7&0&0002#{4d1e55b2-f16f-11cf-88cb-001111000030}" }
)

$queue = [System.Collections.Concurrent.ConcurrentQueue[string]]::new()
$stop  = [System.Threading.ManualResetEventSlim]::new($false)
$runspaces = [System.Collections.Generic.List[hashtable]]::new()

# Runspaces share the AppDomain, so HidNative defined above is visible inside them.
$readScript = {
    param([string]$DevName, [string]$DevPath, $Q, $Stop)
    try {
        $sfh = [HidNative]::CreateFile(
            $DevPath,
            [HidNative]::GENERIC_READ,
            ([HidNative]::FILE_SHARE_READ -bor [HidNative]::FILE_SHARE_WRITE),
            [IntPtr]::Zero,
            [HidNative]::OPEN_EXISTING,
            [HidNative]::FILE_FLAG_OVERLAPPED,
            [IntPtr]::Zero)

        if ($sfh.IsInvalid) {
            $err = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
            $Q.Enqueue("FAIL $DevName : CreateFile error $err")
            return
        }

        $fs = [System.IO.FileStream]::new($sfh, [System.IO.FileAccess]::Read, 64, $true)
        $Q.Enqueue("OPENED $DevName")
        $buf = [byte[]]::new(64)
        while (-not $Stop.IsSet) {
            $task = $fs.ReadAsync($buf, 0, $buf.Length)
            while (-not $task.Wait(50) -and -not $Stop.IsSet) {}
            if ($Stop.IsSet) { break }
            $n = $task.GetAwaiter().GetResult()
            if ($n -gt 0) {
                $hex = ($buf[0..($n - 1)] | ForEach-Object { $_.ToString('X2') }) -join ' '
                $ts = [DateTime]::Now.ToString('HH:mm:ss.fff')
                $Q.Enqueue("$ts [$DevName] $hex")
            }
        }
        $fs.Dispose()
    } catch {
        $Q.Enqueue("FAIL $DevName : $_")
    }
}

foreach ($entry in $testPaths) {
    $rs = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace()
    $rs.Open()
    $ps = [System.Management.Automation.PowerShell]::Create()
    $ps.Runspace = $rs
    $null = $ps.AddScript($readScript).AddArgument($entry.Name).AddArgument($entry.Path).AddArgument($queue).AddArgument($stop)
    $handle = $ps.BeginInvoke()
    $runspaces.Add(@{ PS = $ps; Handle = $handle; RS = $rs })
}

Write-Host ""
Write-Host "=== TOGGLE HEADSET OFF then ON (watching $Seconds seconds) ==="
Write-Host "Format: HH:mm:ss.fff [source] byte0 byte1 byte2 ..."
Write-Host "Press Ctrl+C to stop early."
Write-Host ""

$deadline = [DateTime]::Now.AddSeconds($Seconds)
try {
    while ([DateTime]::Now -lt $deadline -and -not $stop.IsSet) {
        $msg = $null
        while ($queue.TryDequeue([ref]$msg)) { Write-Host $msg }
        [System.Threading.Thread]::Sleep(50)
    }
} finally {
    $stop.Set()
    [System.Threading.Thread]::Sleep(300)
    foreach ($r in $runspaces) {
        try { $r.PS.EndInvoke($r.Handle) } catch {}
        $r.PS.Dispose()
        $r.RS.Dispose()
    }
    $msg = $null
    while ($queue.TryDequeue([ref]$msg)) { Write-Host $msg }
    Write-Host ""
    Write-Host "Done."
}
