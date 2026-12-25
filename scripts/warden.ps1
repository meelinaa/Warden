<#
.SYNOPSIS
    Starts, stops and monitors Warden.

.DESCRIPTION
    If Warden is installed as a Windows service, the script controls this service. Starting and stopping it usually needs
    a PowerShell that runs as administrator. Otherwise, the script starts Warden.exe as a process in the background.
    If Warden is not installed at all, the script builds the version of this repository into artifacts\warden and starts it
    from there. It builds it again when the source code has changed.

    Commands:
      start        Starts Warden with its dashboard and waits until it answers. This is the default, so the script alone starts Warden.
                   If Warden is already running, it shows the status. Without a login of the dashboard, it asks for one.
      status       Shows whether Warden is running, whether it works, and the state of every pair.
      watch        Shows the status again and again and lists every change of a state, until you press Ctrl+C.
      stop         Stops Warden properly. It first completes a running switch and sends its last emails, which can take up to 4 minutes.
      restart      Stops Warden and starts it again.
      history      Shows the last changes of a pair's state (-Pair).
      logs         Shows the end of the newest log file. With -Follow, new lines are shown as well.
      maintenance  Shows which pairs are in maintenance mode, or turns it on (-On) or off (-Off) for a pair (-Pair, * for all).
      password     Sets up the login of the dashboard (-User). Only someone who is signed in can add and remove pairs there.
      protect      Protects the folder data, so only administrators and the account that runs Warden can open its files.
                   For the Windows service, start, restart and password do this as well if the folder is not protected yet.

    The script only reads from Warden's API and log files, writes maintenance.txt and appsettings.Production.json, protects
    the folder data, and starts or stops Warden itself. It never starts or stops the monitored services.

.PARAMETER Folder
    The folder of Warden.exe. By default, the folder of the Windows service, or C:\Program Files\Warden. If Warden is not installed
    there either, artifacts\warden in this repository.

.PARAMETER Url
    The address of Warden's API. By default, the setting Urls in appsettings.json, or http://localhost:5000.

.PARAMETER ServiceName
    The name of the Windows service. If there is no service with this name, Warden runs as a process.

.PARAMETER User
    For password: the username of the dashboard. Without it, the script asks for it.

.EXAMPLE
    .\scripts\warden.ps1

    Starts Warden with its dashboard.

.EXAMPLE
    .\scripts\warden.ps1 status

.EXAMPLE
    .\scripts\warden.ps1 watch -Interval 10

.EXAMPLE
    .\scripts\warden.ps1 maintenance -Pair OrderService -On

.EXAMPLE
    .\scripts\warden.ps1 password -User admin

.EXAMPLE
    .\scripts\warden.ps1 protect

.EXAMPLE
    .\scripts\warden.ps1 start -Folder D:\Tools\Warden
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('status', 'watch', 'start', 'stop', 'restart', 'history', 'logs', 'maintenance', 'password', 'protect')]
    [string]$Command = 'start',

    [string]$Folder,
    [string]$Url,
    [string]$ServiceName = 'WardenMonitor',

    # For history and maintenance
    [string]$Pair,
    [switch]$On,
    [switch]$Off,

    # For password
    [string]$User,

    # For watch: seconds between two refreshes
    [ValidateRange(1, 3600)]
    [int]$Interval = 5,

    # For history and logs
    [ValidateRange(1, 1000)]
    [int]$Lines = 30,
    [switch]$Follow
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'This script is for Windows. On Linux, use systemd or Docker to start and stop Warden.'
}

Add-Type -AssemblyName System.Net.Http
$script:Http = [System.Net.Http.HttpClient]::new()
$script:Http.Timeout = [TimeSpan]::FromSeconds(5)

# ---------- Where Warden is ----------

