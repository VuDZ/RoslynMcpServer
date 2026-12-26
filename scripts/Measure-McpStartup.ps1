#requires -Version 7.2
<#
.SYNOPSIS
    Times fresh RoslynMcpServer processes from launch through instructions and the first tools/list.
.DESCRIPTION
    Use a clean publish without adjacent RoslynMcp.jsonc or plugins. Includes the first run,
    with no file cache flush, workspace load or tool calls. Each interval uses a client clock.
    LaunchMs ends at initialize send. InitializeMs and ListMs include transport and scheduling.
    ClientGapMs covers initialize parsing, validation and notifications/initialized.
    ReadyMs ends when the tools/list response line arrives, before parsing or shutdown.
    The 2000 ms comparison is local to this client. It does not measure OpenCode.
.PARAMETER ServerPath
    Published apphost, or a framework-dependent DLL launched with dotnet on PATH.
.PARAMETER HomePath
    New directory in which to retain isolated server logs and usage records. Otherwise temporary.
    ROSLYN_MCP_USAGE and ROSLYN_MCP_STARTUP_PROFILE are inherited.
.PARAMETER CsvPath
    Write individual timings, profile, version, PID and tool count to a new file.
.EXAMPLE
    pwsh -NoProfile -File ./scripts/Measure-McpStartup.ps1 -ServerPath ./publish/RoslynMcpServer -Runs 25
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ServerPath,
    [ValidateSet('full', 'lite', 'both')][string]$Profile = 'both',
    [ValidateRange(1, 1000)][int]$Runs = 20,
    [ValidateRange(1, 600)][int]$TimeoutSeconds = 15,
    [string]$HomePath,
    [string]$CsvPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-McpResponse($Process, $Clock, [int]$Id, [string]$Method) {
    while ($true) {
        $remaining = $TimeoutSeconds * 1000 - $Clock.ElapsedMilliseconds
        if ($remaining -le 0) { throw "Timeout waiting for $Method." }
        $read = $Process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait([int]$remaining)) { throw "Timeout waiting for $Method." }
        $received = $Clock.Elapsed.TotalMilliseconds
        $line = $read.GetAwaiter().GetResult()
        if ($null -eq $line) { throw "Unexpected EOF waiting for $Method." }
        try { $message = ConvertFrom-Json -InputObject $line -AsHashtable -NoEnumerate }
        catch { throw "Non-JSON stdout waiting for $Method." }
        if ($message -isnot [Collections.IDictionary] -or $message['jsonrpc'] -isnot [string] -or $message.jsonrpc -cne '2.0') {
            throw "Invalid JSON-RPC envelope waiting for $Method."
        }
        if ($message.Contains('method')) {
            if ($message.method -isnot [string] -or -not $message.method -or $message.Contains('result') -or $message.Contains('error')) {
                throw "Invalid server call during $Method."
            }
            if ($message.Contains('id')) {
                if ($message.method -cne 'ping') { throw "Unexpected server request during $Method." }
                $pong = @{ jsonrpc = '2.0'; id = $message.id; result = @{} }
                $Process.StandardInput.WriteLine(($pong | ConvertTo-Json -Compress))
            }
            continue
        }
        if ($message['id'] -isnot [long] -or $message.id -ne $Id -or
            $message.Contains('error') -or $message['result'] -isnot [Collections.IDictionary]) {
            throw "Unexpected response ID or failed $Method."
        }
        return @{ Result = $message.result; Received = $received }
    }
}

