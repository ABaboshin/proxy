param(
    [Parameter(Mandatory = $true)]
    [string] $SingBoxSource
)

$ErrorActionPreference = 'Stop'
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
    & gomobile bind -o $output -target 'android/arm64,android/amd64' -androidapi 23 `
        -trimpath -buildvcs=false -ldflags '-s -w -checklinkname=0 -X github.com/sagernet/sing-box/constant.Version=1.14.9' `
        -tags 'with_gvisor' ./experimental/libbox
    if ($LASTEXITCODE -ne 0) {
        throw 'Could not build libbox.'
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
