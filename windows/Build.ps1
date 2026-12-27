[CmdletBinding()]
param([switch] $Launch, [switch] $Zip, [switch] $Install)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (!(Get-Command dotnet.exe -ErrorAction SilentlyContinue)) {
    $env:DOTNET_ROOT = "$env:LOCALAPPDATA\FlickDev\dotnet"
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
}
$media = "$env:LOCALAPPDATA\FlickDev\media"
& "$PSScriptRoot\Get-MediaTools.ps1" -Destination $media
$env:PATH = "$media\bin;$env:PATH"
$artifacts = "$PSScriptRoot\artifacts"
$release = Join-Path $artifacts ("Flick-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
dotnet publish "$PSScriptRoot\Flick\Flick.csproj" -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $release
if ($LASTEXITCODE -ne 0) { throw 'Flick publish failed' }
# The unpackaged WinUI targets emit XBF and PRI files in the build directory.
$bin = "$PSScriptRoot\Flick\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64"
Copy-Item "$bin\Flick.pri","$bin\App.xbf" $release -Force
New-Item -ItemType Directory -Force "$release\Views" | Out-Null
Copy-Item "$bin\Views\*.xbf" "$release\Views" -Force
foreach ($tool in 'ffmpeg','ffprobe') {
    Copy-Item "$media\bin\$tool.exe" $release
}
Copy-Item "$media\LICENSE" "$release\FFmpeg-LICENSE.txt"
Copy-Item "$media\README.txt" "$release\FFmpeg-README.txt"
Copy-Item "$PSScriptRoot\..\LICENSE" "$release\Flick-LICENSE.txt"
if ($Zip) {
    $package = "$artifacts\flick-win-x64.zip"
    tar.exe -a -cf $package -C $release .
    if ($LASTEXITCODE -ne 0) { throw 'Packaging failed' }
    $hash = (Get-FileHash $package).Hash.ToLowerInvariant()
    "$hash  flick-win-x64.zip" | Set-Content "$package.sha256" -Encoding ASCII
}
Write-Host "Built $release\Flick.exe"
if ($Install) {
    # Publish side-by-side, then switch the Start menu entry after all files
    # have landed. Running instances can finish using their original directory.
    $root = "$env:LOCALAPPDATA\Programs\Flick"
    New-Item -ItemType Directory -Force $root | Out-Null
    $installed = Join-Path $root (Split-Path $release -Leaf)
    Copy-Item -LiteralPath $release -Destination $installed -Recurse
    $menu = [Environment]::GetFolderPath('Programs')
    $link = Join-Path $menu 'Flick.lnk'
    $shell = New-Object -ComObject WScript.Shell
    if ((Test-Path $link) -and !$shell.CreateShortcut($link).TargetPath.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'An unrelated Flick shortcut already exists in the Start menu.'
    }
    $shortcut = $shell.CreateShortcut($link)
    $shortcut.TargetPath = "$installed\Flick.exe"
    $shortcut.WorkingDirectory = $installed
    $shortcut.Save()
    $release = $installed
    Write-Host "Installed $installed\Flick.exe"
}
if ($Launch) {
    $running = Get-Process Flick -ErrorAction SilentlyContinue
    if ($running) { throw "Flick already running with PID $($running.Id). Quit it before launching." }
    Start-Process -FilePath "$release\Flick.exe" -WorkingDirectory $release
}