function Measure-Handshake($StartInfo, [string]$ToolProfile, [int]$Run) {
    $StartInfo.Environment['ROSLYN_MCP_TOOL_PROFILE'] = $ToolProfile
    $process = $null
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($StartInfo)
        $drain = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $inputStream = $process.StandardInput
        $sent = $clock.Elapsed.TotalMilliseconds
        $inputStream.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"startup-benchmark","version":"1"}}}')
        $init = Read-McpResponse $process $clock 1 'initialize'
        $info = $init.Result.serverInfo
        if ($init.Result.protocolVersion -cne '2025-11-25' -or $info.name -cne 'RoslynMcpServer' -or
            $info.version -isnot [string] -or $info.version -cnotmatch '^\d+\.\d+\.\d+[\w.+-]*$' -or
            $init.Result.capabilities.tools -isnot [Collections.IDictionary] -or
            $init.Result.instructions -isnot [string] -or -not $init.Result.instructions.Contains('find_usages')) {
            throw 'Invalid initialize result, server identity, capabilities or instructions.'
        }

        $inputStream.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
        $listSent = $clock.Elapsed.TotalMilliseconds
        $inputStream.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
        $list = Read-McpResponse $process $clock 2 'tools/list'
        $inputStream.Close()
        $trailing = $process.StandardOutput.ReadToEndAsync()
        $expected = if ($ToolProfile -eq 'full') { 55 } else { 17 }
        $tools = $list.Result.tools
        if ($tools -isnot [array] -or $tools.Count -ne $expected -or $list.Result['nextCursor']) {
            throw "Expected one complete page of $expected tools for $ToolProfile."
        }
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($tool in $tools) {
            if ($tool.name -isnot [string] -or $tool.name -cnotmatch '^[a-z0-9_]+$' -or
                -not $names.Add($tool.name) -or $tool.inputSchema.type -cne 'object') {
                throw 'Duplicate or invalid tool in tools/list.'
            }
        }
        if (-not $names.IsSupersetOf([string[]]@('load_workspace', 'find_usages', 'find_symbol_definition', 'search_code')) -or
            $names.Contains('get_call_graph') -ne ($ToolProfile -eq 'full')) {
            throw "Missing or unexpected tools for $ToolProfile."
        }
        if (-not $process.WaitForExit(5000) -or $process.ExitCode -ne 0) {
            throw 'Server did not exit successfully after EOF.'
        }

        if (-not $drain.Wait(1000) -or -not $trailing.Wait(1000) -or $trailing.Result.Length -gt 0) {
            throw 'Streams did not close cleanly or server emitted unexpected trailing stdout.'
        }

        [pscustomobject]@{
            Profile = $ToolProfile
            Run = $Run
            Version = $info.version
            ProcessId = $process.Id
            Tools = $tools.Count
            LaunchMs = $sent
            InitializeMs = $init.Received - $sent
            ClientGapMs = $listSent - $init.Received
            ListMs = $list.Received - $listSent
            ReadyMs = $list.Received
        }
    }
    finally {
        if ($process) {
            try {
                if (-not $process.HasExited) {
                    $process.Kill($true)
                    if (-not $process.WaitForExit(5000)) { throw 'Server did not exit after Kill.' }
                }
            }
            finally { $process.Dispose() }
        }
    }
}

$binary = Get-Item -LiteralPath $ServerPath
$start = [Diagnostics.ProcessStartInfo]::new()
if ($binary.Extension -eq '.dll') {
    $start.FileName = (Get-Command dotnet -CommandType Application)[0].Source
    $start.ArgumentList.Add($binary.FullName)
}
else { $start.FileName = $binary.FullName }
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
$start.StandardInputEncoding = $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$start.Environment['MCP_LOG_INCOMING_RPC'] = '0'
foreach ($key in 'ROSLYN_MCP_TOOL_GROUPS', 'ROSLYN_MCP_PLUGINS', 'ROSLYN_MCP_WORKSPACE', 'ROSLYN_MCP_LOG_DIR') {
    [void]$start.Environment.Remove($key)
}

$profiles = if ($Profile -eq 'both') { 'full', 'lite' } else { $Profile.ToLowerInvariant() }
$root = if ($HomePath) { $HomePath } else { Join-Path ([IO.Path]::GetTempPath()) ('mcp-startup-' + [guid]::NewGuid()) }
$state = New-Item -ItemType Directory -Path $root
try {
    $start.Environment['ROSLYN_MCP_HOME'] = $start.WorkingDirectory = $state.FullName
    $samples = foreach ($run in 1..$Runs) {
        foreach ($toolProfile in $profiles) {
            Measure-Handshake $start $toolProfile $run
        }
    }
    $metrics = 'LaunchMs', 'InitializeMs', 'ClientGapMs', 'ListMs', 'ReadyMs'
    if ($CsvPath) {
        $samples | ForEach-Object {
            $row = $_.PSObject.Copy()
            foreach ($metric in $metrics) {
                $row.$metric = $row.$metric.ToString('F4', [Globalization.CultureInfo]::InvariantCulture)
            }
            $row
        } | Export-Csv -LiteralPath $CsvPath -NoTypeInformation -NoClobber
    }
    foreach ($toolProfile in $profiles) {
        $rows = @($samples | Where-Object Profile -EQ $toolProfile)
        $summary = [ordered]@{
            Profile = $toolProfile
            Version = $rows[0].Version
            Tools = $rows[0].Tools
            Runs = $rows.Count
            Within2000ms = @($rows | Where-Object ReadyMs -LE 2000).Count
        }
        foreach ($metric in $metrics) {
            $sorted = @($rows.$metric | Sort-Object)
            foreach ($percentile in 50, 95) {
                $rank = [Math]::Ceiling($rows.Count * $percentile / 100)
                $summary["$metric-p$percentile"] = [Math]::Round($sorted[$rank - 1], 2)
            }
        }
        [pscustomobject]$summary
    }
}
finally {
    if (-not $HomePath) { Remove-Item -LiteralPath $state.FullName -Recurse -Force }
}