function Get-Installation {
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $exePath = $null
    $settingsFolder = $null

    if ($service) {
        # The path of the program can be in quotes, and it can be followed by arguments, for example --contentRoot.
        $pathName = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").PathName
        if ($pathName -match '^\s*"([^"]+)"(.*)$') {
            $exePath = $Matches[1]
            $arguments = $Matches[2]
        }
        else {
            $exePath, $arguments = $pathName -split '\s+', 2
        }
        if ($arguments -match '--contentRoot[= ]"?([^"]+?)"?(\s|$)') {
            $settingsFolder = $Matches[1]
        }
    }

    # Without an installation, the version of this repository is used. The script is in its folder scripts.
    $installed = 'C:\Program Files\Warden'
    $project = Join-Path (Split-Path $PSScriptRoot) 'src\Warden\Warden.csproj'
    $isLocalBuild = -not $Folder -and -not $exePath -and -not (Test-Path (Join-Path $installed 'Warden.exe')) -and (Test-Path $project)

    $wardenFolder = if ($Folder) { $Folder } elseif ($exePath) { Split-Path $exePath } elseif ($isLocalBuild) { Join-Path (Split-Path $PSScriptRoot) 'artifacts\warden' } else { $installed }
    $wardenFolder = [IO.Path]::GetFullPath($wardenFolder)
    if (-not $settingsFolder) {
        $settingsFolder = $wardenFolder
    }

    [pscustomobject]@{
        Service  = $service
        Folder   = $wardenFolder
        ExePath  = Join-Path $wardenFolder 'Warden.exe'
        Project  = if ($isLocalBuild) { $project } else { $null }
        Settings = Join-Path $settingsFolder 'appsettings.json'
        Url      = Get-ApiUrl (Join-Path $settingsFolder 'appsettings.json')
    }
}

function Get-ApiUrl([string]$settingsPath) {
    if ($Url) {
        return $Url.TrimEnd('/')
    }

    $address = $null
    if (Test-Path $settingsPath) {
        # The file may contain comments, which Windows PowerShell cannot read as JSON.
        $match = [regex]::Match((Get-Content $settingsPath -Raw -Encoding UTF8), '"Urls"\s*:\s*"([^"]+)"')
        if ($match.Success) {
            $address = ($match.Groups[1].Value -split ';')[0]
        }
    }
    if (-not $address) {
        $address = 'http://localhost:5000'
    }

    # Warden may listen on all addresses, but the script asks it on this computer.
    return ($address -replace '://(\*|\+|0\.0\.0\.0|\[::\])', '://localhost').TrimEnd('/')
}

function Get-WardenProcess($installation) {
    Get-CimInstance Win32_Process -Filter "Name='Warden.exe'" |
        Where-Object { $_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath) -eq $installation.ExePath) } |
        Select-Object -First 1
}

# ---------- API ----------

function Invoke-Api([string]$baseUrl, [string]$path) {
    try {
        $response = $script:Http.GetAsync("$baseUrl$path").GetAwaiter().GetResult()
        $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $data = $null
        if ($body) {
            try { $data = $body | ConvertFrom-Json } catch { $data = $null }
        }
        [pscustomobject]@{ Ok = $true; Code = [int]$response.StatusCode; Data = $data; Body = $body; Error = $null }
    }
    catch {
        [pscustomobject]@{ Ok = $false; Code = 0; Data = $null; Body = $null; Error = $_.Exception.GetBaseException().Message }
    }
}

function ConvertTo-LocalTime($value) {
    if ($null -eq $value) {
        return $null
    }
    # PowerShell 7 already reads the times as DateTime, Windows PowerShell keeps them as text.
    if ($value -is [datetime]) {
        return ([DateTimeOffset]$value).ToLocalTime()
    }
    return [DateTimeOffset]::Parse([string]$value, [Globalization.CultureInfo]::InvariantCulture).ToLocalTime()
}

function Format-Duration([TimeSpan]$duration) {
    if ($duration.TotalSeconds -lt 0) { return 'just now' }
    if ($duration.TotalSeconds -lt 60) { return '{0} s' -f [int]$duration.TotalSeconds }
    if ($duration.TotalMinutes -lt 60) { return '{0} min' -f [int][Math]::Floor($duration.TotalMinutes) }
    if ($duration.TotalHours -lt 48) { return '{0} h {1} min' -f [int][Math]::Floor($duration.TotalHours), $duration.Minutes }
    return '{0} days' -f [int][Math]::Floor($duration.TotalDays)
}

function Get-StateColor([string]$state) {
    switch ($state) {
        'Healthy' { 'Green' }
        'Maintenance' { 'Cyan' }
        'FallbackActive' { 'Red' }
        'MainDown' { 'Red' }
        default { 'Yellow' }  # Startup, Degraded and Recovering
    }
}

function Get-HealthColor($health) {
    switch ($health) {
        'Running' { 'Green' }
        $null { 'DarkGray' }
        'Stopped' { 'Gray' }
        default { 'Red' }
    }
}

function Write-Cell([string]$text, [int]$width, [string]$color = 'Gray') {
    if ($text.Length -gt $width - 1) {
        $text = $text.Substring(0, $width - 2) + '~'
    }
    Write-Host $text.PadRight($width) -NoNewline -ForegroundColor $color
}

# ---------- status and watch ----------

