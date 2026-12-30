param(
    [string]$ConfigurationFile = (Join-Path $PSScriptRoot 'connection.json'),
    [string]$OutputPath,
    [switch]$ConfigurationOnly
)

if ($ConfigurationOnly) {
    $updaterParameters = @{ ConfigurationFile = $ConfigurationFile }
    if ($PSBoundParameters.ContainsKey('OutputPath')) { $updaterParameters.OutputPath = $OutputPath }
    & (Join-Path $PSScriptRoot 'build-configuration.ps1') @updaterParameters
    return
}

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$configuration = (Resolve-Path -LiteralPath $ConfigurationFile).Path
$artifactDirectory = Join-Path $root 'artifacts'
$downloads = Join-Path $artifactDirectory 'downloads'
$work = Join-Path (Join-Path $artifactDirectory 'work') ([Guid]::NewGuid().ToString('N'))

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE." }
}

function Update-PatchVersion([string]$ProjectPath) {
    $project = [IO.File]::ReadAllText($ProjectPath)
    $versions = [regex]::Matches($project, '<Version>\s*(?<version>\d+\.\d+\.\d+)\s*</Version>')
    if ($versions.Count -ne 1) {
        throw 'The service project must define exactly one major.minor.patch Version.'
    }
    $match = $versions[0].Groups['version']
    $previous = [Version]::Parse($match.Value)
    if ($previous.Major -gt 255 -or $previous.Minor -gt 255 -or $previous.Build -ge 65535) {
        throw 'The next version would exceed Windows Installer version limits (255.255.65535).'
    }
    $next = '{0}.{1}.{2}' -f $previous.Major, $previous.Minor, ($previous.Build + 1)
    $updated = $project.Remove($match.Index, $match.Length).Insert($match.Index, $next)
    [IO.File]::WriteAllText($ProjectPath, $updated, (New-Object Text.UTF8Encoding($false)))
    return $next
}

function Get-VerifiedArchive([string]$Name, [string]$Url, [string]$Sha256) {
    $path = Join-Path $downloads $Name
    if (-not (Test-Path -LiteralPath $path)) {
        $partial = "$path.partial"
        try {
            Invoke-WebRequest -Uri $Url -OutFile $partial -UseBasicParsing
            if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $Sha256) {
                throw "Checksum mismatch for $Name."
            }
            Move-Item -LiteralPath $partial -Destination $path
        }
        finally {
            if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
        }
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Sha256) {
        throw "Checksum mismatch for cached $Name. Remove that exact archive and retry."
    }
    return $path
}

