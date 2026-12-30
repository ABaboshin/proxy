param(
    [string]$ConfigurationFile = (Join-Path $PSScriptRoot 'connection.json'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\artifacts\Proxy.Configuration.exe'),
    [string]$ValidatorPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$configuration = (Resolve-Path -LiteralPath $ConfigurationFile).Path
$output = [IO.Path]::GetFullPath($OutputPath)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework 4.x C# compiler is required.'
}
$work = Join-Path (Join-Path $root 'artifacts\work') ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work, (Split-Path -Parent $output) | Out-Null
try {
    $snapshot = Join-Path $work 'connection.json'
    Copy-Item -LiteralPath $configuration -Destination $snapshot
    if ([string]::IsNullOrWhiteSpace($ValidatorPath)) {
        $validatorDirectory = Join-Path $work 'validator'
        & dotnet build (Join-Path $root 'src\Proxy.Tray\Proxy.Tray.csproj') -c Release -o $validatorDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Could not build the configuration validator.' }
        $ValidatorPath = Join-Path $validatorDirectory 'Proxy.Tray.exe'
    }
    $validation = Start-Process -FilePath $ValidatorPath -ArgumentList @('--validate-config', "`"$snapshot`"") -Wait -PassThru
    if ($validation.ExitCode -ne 0) { throw 'The connection configuration is invalid.' }
    $source = Join-Path $PSScriptRoot 'ConfigurationUpdater'
    $staged = Join-Path $work 'Proxy.Configuration.exe'
    & $compiler /nologo /target:winexe /platform:x64 /optimize+ /utf8output /codepage:65001 `
        "/out:$staged" "/win32manifest:$(Join-Path $source 'app.manifest')" `
        "/resource:$snapshot,connection.json" /reference:System.Windows.Forms.dll `
        (Join-Path $source 'Program.cs') (Join-Path $source 'ConfigurationUpdate.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the configuration updater.' }
    Move-Item -LiteralPath $staged -Destination $output -Force
    Write-Host "Configuration updater created: $output ($((Get-Item -LiteralPath $output).Length) bytes)"
}
finally {
    if (Test-Path -LiteralPath $work) {
        $resolvedWork = (Resolve-Path -LiteralPath $work).Path
        Remove-Item -LiteralPath $resolvedWork -Recurse
    }
}