function Show-Status($installation) {
    Write-Host "Warden ($($installation.Folder))" -ForegroundColor White

    if ($installation.Service) {
        $installation.Service.Refresh()
        $status = [string]$installation.Service.Status
        Write-Host '  Windows service: ' -NoNewline
        Write-Host "$ServiceName, $status" -ForegroundColor $(if ($status -eq 'Running') { 'Green' } else { 'Yellow' })
    }
    else {
        $process = Get-WardenProcess $installation
        Write-Host '  Process:         ' -NoNewline
        if ($process) {
            Write-Host ('{0}, running since {1:yyyy-MM-dd HH:mm}' -f $process.ProcessId, $process.CreationDate) -ForegroundColor Green
        }
        else {
            Write-Host 'not running' -ForegroundColor Yellow
        }
    }

    $health = Invoke-Api $installation.Url '/health'
    Write-Host "  API:             $($installation.Url) " -NoNewline
    if (-not $health.Ok) {
        Write-Host "does not answer ($($health.Error))" -ForegroundColor Red
        return $null
    }

    $healthStatus = if ($health.Data) { $health.Data.status } else { "HTTP $($health.Code)" }
    $healthColor = switch ($healthStatus) { 'Healthy' { 'Green' } 'Degraded' { 'Yellow' } default { 'Red' } }
    Write-Host $healthStatus -ForegroundColor $healthColor -NoNewline
    if ($health.Data -and $health.Data.problem) {
        Write-Host " - $($health.Data.problem)" -ForegroundColor $healthColor
    }
    else {
        Write-Host ''
    }
    Write-Host "  Dashboard:       $($installation.Url)/"

    $answer = Invoke-Api $installation.Url '/api/v1/pairs'
    if (-not $answer.Ok -or $answer.Code -ne 200) {
        Write-Host '  The pairs cannot be read.' -ForegroundColor Red
        return $null
    }

    $pairs = @($answer.Data)
    Write-Host ''
    if ($pairs.Count -eq 0) {
        Write-Host '  No pairs are configured, so nothing is monitored.' -ForegroundColor Yellow
        return $pairs
    }

    $now = [DateTimeOffset]::Now
    Write-Host '  ' -NoNewline
    Write-Cell 'Pair' 22 'White'; Write-Cell 'State' 16 'White'; Write-Cell 'Main' 11 'White'; Write-Cell 'Fallback' 11 'White'
    Write-Cell 'In this state' 18 'White'; Write-Host 'Last check' -ForegroundColor White
    foreach ($p in $pairs) {
        $since = ConvertTo-LocalTime $p.stateChangedAt
        $checked = ConvertTo-LocalTime $p.lastCheckedAt
        $mainText = if ($null -ne $p.lastMainHealth) { [string]$p.lastMainHealth } else { '-' }
        $fallbackText = if ($null -ne $p.lastFallbackHealth) { [string]$p.lastFallbackHealth } else { '-' }
        Write-Host '  ' -NoNewline
        Write-Cell $p.pairName 22
        Write-Cell $p.state 16 (Get-StateColor $p.state)
        Write-Cell $mainText 11 (Get-HealthColor $p.lastMainHealth)
        Write-Cell $fallbackText 11 (Get-HealthColor $p.lastFallbackHealth)
        Write-Cell $(if ($since) { "since $(Format-Duration ($now - $since))" } else { '-' }) 18
        Write-Host $(if ($checked) { "$(Format-Duration ($now - $checked)) ago" } else { 'not yet' })
    }
    return $pairs
}

function Watch-Status($installation) {
    $lastStates = @{}
    $changes = New-Object System.Collections.Generic.List[string]
    while ($true) {
        Clear-Host
        $pairs = Show-Status $installation
        foreach ($p in @($pairs)) {
            if ($null -eq $p) { continue }
            $old = $lastStates[$p.pairName]
            if ($old -and $old -ne $p.state) {
                $changes.Add(('{0:HH:mm:ss}  {1}: {2} -> {3}' -f (Get-Date), $p.pairName, $old, $p.state))
            }
            $lastStates[$p.pairName] = $p.state
        }

        Write-Host ''
        if ($changes.Count -gt 0) {
            Write-Host 'Changes while watching:' -ForegroundColor White
            $changes | Select-Object -Last 10 | ForEach-Object { Write-Host "  $_" }
            Write-Host ''
        }
        Write-Host ("Updated at {0:HH:mm:ss}, again in {1} s. Press Ctrl+C to end." -f (Get-Date), $Interval) -ForegroundColor DarkGray
        Start-Sleep -Seconds $Interval
    }
}

