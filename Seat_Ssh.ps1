param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][ValidateRange(1,65535)][int]$RemotePort,
    [ValidateSet('Script','Curl','Managed')][string]$HealthCheck = 'Script'
)
$ErrorActionPreference = 'Stop'
$process = $null
$job = [IntPtr]::Zero
$mutex = $null
$ownsMutex = $false
$exitCode = 70
function Format-Arguments([string[]]$Values) {
    ($Values | ForEach-Object {
        if ($_ -match '[\r\n]') { throw 'Unexpected quote or newline in SSH argument.' }
        $escaped = $_ -replace '(\\*)"', '$1$1\"'
        '"' + ($escaped -replace '(\\+)$', '$1$1') + '"'
    }) -join ' '
}
try {
    $ssh = (Get-Command ssh.exe -CommandType Application | Select-Object -First 1).Source
    $settings = @(& $ssh -G $Server 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the SSH configuration for this server.' }
    $identity = (($settings | Where-Object { $_ -match '^(hostname|user|port) ' }) -join '|') + "|$RemotePort"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $id = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identity)))).Replace('-','') }
    finally { $sha.Dispose() }
    $mutex = New-Object Threading.Mutex($false, "Local\ClusterLab-Seat-$id")
    try { $ownsMutex = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
    if (!$ownsMutex) {
        Write-Host '[FAIL] This seat tunnel is already running on this laptop.'
        exit 73
    }
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class SeatTunnelJob {
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters {
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint size);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);
    public static IntPtr Create() {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        ExtendedLimits limits = new ExtendedLimits();
        limits.Basic.Flags = 0x2000;
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf(limits))) {
            int error = Marshal.GetLastWin32Error();
            CloseHandle(job);
            throw new Win32Exception(error);
        }
        return job;
    }
    public static void Attach(IntPtr job, IntPtr process) {
        if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
    }
}
"@
    $logDir = Join-Path $PSScriptRoot 'seat-tunnel-logs'
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    $logPath = Join-Path $logDir (($Server -replace '[^a-zA-Z0-9_.-]','_') + "-$RemotePort.log")
    Set-Content -LiteralPath $logPath -Value '' -Encoding ascii
    $remoteCommand = "python3 /proj/MR_dataset/opencode-mtk/seat-keepalive.py $RemotePort"
    if ($HealthCheck -eq 'Curl') {
        $remoteCommand = "while curl --fail --silent --max-time 5 http://127.0.0.1:$RemotePort/json/version >/dev/null; do sleep 5; done"
    }
    if ($HealthCheck -eq 'Managed') {
        $remoteCommand = "exec python3 " + '"$HOME/antigravity/tunnel-health.py" ' + $RemotePort
    }
    $batchMode = 'yes'
    if ($env:GEMINI_CREDENTIAL_FILE) { $batchMode = 'no' }
    $sshArgs = @(
        '-v', '-C',
        '-o', ('BatchMode=' + $batchMode), '-o', 'StrictHostKeyChecking=yes', '-o', 'NumberOfPasswordPrompts=1',
        '-o', 'ExitOnForwardFailure=yes', '-o', 'ConnectTimeout=10',
        '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3',
        '-R', ('127.0.0.1:{0}:127.0.0.1:9222' -f $RemotePort),
        $Server, $remoteCommand
    )
    $job = [SeatTunnelJob]::Create()
    $process = Start-Process -FilePath $ssh -ArgumentList (Format-Arguments $sshArgs) -NoNewWindow -PassThru -RedirectStandardError $logPath
    [SeatTunnelJob]::Attach($job, $process.Handle)
    $ready = $false
    while (!$process.HasExited) {
        if (!$ready) {
            $logText = Get-Content -LiteralPath $logPath -Raw -ErrorAction SilentlyContinue
            if ($logText -match "remote forward success.*127\.0\.0\.1:$RemotePort\b") {
                Write-Host "[ OK ] SSH confirmed reverse listener $Server port $RemotePort."
                Write-Host '[INFO] Background SSH supervision is active.'
                $ready = $true
            }
        }
        Start-Sleep -Milliseconds 500
    }
    $process.WaitForExit()
    $logText = Get-Content -LiteralPath $logPath -Raw
    if ($logText -match 'remote port forwarding failed|cannot listen to port') {
        Write-Host "[FAIL] Port $RemotePort is occupied or forwarding is denied on $Server."
        Write-Host '[ACTION] Stop the older seat tunnel for this server before restarting.'
        $exitCode = 73
    } elseif ($logText -match 'Permission denied|Host key verification failed|REMOTE HOST IDENTIFICATION HAS CHANGED') {
        Write-Host '[FAIL] SSH authentication or host verification requires attention.'
        $exitCode = 77
    } else {
        Write-Host '[WARN] The SSH connection or Chrome health check ended.'
        $exitCode = 75
    }
    Get-Content -LiteralPath $logPath -Tail 8 | ForEach-Object { Write-Host $_ }
    Write-Host "[INFO] SSH log: $logPath"
} catch {
    Write-Host ('[FAIL] ' + $_.Exception.Message)
    $exitCode = 70
} finally {
    if ($process -and !$process.HasExited) {
        $process.Kill()
        [void]$process.WaitForExit(3000)
    }
    if ($job -ne [IntPtr]::Zero) { [void][SeatTunnelJob]::CloseHandle($job) }
    if ($ownsMutex) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
exit $exitCode
