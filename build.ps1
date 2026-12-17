[CmdletBinding()]
param(
    [string]$RuntimeVersion = '8.0.34',
    [string]$PackageSource
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\LanBridge\LanBridge.csproj'
$dist = Join-Path $PSScriptRoot 'dist'
$publishArgs = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-o', $dist,
    '-p:PublishSingleFile=true',
    '-p:IncludeAllContentForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:PublishTrimmed=false',
    "-p:RuntimeFrameworkVersion=$RuntimeVersion"
)
if ($PackageSource) { $publishArgs += @('--source', $PackageSource) }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw 'Publishing failed.' }
$exe = Get-Item -LiteralPath (Join-Path $dist 'LanBridge.exe')
Write-Host ('Published {0} ({1:N2} MiB)' -f $exe.FullName, ($exe.Length / 1MB))
Write-Host ('SHA-256: {0}' -f (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash)