# ---------- start and stop ----------

function Wait-ForApi($installation, [int]$seconds, $process) {
    for ($i = 0; $i -lt $seconds; $i++) {
        if ($process -and $process.HasExited) {
            return $false
        }
        if ((Invoke-Api $installation.Url '/health/live').Code -eq 200) {
            return $true
        }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Show-StartError($installation) {
    $file = Get-NewestLog $installation
    if (-not $file) {
        return $false
    }

    # The reason is in the last error and the errors inside it, without the lines of the stack trace.
    $lines = @(Get-Content $file.FullName -Tail 400 -Encoding UTF8)
    $start = -1
    for ($i = $lines.Count - 1; $i -ge 0 -and $start -lt 0; $i--) {
        if ($lines[$i] -match 'Hosting failed to start|\[FTL\]') { $start = $i }
    }
    for ($i = $lines.Count - 1; $i -ge 0 -and $start -lt 0; $i--) {
        if ($lines[$i] -match '\[ERR\]') { $start = $i }
    }
    if ($start -lt 0) {
        return $false
    }

    Write-Host "Reason from $($file.FullName):" -ForegroundColor White
    $lines[$start..($lines.Count - 1)] |
        Where-Object { $_.Trim() -and $_ -notmatch '^\s+at ' -and $_ -notmatch '--- End of' } |
        Select-Object -First 6 |
        ForEach-Object { Write-Host "  $(($_ -replace '^\s*--->\s*', '').Trim())" }
    return $true
}

function Start-Warden($installation) {
    if ($installation.Service) {
        $installation.Service.Refresh()
        if ($installation.Service.Status -eq 'Running') {
            Write-Host "The Windows service $ServiceName is already running."
            Write-Host ''
            Show-Status $installation | Out-Null
            Request-DashboardLogin $installation
            return
        }
        Protect-ServiceData $installation
        try {
            Start-Service -Name $ServiceName
        }
        catch {
            throw "The Windows service $ServiceName cannot be started ($($_.Exception.GetBaseException().Message)). Start PowerShell as administrator."
        }
        $process = $null
    }
    else {
        if (Get-WardenProcess $installation) {
            Write-Host 'Warden is already running.'
            Write-Host ''
            Show-Status $installation | Out-Null
            Request-DashboardLogin $installation
            return
        }
        if ($installation.Project) {
            Update-LocalBuild $installation
        }
        if (-not (Test-Path $installation.ExePath)) {
            throw "$($installation.ExePath) does not exist. Set the folder of Warden with -Folder."
        }
        # Its own hidden console. Warden keeps running when this window is closed, and stop can send it Ctrl+C.
        $process = Start-Process -FilePath $installation.ExePath -WorkingDirectory $installation.Folder -WindowStyle Hidden -PassThru
        Write-Host "Warden has been started as process $($process.Id)."
    }

    Write-Host 'Waiting for Warden to answer ...'
    if (Wait-ForApi $installation 60 $process) {
        # The first checks follow right after the start. Waiting for them a moment shows their results instead of "not checked yet".
        for ($i = 0; $i -lt 10 -and (Invoke-Api $installation.Url '/health/ready').Code -ne 200; $i++) {
            Start-Sleep -Seconds 1
        }
        Write-Host ''
        Show-Status $installation | Out-Null
        Request-DashboardLogin $installation
        return
    }

    if ($process -and $process.HasExited) {
        Write-Host "Warden has ended at once (exit code $($process.ExitCode)). A wrong setting is the most common reason." -ForegroundColor Red
        if (-not (Show-StartError $installation)) {
            Write-Host "The log does not say why. Start $($installation.ExePath) in a console, which shows the reason." -ForegroundColor Yellow
        }
        exit 1
    }
    Write-Host "Warden does not answer at $($installation.Url) after 60 seconds. Check -Url, the setting Urls and the log." -ForegroundColor Red
    exit 1
}

function Update-LocalBuild($installation) {
    # Only when the source code is newer than the last build. The data, the logs and appsettings.Production.json in the folder are kept.
    $source = Split-Path $installation.Project
    $newest = Get-ChildItem $source -Recurse -File | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $built = Join-Path $installation.Folder 'Warden.dll'
    if ((Test-Path $built) -and (Get-Item $built).LastWriteTime -ge $newest.LastWriteTime) {
        return
    }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'Warden is not installed, and the .NET 11 SDK is missing to build it from this repository. Install Warden like in the README, or name its folder with -Folder.'
    }
    Write-Host "Warden is not installed, so the script builds this repository into $($installation.Folder). This takes a moment ..."
    & dotnet publish $installation.Project -c Release -o $installation.Folder -nologo -v quiet
    if ($LASTEXITCODE -ne 0) {
        throw 'Warden cannot be built. The messages above say why.'
    }
}

function Send-CtrlBreak([int]$processId) {
    # Ctrl+Break lets Warden stop properly, like Ctrl+C. Unlike Ctrl+C, a program cannot pass on to its children that it ignores it.
    # A separate PowerShell attaches to Warden's console, so this console is not affected. The signal reaches every program
    # in Warden's console, so this PowerShell has to ignore it. Otherwise, it would end before it can report the result.
    $helper = @"
Add-Type -TypeDefinition '
using System.Runtime.InteropServices;
public static class WardenStopper
{
    delegate bool HandlerRoutine(uint ctrlType);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, bool add);
    [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
    static readonly HandlerRoutine Ignore = ctrlType => true;

    public static int Send(uint processId)
    {
        FreeConsole();
        if (!AttachConsole(processId)) return 2;
        SetConsoleCtrlHandler(Ignore, true);
        if (!GenerateConsoleCtrlEvent(1, 0)) return 3;
        System.Threading.Thread.Sleep(1000); // The signal arrives in another thread.
        return 0;
    }
}
'
exit [WardenStopper]::Send($processId)
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($helper))
    $shell = (Get-Process -Id $PID).Path
    $result = Start-Process -FilePath $shell -ArgumentList '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded -WindowStyle Hidden -Wait -PassThru
    return $result.ExitCode -eq 0
}

