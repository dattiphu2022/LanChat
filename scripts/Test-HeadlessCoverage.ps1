[CmdletBinding()]
param(
    [string] $SourceRoot = (Join-Path $PSScriptRoot '..'),
    [ValidateSet(1,2,3,4)] [int] $TestThreads = 1,
    [switch] $ListOnly
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Core' -or -not $IsWindows) { throw 'PowerShell 7 on Windows is required for this net48 profile.' }
$source = (Resolve-Path -LiteralPath $SourceRoot).Path
$approved = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LanChat.Headless.Tests.txt') | Where-Object { $_ -match '^LanChat\.Tests\.[A-Za-z0-9_]+\.[A-Za-z0-9_]+$' })
if ($approved.Count -eq 0) { throw 'The explicit reviewed test allowlist is empty.' }
$filter = ($approved | ForEach-Object { 'FullyQualifiedName=' + $_ }) -join '|'
$roots = @('Directory.Build.props','LanChat.sln','LICENSE','release_note.md','docs/HUONG_DAN_SU_DUNG.md','docs/THIRD-PARTY-NOTICES.txt','src','tests','tools')
if (Test-Path -LiteralPath (Join-Path $source '.git')) {
    $paths = @(& git -C $source -c core.quotepath=false ls-files -- @roots)
    if ($LASTEXITCODE) { throw 'Cannot list versioned source files.' }
    $new = @(& git -C $source -c core.quotepath=false ls-files --others --exclude-standard -- src tests tools)
    if ($LASTEXITCODE) { throw 'Cannot list new test/code files.' }
    $paths += @($new | Where-Object { $_ -match '\.(cs|csproj|sql|resx)$' })
} else {
    # An exported pre-change snapshot is supported. Never copy generated outputs or local settings.
    $paths = @(
        foreach ($root in $roots) {
            $absolute = Join-Path $source $root
            if (Test-Path -LiteralPath $absolute -PathType Leaf) { $root; continue }
            if (!(Test-Path -LiteralPath $absolute -PathType Container)) { continue }
            Get-ChildItem -LiteralPath $absolute -File -Recurse -Force | ForEach-Object { [IO.Path]::GetRelativePath($source, $_.FullName).Replace('\','/') }
        }
    )
}
$paths = @($paths | Where-Object {
    $_ -and $_ -notmatch '(^|/)(bin|obj|TestResults|artifacts|\.git|\.vs|\.codex[^/]*|nul)(/|$)' -and
    $_ -notmatch '(^|/)(cluster\.json|networks\.json|default-network\.json|[^/]+\.local\.(json|props|iss)|[^/]+\.(pfx|pem|key|db|trx))$'
} | Sort-Object -Unique)
$temp = [IO.Path]::GetTempPath()
$rootDir = Join-Path $temp ('LCV-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
$tree = Join-Path $rootDir 's'
$state = Join-Path $rootDir 't'
$out = Join-Path $rootDir 'r'
New-Item -ItemType Directory -Path $tree,$state,$out | Out-Null
Write-Output ('Coverage workspace (retained for logs): ' + $rootDir)
$prefix = $source.TrimEnd('\') + '\'
$manifest = foreach ($relative in $paths) {
    $from = [IO.Path]::GetFullPath((Join-Path $source $relative))
    if (!$from.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw "Path escapes the source root: $relative" }
    if (!(Test-Path -LiteralPath $from -PathType Leaf)) { continue } # deleted worktree file
    $item = Get-Item -LiteralPath $from
    for ($dir = $item.Directory; $null -ne $dir -and $dir.FullName.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase); $dir = $dir.Parent) {
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked source directory is not allowed: $relative" }
    }
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked source file is not allowed: $relative" }
    $target = Join-Path $tree $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Copy-Item -LiteralPath $from -Destination $target
    (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash + ' ' + $relative
}
[IO.File]::WriteAllLines((Join-Path $out 'source-sha256.txt'), [string[]]$manifest)
[IO.File]::WriteAllLines((Join-Path $out 'approved-methods.txt'), [string[]]$approved)
function Replace-LiteralOnce([string] $relative,[string] $needle,[string] $replacement) {
  $p=Join-Path $tree $relative
  $old=[IO.File]::ReadAllText($p)
  if($old.Contains($replacement)){return}
  if([regex]::Matches($old,[regex]::Escape($needle)).Count -ne 1){throw "Isolation anchor missing or ambiguous: $relative"}
  [IO.File]::WriteAllText($p,$old.Replace($needle,$replacement))
}
Replace-LiteralOnce 'src/LanChat.Infrastructure/Networking.cs' 'new TcpListener(IPAddress.Any, options.ServicePort)' 'new TcpListener(IPAddress.Loopback, options.ServicePort)'
Replace-LiteralOnce 'src/LanChat.Infrastructure/DiscoverySockets.cs' '_udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));' '_udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));'
Replace-LiteralOnce 'src/LanChat.Infrastructure/BackgroundServices.cs' '.Append(new IPEndPoint(IPAddress.Broadcast, options.DiscoveryPort))' '.Where(target => IPAddress.IsLoopback(target.Address))'
Replace-LiteralOnce 'src/LanChat.Infrastructure/DiscoverySockets.cs' '_udp.SendAsync(data, data.Length, target);' 'IPAddress.IsLoopback(target.Address) ? _udp.SendAsync(data, data.Length, target) : Task.FromException<int>(new SocketException((int)SocketError.NetworkUnreachable));'
Replace-LiteralOnce 'src/LanChat.Infrastructure/FrameworkIO.cs' 'try { await client.ConnectAsync(address, port).ConfigureAwait(false); }' 'try { if (!IPAddress.IsLoopback(address)) throw new SocketException((int)SocketError.NetworkUnreachable); await client.ConnectAsync(address, port).ConfigureAwait(false); }'

$fixture = Join-Path $tree 'tests/LanChat.Tests/NodeFixture.cs'
if (!(Select-String -LiteralPath $fixture -SimpleMatch 'LANCHAT_HEADLESS_ISOLATED' -Quiet)) {
    throw 'Missing loopback-only test fixture. For an older comparison use the identical audited NodeFixture.cs in the exported snapshot.'
}
$project = Join-Path $tree 'tests/LanChat.Tests/LanChat.Tests.csproj'
$projectText = [IO.File]::ReadAllText($project)
if ($projectText -notmatch 'Include="coverlet.collector"') {
    Replace-LiteralOnce 'tests/LanChat.Tests/LanChat.Tests.csproj' '<PackageReference Include="Microsoft.NET.Test.Sdk"' '<PackageReference Include="coverlet.collector" Version="6.0.4" PrivateAssets="all" /><PackageReference Include="Microsoft.NET.Test.Sdk"'
} elseif ($projectText -notmatch 'Include="coverlet.collector"\s+Version="6\.0\.4"') {
    throw 'The comparison profile requires Coverlet collector 6.0.4.'
}
Replace-LiteralOnce 'tests/LanChat.Tests/LanChat.Tests.csproj' '</Project>' '<ItemGroup><None Update="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup></Project>'
$configuration = [ordered]@{maxParallelThreads=$TestThreads;parallelAlgorithm='conservative';parallelizeTestCollections=($TestThreads -gt 1)}
$configuration | ConvertTo-Json | Set-Content -LiteralPath (Join-Path (Split-Path -Parent $project) 'xunit.runner.json') -Encoding utf8
$settings = Join-Path $out 'coverage.runsettings'
[IO.File]::WriteAllText($settings,@'
<RunSettings>
 <RunConfiguration><TargetPlatform>x64</TargetPlatform><MaxCpuCount>1</MaxCpuCount></RunConfiguration>
 <DataCollectionRunSettings><DataCollectors><DataCollector friendlyName="XPlat Code Coverage"><Configuration>
   <Format>cobertura,json</Format><Include>[LanChat.Domain]*,[LanChat.Application]*,[LanChat.Infrastructure]*,[LanChat.WinForms]*,[LanChat.Signing]*</Include>
   <IncludeTestAssembly>false</IncludeTestAssembly><DeterministicReport>true</DeterministicReport>
 </Configuration></DataCollector></DataCollectors></DataCollectionRunSettings>
</RunSettings>
'@)
$cache = Join-Path $env:USERPROFILE '.nuget/packages'
if (!(Test-Path -LiteralPath (Join-Path $cache 'coverlet.collector/6.0.4') -PathType Container)) {
    throw 'Coverlet 6.0.4 is not in the local NuGet package cache. This runner does not access the internet.'
}
$overrides = @{TEMP=$state;TMP=$state;LANCHAT_HEADLESS_ISOLATED='1';DOTNET_CLI_TELEMETRY_OPTOUT='1';DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';DOTNET_GENERATE_ASPNET_CERTIFICATE='false'}
$saved = @{}
Push-Location -LiteralPath $tree
try {
    foreach ($key in $overrides.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $overrides[$key])
    }
    & dotnet restore $project --source $cache -p:NuGetAudit=false -v quiet
    if ($LASTEXITCODE) { throw 'Offline package restore failed.' }
    & dotnet build $project -c Release --no-restore -p:LanChatDevelopmentSigning=false -p:BuildInstaller=false -v minimal
    if ($LASTEXITCODE) { throw 'The isolated Release build failed.' }

    # Discovery only: lists all rows without instantiating or executing test methods.
    & dotnet test $project -c Release --no-build --no-restore --list-tests |
        Set-Content -LiteralPath (Join-Path $out 'discovered.txt') -Encoding utf8
    if ($LASTEXITCODE) { throw 'Test discovery failed.' }
    if ($ListOnly) { return }

    & dotnet test $project -c Release --no-build --no-restore --settings $settings --collect 'XPlat Code Coverage' --filter $filter --results-directory $out --logger 'trx;LogFileName=Headless.trx' --logger 'console;verbosity=normal' -v minimal
    $testExit = $LASTEXITCODE
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    Pop-Location
}
& (Join-Path $PSScriptRoot 'Read-HeadlessCoverage.ps1') -ResultsPath $out
[xml] $trx = Get-Content -LiteralPath (Join-Path $out 'Headless.trx') -Raw
$trx.TestRun.ResultSummary.Counters | Select-Object total,executed,passed,failed,notExecuted | Format-Table -AutoSize
if ($testExit) { throw "The headless suite returned exit $testExit. Evidence: $out" }
