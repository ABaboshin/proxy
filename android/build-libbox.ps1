param(
    [string] $SingBoxSource
)

$ErrorActionPreference = 'Stop'
$properties = @{}
$localProperties = Join-Path $PSScriptRoot 'local.properties'
if (Test-Path -LiteralPath $localProperties) {
    foreach ($line in [IO.File]::ReadAllLines($localProperties)) {
        $line = $line.Trim()
        if (-not $line -or $line.StartsWith('#') -or $line.StartsWith('!')) { continue }
        $parts = $line -split '=', 2
        if ($parts.Count -ne 2) { throw 'Expected key=value entries in android\local.properties.' }
        $properties[$parts[0].Trim()] = $parts[1].Trim().Replace('\:', ':').Replace('\\', '\')
    }
}
$environmentKeys = @{
    'sdk.dir' = @('ANDROID_HOME', 'ANDROID_SDK_ROOT')
    'java.home' = @('JAVA_HOME')
    'ndk.dir' = @('ANDROID_NDK_HOME', 'ANDROID_NDK_ROOT')
    'go.path' = @('GOPATH')
    'go.cache' = @('GOCACHE')
}
foreach ($key in $environmentKeys.Keys) {
    if ($properties.ContainsKey($key)) {
        if (-not (Test-Path -LiteralPath $properties[$key] -PathType Container)) {
            throw "The local.properties directory for $key does not exist."
        }
        foreach ($name in $environmentKeys[$key]) {
            [Environment]::SetEnvironmentVariable($name, $properties[$key], 'Process')
        }
    }
}
if ($env:JAVA_HOME) { $env:PATH = (Join-Path $env:JAVA_HOME 'bin') + ';' + $env:PATH }
if ($properties.ContainsKey('go.path')) { $env:PATH = (Join-Path $env:GOPATH 'bin') + ';' + $env:PATH }
if ([string]::IsNullOrWhiteSpace($SingBoxSource)) { $SingBoxSource = $properties['singbox.source'] }
if ([string]::IsNullOrWhiteSpace($SingBoxSource)) {
    throw 'Set singbox.source in android\local.properties or pass -SingBoxSource.'
}
foreach ($tool in @('go', 'gomobile', 'gobind', 'javac')) {
    if (-not (Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "Required build tool not found: $tool. Check android\local.properties and PATH."
    }
}
$expectedCommit = '45705f2fd5aaece9b64ee55802b5ec04e658c6a0'
$source = (Resolve-Path -LiteralPath $SingBoxSource).Path
$outputDirectory = Join-Path $PSScriptRoot 'app\libs'
$output = Join-Path $outputDirectory 'libbox.aar'

Push-Location $source
try {
    $commit = & git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $commit -ne $expectedCommit) {
        throw 'Expected the pinned sing-box 1.14.9 source commit.'
    }
    $changes = & git status --porcelain --untracked-files=no
    if ($LASTEXITCODE -ne 0 -or $changes) {
        throw 'The sing-box source must have no tracked modifications.'
    }
    New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = (Get-Command gomobile -CommandType Application).Source
    $start.WorkingDirectory = $source
    $start.UseShellExecute = $false
    $start.Arguments = 'bind -o "{0}" -target android/arm64,android/amd64 -androidapi 23 -trimpath -buildvcs=false -ldflags "-s -w -checklinkname=0 -X github.com/sagernet/sing-box/constant.Version=1.14.9" -tags with_gvisor ./experimental/libbox' -f $output
    # gomobile rejects Windows' hidden drive-directory variables when merging environments.
    $start.EnvironmentVariables.Clear()
    foreach ($entry in [Environment]::GetEnvironmentVariables('Process').GetEnumerator()) {
        if (-not ([string]$entry.Key).StartsWith('=')) {
            $start.EnvironmentVariables[$entry.Key] = $entry.Value
        }
    }
    Write-Host 'Starting gomobile without inherited Windows drive-directory entries.'
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $start
    try {
        if (-not $process.Start()) { throw 'Could not start gomobile.' }
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw "Could not build libbox (gomobile exit code $($process.ExitCode))."
        }
    } finally {
        $process.Dispose()
    }
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $outputDirectory 'sing-box.LICENSE') -Force
    $gplLicense = Join-Path $outputDirectory 'GPL-3.0.txt'
    $gplHash = '3972DC9744F6499F0F9B2DBF76696F2AE7AD8AF9B23DDE66D6AF86C9DFB36986'
    if (-not (Test-Path -LiteralPath $gplLicense) -or (Get-FileHash -LiteralPath $gplLicense -Algorithm SHA256).Hash -ne $gplHash) {
        & curl.exe --fail --location --silent --show-error --output $gplLicense 'https://www.gnu.org/licenses/gpl-3.0.txt'
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $gplLicense -Algorithm SHA256).Hash -ne $gplHash) {
            throw 'Could not download and verify the GPL license text.'
        }
    }
} finally {
    Pop-Location
}