function Stop-Warden($installation) {
    if ($installation.Service) {
        $installation.Service.Refresh()
        if ($installation.Service.Status -eq 'Stopped') {
            Write-Host "The Windows service $ServiceName is not running."
            return
        }
        Write-Host 'Warden completes a running switch and sends its last emails. This can take up to 4 minutes.'
        try {
            Stop-Service -Name $ServiceName -WarningAction SilentlyContinue
        }
        catch {
            throw "The Windows service $ServiceName cannot be stopped ($($_.Exception.GetBaseException().Message)). Start PowerShell as administrator."
        }
        Write-Host 'Warden has stopped.' -ForegroundColor Green
        return
    }

    $process = Get-WardenProcess $installation
    if (-not $process) {
        Write-Host 'Warden is not running.'
        return
    }
    if (-not (Send-CtrlBreak $process.ProcessId)) {
        throw "Warden (process $($process.ProcessId)) has no console that the script can use. Stop it where it was started, for example with Ctrl+C in its window."
    }

    Write-Host 'Warden completes a running switch and sends its last emails. This can take up to 4 minutes.'
    $started = Get-Date
    while (Get-Process -Id $process.ProcessId -ErrorAction SilentlyContinue) {
        $waited = (Get-Date) - $started
        if ($waited.TotalMinutes -ge 5) {
            Write-Host "Warden is still running after 5 minutes. Check the log. Only if nothing happens there, end it with: Stop-Process -Id $($process.ProcessId)" -ForegroundColor Red
            exit 1
        }
        Start-Sleep -Seconds 1
    }
    Write-Host 'Warden has stopped.' -ForegroundColor Green
}

# ---------- history, logs and maintenance ----------

function Show-History($installation) {
    if (-not $Pair) {
        throw 'Name the pair with -Pair, for example: .\warden.ps1 history -Pair OrderService'
    }
    $pairs = Invoke-Api $installation.Url '/api/v1/pairs'
    if (-not $pairs.Ok) {
        throw "Warden does not answer at $($installation.Url) ($($pairs.Error))."
    }
    # Upper and lower case do not matter. The list gives the name as it was entered, and all names for the message below.
    $names = @(@($pairs.Data) | Where-Object { $_ } | ForEach-Object { $_.pairName })
    $name = $names | Where-Object { $_ -ieq $Pair } | Select-Object -First 1
    if (-not $name) {
        throw "There is no pair '$Pair'. Pairs: $($names -join ', ')"
    }
    $answer = Invoke-Api $installation.Url "/api/v1/pairs/$([Uri]::EscapeDataString($name))/history?limit=$Lines"

    $entries = @(@($answer.Data) | Where-Object { $_ })
    if ($entries.Count -eq 0) {
        Write-Host "The state of $name has not changed yet."
        return
    }
    Write-Host "Last changes of $name, the newest first:" -ForegroundColor White
    foreach ($entry in $entries) {
        Write-Host ('  {0:yyyy-MM-dd HH:mm:ss}  ' -f (ConvertTo-LocalTime $entry.time)) -NoNewline
        Write-Host $entry.from.PadLeft(14) -ForegroundColor (Get-StateColor $entry.from) -NoNewline
        Write-Host ' -> ' -NoNewline
        Write-Host $entry.to.PadRight(15) -ForegroundColor (Get-StateColor $entry.to) -NoNewline
        Write-Host " $($entry.reason)"
    }
}