$version = Update-PatchVersion (Join-Path $root 'src\Proxy.Service\Proxy.Service.csproj')
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $artifactDirectory "proxy.$version.msi"
}
$output = [IO.Path]::GetFullPath($OutputPath)
Write-Host "Building Proxy $version"
New-Item -ItemType Directory -Force -Path $downloads, $work, (Split-Path -Parent $output) | Out-Null
try {
    Push-Location $root
    try {
        Invoke-Dotnet tool restore
        $utilExtension = 'WixToolset.Util.wixext/5.0.2'
        Invoke-Dotnet tool run wix extension add $utilExtension
        $service = Join-Path $work 'service'
        $tray = Join-Path $work 'tray'
        Invoke-Dotnet publish 'src\Proxy.Service\Proxy.Service.csproj' -c Release -r win-x64 --self-contained true -o $service
        Invoke-Dotnet publish 'src\Proxy.ConsoleSignal\Proxy.ConsoleSignal.csproj' -c Release -r win-x64 --self-contained true -o $service
        Invoke-Dotnet publish 'src\Proxy.Tray\Proxy.Tray.csproj' -c Release -r win-x64 --self-contained true -o $tray
        $configurationSnapshot = Join-Path $work 'connection.json'
        Copy-Item -LiteralPath $configuration -Destination $configurationSnapshot
        $validation = Start-Process -FilePath (Join-Path $tray 'Proxy.Tray.exe') -ArgumentList @('--validate-config', "`"$configurationSnapshot`"") -Wait -PassThru
        if ($validation.ExitCode -ne 0) { throw 'The connection configuration is invalid.' }
        Copy-Item -LiteralPath $configurationSnapshot -Destination (Join-Path $tray 'connection.json')

        $singBox = Get-VerifiedArchive 'sing-box-1.14.9-windows-amd64.zip' `
            'https://github.com/SagerNet/sing-box/releases/download/v1.14.9/sing-box-1.14.9-windows-amd64.zip' `
            '51FE912F6B357ACA1863A747E9E521603C922FDC1557EECBEF5F1271186C76F1'
        $wintun = Get-VerifiedArchive 'wintun-0.14.1.zip' `
            'https://www.wintun.net/builds/wintun-0.14.1.zip' `
            '07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51'
        $gpl = Get-VerifiedArchive 'gpl-3.0.txt' `
            'https://www.gnu.org/licenses/gpl-3.0.txt' `
            '3972DC9744F6499F0F9B2DBF76696F2AE7AD8AF9B23DDE66D6AF86C9DFB36986'
        $sshLicense = Get-VerifiedArchive 'sshnet-license-2026.0.1.txt' `
            'https://raw.githubusercontent.com/sshnet/SSH.NET/2026.0.1/LICENSE' `
            '84C79A38515DE2833A7C353395E04056C0CBD77545D450FE216D569E1570B78E'
        $wixLicense = Get-VerifiedArchive 'wix-5.0.2-LICENSE.txt' `
            'https://raw.githubusercontent.com/wixtoolset/wix/v5.0.2/LICENSE.TXT' `
            'DFDF2048787635215A6BAF3B9D461DEE89A2904D246787258A44F072A98D4786'
        $wixSource = Get-VerifiedArchive 'wix-5.0.2-source.zip' `
            'https://codeload.github.com/wixtoolset/wix/zip/refs/tags/v5.0.2' `
            '82A2297BE4FAC7E5CA771DAF9B10B1719CCA896045AB1510CF769CC333F48034'
        $ultraVnc = Get-VerifiedArchive 'UltraVNC_1832.zip' `
            'https://uvnc.eu/download/1800/UltraVNC_1832.zip' `
            '8984E920169238DE2A878CA3AF71B7B8AC4FEB3BBE295916DCD3FF1219456AAD'
        $ultraVncSource = Get-VerifiedArchive 'UltraVNC-1.8.3.2-source.zip' `
            'https://codeload.github.com/ultravnc/UltraVNC/zip/c757708e83b6c8249a1cdc9b9c0427c4e72f1c21' `
            'F6C0B6D86566EAB8CB6AF1B74DC3F0856E303C98ACA09E16FFD049E7A09DB329'
        $unpacked = Join-Path $work 'archives'
        Expand-Archive -LiteralPath $singBox -DestinationPath $unpacked
        Expand-Archive -LiteralPath $wintun -DestinationPath $unpacked
        $vncUnpacked = Join-Path $unpacked 'ultravnc'
        Expand-Archive -LiteralPath $ultraVnc -DestinationPath $vncUnpacked
        $vncDirectory = Join-Path $tray 'vnc'
        New-Item -ItemType Directory -Path $vncDirectory | Out-Null
        foreach ($binary in @('winvnc.exe', 'vncviewer.exe', 'vnchooks.dll', 'ddengine64.dll')) {
            Copy-Item -LiteralPath (Join-Path $vncUnpacked "x64\$binary") -Destination $vncDirectory
        }
        $singRoot = Join-Path $unpacked 'sing-box-1.14.9-windows-amd64'
        $wintunRoot = Join-Path $unpacked 'wintun'
        Copy-Item -LiteralPath (Join-Path $singRoot 'sing-box.exe') -Destination $service
        Copy-Item -LiteralPath (Join-Path $wintunRoot 'bin\amd64\wintun.dll') -Destination $service
        $licenses = Join-Path $service 'licenses'
        New-Item -ItemType Directory -Force -Path $licenses | Out-Null
        Copy-Item -LiteralPath (Join-Path $singRoot 'LICENSE') -Destination (Join-Path $licenses 'sing-box-LICENSE.txt')
        Copy-Item -LiteralPath (Join-Path $wintunRoot 'LICENSE.txt') -Destination (Join-Path $licenses 'wintun-LICENSE.txt')
        Copy-Item -LiteralPath $gpl -Destination (Join-Path $licenses 'GPL-3.0.txt')
        Copy-Item -LiteralPath $sshLicense -Destination (Join-Path $licenses 'SSH.NET-LICENSE.txt')
        Copy-Item -LiteralPath $wixLicense -Destination (Join-Path $licenses 'WiX-LICENSE.txt')
        Copy-Item -LiteralPath $wixSource -Destination (Join-Path $licenses 'WiX-5.0.2-source.zip')
        Copy-Item -LiteralPath $gpl -Destination (Join-Path $licenses 'UltraVNC-LICENSE.txt')
        Copy-Item -LiteralPath $ultraVncSource -Destination (Join-Path $licenses 'UltraVNC-1.8.3.2-source.zip')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') -Destination $licenses

        $assets = Get-Content -LiteralPath (Join-Path $root 'src\Proxy.Tray\obj\project.assets.json') -Raw | ConvertFrom-Json
        $packageRoot = @($assets.packageFolders.PSObject.Properties)[0].Name
        $serviceRuntime = Get-Content -LiteralPath (Join-Path $service 'Proxy.Service.runtimeconfig.json') -Raw | ConvertFrom-Json
        $trayRuntime = Get-Content -LiteralPath (Join-Path $tray 'Proxy.Tray.runtimeconfig.json') -Raw | ConvertFrom-Json
        $coreVersion = @($serviceRuntime.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' })[0].version
        $desktopVersion = @($trayRuntime.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' })[0].version
        $corePack = Join-Path $packageRoot "microsoft.netcore.app.runtime.win-x64\$coreVersion"
        $desktopPack = Join-Path $packageRoot "microsoft.windowsdesktop.app.runtime.win-x64\$desktopVersion"
        Copy-Item -LiteralPath (Join-Path $corePack 'LICENSE.TXT') -Destination (Join-Path $licenses 'dotnet-LICENSE.txt')
        Copy-Item -LiteralPath (Join-Path $corePack 'THIRD-PARTY-NOTICES.TXT') -Destination (Join-Path $licenses 'dotnet-THIRD-PARTY-NOTICES.txt')
        Copy-Item -LiteralPath (Join-Path $desktopPack 'LICENSE') -Destination (Join-Path $licenses 'dotnet-desktop-LICENSE.txt')
        $bouncy = @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'BouncyCastle.Cryptography/*' })
        if ($bouncy.Count -ne 1) { throw 'Could not identify the Bouncy Castle version.' }
        $bouncyVersion = $bouncy[0].Split('/')[1]
        Copy-Item -LiteralPath (Join-Path $packageRoot "bouncycastle.cryptography\$bouncyVersion\LICENSE.md") -Destination (Join-Path $licenses 'BouncyCastle-LICENSE.md')

        foreach ($package in $assets.libraries.PSObject.Properties) {
            if ($package.Value.type -ne 'package') { continue }
            $parts = $package.Name.Split('/')
            $packageDirectory = Join-Path $packageRoot "$($parts[0].ToLowerInvariant())\$($parts[1].ToLowerInvariant())"
            foreach ($notice in @('LICENSE', 'LICENSE.txt', 'LICENSE.md', 'THIRD-PARTY-NOTICES.TXT')) {
                $noticePath = Join-Path $packageDirectory $notice
                if (Test-Path -LiteralPath $noticePath -PathType Leaf) {
                    $targetDirectory = Join-Path $licenses "packages\$($parts[0])-$($parts[1])"
                    New-Item -ItemType Directory -Force -Path $targetDirectory | Out-Null
                    Copy-Item -LiteralPath $noticePath -Destination $targetDirectory -Force
                }
            }
        }

        $stagedMsi = Join-Path $work "proxy.$version.msi"
        Invoke-Dotnet tool run wix build 'packaging\Proxy.wxs' -arch x64 -ext $utilExtension `
            -d "ServiceDir=$service" -d "TrayDir=$tray" -d "ProductVersion=$version" -pdbtype none -o $stagedMsi
        Move-Item -LiteralPath $stagedMsi -Destination $output -Force
        Write-Host "MSI created: $output"
        & (Join-Path $PSScriptRoot 'build-configuration.ps1') -ConfigurationFile $configurationSnapshot `
            -OutputPath (Join-Path (Split-Path -Parent $output) 'Proxy.Configuration.exe') `
            -ValidatorPath (Join-Path $tray 'Proxy.Tray.exe')
    }
    finally { Pop-Location }
}
finally {
    if (Test-Path -LiteralPath $work) {
        $resolvedWork = (Resolve-Path -LiteralPath $work).Path
        Remove-Item -LiteralPath $resolvedWork -Recurse
    }
}
