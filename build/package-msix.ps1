#Requires -Version 7
<#
.SYNOPSIS
  Builds the Microsoft Store package (MSIX, x64) of LogLens Studio.
.DESCRIPTION
  build/package-msix.ps1 -Version 1.1.3

  Output: artifacts/store-VERSION/ with the .msix, the Store logo and the unpacked package (package/).
  The identity comes from assets/windows/store-identity.json (Partner Center > Product management >
  Product identity). While it is empty, the package gets a test identity and "-TEST" in its name: it can be
  tried on this computer, but not submitted.
  The package is not signed: the Store signs it.
.PARAMETER Dotnet
  The dotnet program to use (default: the one on the PATH).
#>
param(
  [Parameter(Mandatory)][ValidatePattern('^[1-9]\d*\.\d+\.\d+$')][string]$Version,
  [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path $PSScriptRoot
$out = Join-Path $root "artifacts/store-$Version"
$package = Join-Path $out 'package'
$images = Join-Path $package 'Images'
$buildToolsVersion = '10.0.26100.1742'

function Invoke-Native([string]$Program, [string[]]$Arguments) {
  $output = & $Program @Arguments 2>&1
  if ($LASTEXITCODE -ne 0) {
    $output | Out-Host
    throw "$(Split-Path $Program -Leaf) failed with exit code $LASTEXITCODE."
  }
}

# The folder of makeappx and makepri: the Windows SDK, else Microsoft's NuGet package (downloaded once).
function Get-SdkTools {
  $find = { param($pattern) Get-ChildItem $pattern -ErrorAction Ignore |
      Where-Object { Test-Path (Join-Path $_.DirectoryName 'makepri.exe') } |
      Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1 }
  $tool = & $find "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\makeappx.exe"
  if (-not $tool) {
    $dir = Join-Path $root "artifacts/tools/sdk-buildtools-$buildToolsVersion"
    if (-not (Test-Path $dir)) {
      $id = 'microsoft.windows.sdk.buildtools'
      $zip = Join-Path ([IO.Path]::GetTempPath()) "$id.$([guid]::NewGuid()).zip"
      Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$id/$buildToolsVersion/$id.$buildToolsVersion.nupkg" -OutFile $zip
      Expand-Archive $zip $dir
      Remove-Item $zip
    }
    $tool = & $find "$dir\bin\10.*\x64\makeappx.exe"
  }
  if (-not $tool) { throw 'makeappx.exe not found.' }
  foreach ($name in 'makeappx.exe', 'makepri.exe') {
    $signature = Get-AuthenticodeSignature (Join-Path $tool.DirectoryName $name)
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
      throw "$name is not signed by Microsoft."
    }
  }
  $tool.DirectoryName
}

function Save-Logo([int]$Size, [string]$Path) {
  $bitmap = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
  $graphics.InterpolationMode = 'HighQualityBicubic'
  $graphics.PixelOffsetMode = 'HighQuality'
  $graphics.DrawImage($source, 0, 0, $Size, $Size)
  $graphics.Dispose()
  $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bitmap.Dispose()
}

$identity = Get-Content (Join-Path $root 'assets/windows/store-identity.json') -Raw | ConvertFrom-Json
$filled = @($identity.name, $identity.publisher, $identity.publisherDisplayName | Where-Object { $_ })
$suffix = ''
if ($filled.Count -eq 0) {
  Write-Warning 'store-identity.json is empty: building a TEST package, which the Store does not accept.'
  $suffix = '-TEST'
  $identity = [pscustomobject]@{ name = 'LogLensStudio.Test'; publisher = 'CN=LogLens Test'; publisherDisplayName = 'LogLens Test' }
} elseif ($filled.Count -lt 3) {
  throw 'store-identity.json: fill in all three values.'
}

$tools = Get-SdkTools
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $images | Out-Null

Write-Host '== program'
Invoke-Native $Dotnet @('publish', "$root/src/LogLens.Gui", '-c', 'Release', '-r', 'win-x64', '--self-contained',
  '-p:DebugType=none', "-p:Version=$Version", '-o', $package, '-v', 'quiet', '-nologo')
Get-ChildItem $package -Recurse -Filter *.pdb | Remove-Item
Copy-Item "$root/LICENSE", "$root/THIRD-PARTY-NOTICES.txt" $package

Write-Host '== logos'
Add-Type -AssemblyName System.Drawing
$source = [System.Drawing.Image]::FromFile("$root/assets/icon/loglens-1024.png")
try {
  foreach ($logo in @(@('StoreLogo', 50), @('Square44x44Logo', 44), @('Square150x150Logo', 150))) {
    foreach ($scale in 100, 200, 400) {
      Save-Logo ($logo[1] * $scale / 100) "$images/$($logo[0]).scale-$scale.png"
    }
  }
  Save-Logo 300 "$out/store-logo-300.png"
} finally { $source.Dispose() }
# The taskbar and the Start menu use these, without a coloured plate behind the icon.
foreach ($size in 16, 24, 32, 48, 256) {
  foreach ($form in 'unplated', 'lightunplated') {
    Copy-Item "$root/assets/icon/loglens-$size.png" "$images/Square44x44Logo.targetsize-${size}_altform-$form.png"
  }
}

Write-Host '== manifest'
$manifest = [xml]::new()
$manifest.PreserveWhitespace = $true
$manifest.Load("$root/assets/windows/AppxManifest.xml")
$manifest.Package.Identity.SetAttribute('Name', $identity.name)
$manifest.Package.Identity.SetAttribute('Publisher', $identity.publisher)
$manifest.Package.Identity.SetAttribute('Version', "$Version.0") # the Store reserves the fourth number
$manifest.Package.Properties['PublisherDisplayName'].InnerText = $identity.publisherDisplayName
$manifest.Save("$package/AppxManifest.xml")

Write-Host '== package'
$priConfig = Join-Path $out 'priconfig.xml'
Invoke-Native "$tools/makepri.exe" @('createconfig', '/cf', $priConfig, '/dq', 'en-US', '/o')
# One resources.pri for every scale: the default configuration splits them for resource packages.
$config = [xml](Get-Content $priConfig -Raw)
$split = $config.SelectSingleNode('/resources/packaging')
if ($split) { [void]$split.ParentNode.RemoveChild($split) }
$config.Save($priConfig)
Invoke-Native "$tools/makepri.exe" @('new', '/pr', $package, '/cf', $priConfig, '/mn', "$package/AppxManifest.xml",
  '/of', "$package/resources.pri", '/o')
Remove-Item $priConfig

$msix = Join-Path $out "LogLensStudio-$Version-x64$suffix.msix"
Invoke-Native "$tools/makeappx.exe" @('pack', '/o', '/h', 'SHA256', '/d', $package, '/p', $msix)
Write-Host "== done: $msix ($([math]::Round((Get-Item $msix).Length / 1MB, 1)) MB)"