function Get-NewestLog($installation) {
    $logFolder = Join-Path $installation.Folder 'logs'
    if (-not (Test-Path $logFolder)) {
        return $null
    }
    Get-ChildItem $logFolder -Filter 'warden-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
}

function Show-Logs($installation) {
    $file = Get-NewestLog $installation
    if (-not $file) {
        throw "There is no log file in $(Join-Path $installation.Folder 'logs'). If the setting path in the section Serilog has been changed, look there."
    }
    Write-Host "$($file.FullName):" -ForegroundColor White
    if ($Follow) {
        Write-Host 'New lines are shown until you press Ctrl+C. At midnight, Warden begins a new file, so start the command again then.' -ForegroundColor DarkGray
    }
    Get-Content $file.FullName -Tail $Lines -Wait:$Follow -Encoding UTF8
}

function Get-MaintenanceLines([string]$path) {
    if (-not (Test-Path $path)) {
        return @()
    }
    # Like Warden: one name per line, upper and lower case do not matter, # begins a comment.
    return @((Get-Content $path -Encoding UTF8) | ForEach-Object { $_ })
}

function Set-Maintenance($installation) {
    $path = Join-Path $installation.Folder 'maintenance.txt'
    $lines = @(Get-MaintenanceLines $path)
    $names = @($lines | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })

    if (-not $On -and -not $Off) {
        if ($names.Count -eq 0) {
            Write-Host 'No pair is in maintenance mode.'
        }
        elseif ($names -contains '*') {
            Write-Host 'All pairs are in maintenance mode (*).' -ForegroundColor Cyan
        }
        else {
            Write-Host "In maintenance mode: $($names -join ', ')" -ForegroundColor Cyan
        }
        return
    }
    if ($On -and $Off) {
        throw 'Use either -On or -Off.'
    }
    if (-not $Pair) {
        throw 'Name the pair with -Pair, or use -Pair * for all pairs.'
    }

    $isListed = [bool]($names | Where-Object { $_ -ieq $Pair })
    if ($On -and $isListed) {
        Write-Host "$Pair is already in maintenance mode."
    }
    elseif ($Off -and -not $isListed) {
        Write-Host "$Pair is not listed in $path."
        if ($Pair -ne '*' -and $names -contains '*') {
            Write-Host 'All pairs are in maintenance mode (*). Use -Pair * -Off to end it.' -ForegroundColor Yellow
        }
        return
    }
    else {
        # Assigned in the branches: An empty list returned by an if statement would become $null.
        if ($On) { $newLines = [string[]]($lines + $Pair) } else { $newLines = [string[]]@($lines | Where-Object { $_.Trim() -ine $Pair }) }
        try {
            # Warden reads the file again before every check. A change only counts once it has lasted for 2 seconds.
            [IO.File]::WriteAllLines($path, $newLines, (New-Object System.Text.UTF8Encoding $false))
        }
        catch {
            # PowerShell wraps the error of a .NET method, so its real reason is the innermost one.
            $reason = $_.Exception.GetBaseException()
            $hint = if ($reason -is [UnauthorizedAccessException]) { ' Start PowerShell as administrator.' } else { '' }
            throw "$path cannot be changed ($($reason.Message)).$hint"
        }
        Write-Host $(if ($On) { "$Pair has been added to $path." } else { "$Pair has been removed from $path." })
    }

    Wait-ForMaintenance $installation
}

