# Generate a disposable, deterministic solution. No builds, restores or edits to an existing directory.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Destination,

    [ValidateRange(1, 2000)]
    [int] $Projects = 160
)

$ErrorActionPreference = 'Stop'
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $root) {
    throw 'Choose a destination that does not exist.'
}

$solution = [IO.Directory]::CreateDirectory([IO.Path]::Combine($root, 'App')).FullName
[IO.File]::WriteAllText([IO.Path]::Combine($root, 'Shared.cs'), ('// SharedMarker ' + [char]0x041A + [char]0x041E + [char]0x0422))
[IO.File]::WriteAllText([IO.Path]::Combine($root, 'Net10.cs'), '// OnlyNetTen')
[IO.File]::WriteAllText([IO.Path]::Combine($root, 'Net11.cs'), '// OnlyNetEleven')
[IO.File]::WriteAllText([IO.Path]::Combine($root, 'X64.cs'), '// OnlyX64')
$projectXml = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
  </PropertyGroup>
  <ItemGroup>
    <Compile Remove="Excluded.cs" />
    <Compile Condition="'$(Platform)' == 'x64'" Include="../../X64.cs" Link="X64.cs" />
    <Compile Include="../../Shared.cs" Link="Shared.cs" />
    <Compile Condition="'$(TargetFramework)' == 'net10.0'" Include="../../Net10.cs" Link="Net10.cs" />
    <Compile Condition="'$(TargetFramework)' == 'net11.0'" Include="../../Net11.cs" Link="Net11.cs" />
  </ItemGroup>
</Project>
'@

$manifest = [Text.StringBuilder]::new()
[void] $manifest.AppendLine('<Solution>')
for ($i = 1; $i -le $Projects; $i++) {
    $project = 'Project{0:D4}' -f $i
    $folder = [IO.Directory]::CreateDirectory([IO.Path]::Combine($solution, $project)).FullName
    [void] $manifest.AppendLine('  <Project Path="{0}/{0}.csproj" />' -f $project)
    [IO.File]::WriteAllText([IO.Path]::Combine($folder, "$project.csproj"), $projectXml)
    [IO.File]::WriteAllText([IO.Path]::Combine($folder, 'Excluded.cs'), '// ExcludedMarker')
    for ($j = 1; $j -le 8; $j++) {
        $type = "Sample$($project)Item$j"
        $body = [Text.StringBuilder]::new()
        [void] $body.AppendLine("namespace $project;")
        [void] $body.AppendLine("public sealed class $type")
        [void] $body.AppendLine('{')
        for ($k = 1; $k -le 96; $k++) {
            [void] $body.AppendLine("    public int Value$k => $k;")
        }
        [void] $body.AppendLine('}')
        [IO.File]::WriteAllText([IO.Path]::Combine($folder, "$type.cs"), $body.ToString())
    }
}

[void] $manifest.AppendLine('</Solution>')
$file = [IO.Path]::Combine($solution, 'Sample.slnx')
[IO.File]::WriteAllText($file, $manifest.ToString())
Write-Output $file
Write-Output "Expected projects=$Projects evaluations=$($Projects * 3) Compile items=$($Projects * 20) unique files=$($Projects * 8 + 3)"


# The default platform of this solution is invalid for Release. The probe must still find OnlyX64.
$mixed = @'
Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 17
Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Project0001", "Project0001\Project0001.csproj", "{00000000-0000-0000-0000-000000000001}"
EndProject
Global
    GlobalSection(SolutionConfigurationPlatforms) = preSolution
        Debug|Any CPU = Debug|Any CPU
        Release|x64 = Release|x64
    EndGlobalSection
    GlobalSection(ProjectConfigurationPlatforms) = postSolution
        {00000000-0000-0000-0000-000000000001}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
        {00000000-0000-0000-0000-000000000001}.Debug|Any CPU.Build.0 = Debug|Any CPU
        {00000000-0000-0000-0000-000000000001}.Release|x64.ActiveCfg = Release|x64
        {00000000-0000-0000-0000-000000000001}.Release|x64.Build.0 = Release|x64
    EndGlobalSection
EndGlobal
'@
[IO.File]::WriteAllText([IO.Path]::Combine($solution, 'Mixed.sln'), $mixed)
