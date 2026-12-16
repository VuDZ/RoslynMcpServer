# Create a disposable solution with many small files, including mixed encodings and line endings.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Destination,

    [ValidateRange(1, 1000)]
    [int] $Projects = 140,

    [ValidateRange(16, 100000)]
    [int] $Files = 16000
)

$ErrorActionPreference = 'Stop'
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if ((Test-Path -LiteralPath $root) -or $Projects -gt $Files) {
    throw 'Choose a new directory and at least one file per project.'
}

[void] [IO.Directory]::CreateDirectory($root)
$utf8 = [Text.UTF8Encoding]::new($false)
$utf8Bom = [Text.UTF8Encoding]::new($true)
$projectXml = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
'@
$manifest = [Text.StringBuilder]::new()
[void] $manifest.AppendLine('<Solution>')
$folders = for ($p = 1; $p -le $Projects; $p++) {
    $project = 'Project{0:D4}' -f $p
    $folder = [IO.Directory]::CreateDirectory([IO.Path]::Combine($root, $project)).FullName
    [void] $manifest.AppendLine('  <Project Path="{0}/{0}.csproj" />' -f $project)
    [IO.File]::WriteAllText([IO.Path]::Combine($folder, "$project.csproj"), $projectXml, $utf8)
    $folder
}
[void] $manifest.AppendLine('</Solution>')
[IO.File]::WriteAllText([IO.Path]::Combine($root, 'Sample.slnx'), $manifest.ToString(), $utf8)

$method = @'
    public int EvaluateMETHOD(int input, int limit)
    {
        int result = input + METHOD;
        if (result > limit)
        {
            return limit;
        }

        for (int step = 0; step < METHOD; step++)
        {
            result = (result + step) % (limit + 1);
            result += (step & 1) + limit / 2;
            result ^= step + METHOD;
        }

        return result + input;
    }

'@
$methods = for ($m = 1; $m -le 6; $m++) { $method.Replace('METHOD', "$m") }
$limits = @(
    'MaximumConcurrentRequests', 'MinimumDeliveryLatency', 'UploadRetryLimit',
    'BatchFlushIntervalSeconds', 'AllowedClockSkewSeconds', 'ValidationWindowSize',
    'WorkerPoolCapacity', 'MinimumConnectionTimeout', 'DefaultCacheLifetime',
    'MaximumPacketLength', 'ResponseBufferCapacity', 'PendingMessageLimit',
    'RecoveryTimeoutSeconds', 'CompressionLevel', 'RecordsPerPartition',
    'InitialSequenceNumber', 'LoadBalancingWeight', 'QueueHighWatermark',
    'HeartbeatFrequency', 'SnapshotRefreshPeriod', 'AuthenticationRetryLimit',
    'MonitorSamplingDelay', 'CleanupCycleInterval', 'PreferredChunkSize',
    'MinimumCheckpointInterval', 'MaximumOutstandingWrites'
)
$fields = for ($k = 0; $k -lt $limits.Count; $k++) { "    private const int $($limits[$k]) = $k;" }
$body = (($fields + $methods) -join "`n").Replace("`r", '')
$marker = [string][char]0x041A + [char]0x041E + [char]0x0422
$folders = @($folders)
for ($id = 1; $id -le $Files; $id++) {
    $name = if ($id -eq 1) { 'SampleIdentifier' } else { 'Record{0:D6}' -f $id }
    $folder = $folders[($id - 1) % $Projects]
    $source = "namespace Synthetic;`n`npublic sealed class $name`n{`n$body`n}`n"
    if ($id % 16 -eq 0) { $source += "// $marker`n" }
    $encoding = if ($id % 256 -eq 0) { [Text.Encoding]::Unicode } elseif ($id % 17 -eq 0) { $utf8Bom } else { $utf8 }
    if ($id % 3 -eq 0) { $source = $source.Replace("`n", "`r`n") }
    if ($id % 31 -eq 1) { $source = $source.TrimEnd() }
    [IO.File]::WriteAllText([IO.Path]::Combine($folder, "$name.cs"), $source, $encoding)
}
Write-Output "Expected projects=$Projects unique files=$Files non-ASCII files=$([Math]::Floor($Files / 16))"