function Wait-ForMaintenance($installation) {
    if ((Invoke-Api $installation.Url '/health/live').Code -ne 200) {
        Write-Host 'Warden is not running. The change applies when it is started.' -ForegroundColor Yellow
        return
    }

    # Every pair is checked at its own interval, so this can take a while.
    Write-Host 'Waiting until Warden shows the change ...'
    for ($i = 0; $i -lt 120; $i++) {
        $pairs = @((Invoke-Api $installation.Url '/api/v1/pairs').Data | Where-Object { $_ -and ($Pair -eq '*' -or $_.pairName -ieq $Pair) })
        $done = $pairs.Count -gt 0 -and -not ($pairs | Where-Object { ($_.state -eq 'Maintenance') -ne [bool]$On })
        if ($done) {
            foreach ($p in $pairs) {
                Write-Host "  $($p.pairName): " -NoNewline
                Write-Host $p.state -ForegroundColor (Get-StateColor $p.state)
            }
            if ($On) {
                Write-Host 'Warden now only checks these services and does not start or stop them.' -ForegroundColor Cyan
            }
            else {
                Write-Host 'Warden starts and stops the services again if necessary.' -ForegroundColor Green
            }
            return
        }
        if ($i -eq 0 -and $pairs.Count -eq 0) {
            Write-Host "Warden does not know the pair '$Pair'. Check the name." -ForegroundColor Yellow
            return
        }
        Start-Sleep -Seconds 1
    }
    Write-Host 'Warden does not show the change after 2 minutes. Check the log.' -ForegroundColor Yellow
}

# ---------- login of the dashboard ----------

function ConvertTo-PlainText([Security.SecureString]$secure) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
    }
    finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
    }
}

function Get-PasswordHash($installation, [string]$password) {
    # Warden creates the hash itself. The password is passed on its input, because other users could see a command line.
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $installation.ExePath
    $startInfo.Arguments = 'hash-password'
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($startInfo)
    # As UTF-8, like the browser sends it. The code page of the console would change characters like € or ä.
    $bytes = (New-Object System.Text.UTF8Encoding $false).GetBytes($password + "`n")
    $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $process.StandardInput.Close()
    $output = $process.StandardOutput.ReadToEnd()
    $errorText = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) {
        throw "The password cannot be used: $($errorText.Trim())"
    }
    return $output.Trim()
}

function Read-Username {
    if ($User) {
        return $User.Trim()
    }
    $name = (Read-Host 'Username (Enter for admin)').Trim()
    return $(if ($name) { $name } else { 'admin' })
}

function Read-PasswordHash($installation) {
    $password = ConvertTo-PlainText (Read-Host 'Password (at least 12 characters)' -AsSecureString)
    if ($password -cne (ConvertTo-PlainText (Read-Host 'Repeat the password' -AsSecureString))) {
        throw 'The passwords are different.'
    }
    return Get-PasswordHash $installation $password
}

function Set-DashboardLogin($installation) {
    if (-not (Test-Path $installation.ExePath)) {
        throw "$($installation.ExePath) does not exist. Name the folder of Warden with -Folder."
    }
    $name = Read-Username
    $hash = Read-PasswordHash $installation
    Save-DashboardLogin $installation $name $hash
}

function Request-DashboardLogin($installation) {
    # Only Warden knows whether a login is set up, also from environment variables, and whether the settings are valid.
    $page = Invoke-Api $installation.Url '/login'
    if (-not $page.Ok -or $page.Body -notmatch 'data-login="missing"') {
        return
    }

    Write-Host ''
    Write-Host 'The dashboard has no login yet, so nobody can add or remove pairs there.' -ForegroundColor Yellow
    # Without a person at the keyboard, for example in a scheduled task, nobody could answer.
    $isInteractive = [Environment]::UserInteractive -and -not ([Environment]::GetCommandLineArgs() | Where-Object { $_ -like '-NonI*' })
    if (-not $isInteractive) {
        Write-Host 'Set it up with: .\scripts\warden.ps1 password'
        return
    }
    if ((Read-Host 'Set it up now? [Y/n]').Trim() -match '^(n|no|nein)$') {
        Write-Host 'Later with: .\scripts\warden.ps1 password'
        return
    }

    $name = Read-Username
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            $hash = Read-PasswordHash $installation
            Save-DashboardLogin $installation $name $hash
            return
        }
        catch {
            Write-Host $_.Exception.Message -ForegroundColor Red
        }
    }
    Write-Host 'No login has been set up. Try again with: .\scripts\warden.ps1 password' -ForegroundColor Yellow
}

function Save-DashboardLogin($installation, [string]$name, [string]$hash) {
    # The login belongs next to appsettings.json, in a file that only administrators and the service can read.
    $path = Join-Path (Split-Path $installation.Settings) 'appsettings.Production.json'
    $isNew = -not (Test-Path $path)
    try {
        $settings = if ($isNew) { [pscustomobject]@{} } else { Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json }
        $settings | Add-Member -NotePropertyName Dashboard -NotePropertyValue ([pscustomobject]@{ Username = $name; PasswordHash = $hash }) -Force
        [IO.File]::WriteAllText($path, ($settings | ConvertTo-Json -Depth 20), (New-Object System.Text.UTF8Encoding $false))
    }
    catch {
        $reason = $_.Exception.GetBaseException()
        $hint = if ($reason -is [UnauthorizedAccessException]) { ' Start PowerShell as administrator.' } else { '' }
        throw "$path cannot be changed ($($reason.Message)).$hint"
    }

    if ($isNew -and $installation.Service) {
        # Like in the README: Administrators may change the file, and the service (LocalSystem) may read it.
        & icacls.exe $path /inheritance:r /grant '*S-1-5-32-544:F' '*S-1-5-18:R' | Out-Null
    }
    elseif ($isNew) {
        Write-Host "Make sure that only you and administrators can read $path." -ForegroundColor Yellow
    }

    Protect-ServiceData $installation

    Write-Host "The login of the dashboard has been saved in $path." -ForegroundColor Green
    Write-Host "Warden uses it within a minute, without a restart. Sign in at $($installation.Url)/login"
}

# ---------- rights of the folder data ----------

function Get-WardenAccount($installation) {
    if (-not $installation.Service) {
        return '*' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    }
    # For example LocalSystem, NT AUTHORITY\NetworkService, NT SERVICE\WardenMonitor, DOMAIN\name or .\name
    $name = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").StartName
    if (-not $name -or $name -eq 'LocalSystem') {
        return '*S-1-5-18'
    }
    return $name -replace '^\.\\', "$env:COMPUTERNAME\"
}

function Set-Rights([string]$path) {
    & icacls.exe $path $args /q | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "The rights of $path cannot be changed (icacls: exit code $LASTEXITCODE). Start PowerShell as administrator."
    }
}

function Protect-Data($installation) {
    if (-not (Test-Path -LiteralPath $installation.Folder)) {
        throw "$($installation.Folder) does not exist. Name the folder of Warden with -Folder."
    }
    $path = Join-Path $installation.Folder 'data'
    $account = Get-WardenAccount $installation
    try {
        New-Item -ItemType Directory -Path $path -Force | Out-Null
    }
    catch {
        throw "$path cannot be created ($($_.Exception.GetBaseException().Message)). Start PowerShell as administrator."
    }

    # First, administrators, LocalSystem and the account of Warden get full access. Then, the rights of the folder above no longer apply.
    # The names of the groups depend on the language of Windows, their numbers do not.
    Set-Rights $path '/grant:r' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "${account}:(OI)(CI)F"
    Set-Rights $path '/inheritance:r'

    # Groups to which every user belongs may have own rights in this folder: Everyone, Local, Network, Interactive, Anonymous,
    # Authenticated Users, Users, Guests and the users of a domain. Every other account was added on purpose, so it is kept.
    $everyone = '^S-1-(1-0|2-0|5-2|5-4|5-7|5-11|5-32-545|5-32-546|5-21-.+-513)$'
    (Get-Acl -LiteralPath $path).GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]) |
        ForEach-Object { $_.IdentityReference.Value } | Where-Object { $_ -match $everyone } | Select-Object -Unique |
        ForEach-Object { Set-Rights $path '/remove:g' "*$_" }

    Write-Host "Only administrators and the account that runs Warden can open the files in $path." -ForegroundColor Green
}

function Protect-ServiceData($installation) {
    # Only for the Windows service, because a process can be started by different users. If the folder no longer has the rights of
    # the folder above it, an administrator has already decided about them. Warden also has to start if this fails.
    if (-not $installation.Service) {
        return
    }
    $path = Join-Path $installation.Folder 'data'
    if (Test-Path -LiteralPath $path) {
        try {
            if ((Get-Acl -LiteralPath $path).AreAccessRulesProtected) {
                return
            }
        }
        catch {
            return # Whoever may not even read the rights cannot change them, and the folder is certainly not open for everyone.
        }
    }
    try {
        Protect-Data $installation
    }
    catch {
        Write-Host "The folder data is not protected: $($_.Exception.GetBaseException().Message)" -ForegroundColor Yellow
    }
}

# ---------- main ----------

try {
    $installation = Get-Installation
    switch ($Command) {
        'status' { Show-Status $installation | Out-Null }
        'watch' { Watch-Status $installation }
        'start' { Start-Warden $installation }
        'stop' { Stop-Warden $installation }
        'restart' { Stop-Warden $installation; Start-Warden $installation }
        'history' { Show-History $installation }
        'logs' { Show-Logs $installation }
        'maintenance' { Set-Maintenance $installation }
        'password' { Set-DashboardLogin $installation }
        'protect' { Protect-Data $installation }
    }
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
