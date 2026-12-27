[CmdletBinding()]
param([string] $Destination = "$env:LOCALAPPDATA\FlickDev\media")
$ErrorActionPreference = 'Stop'
$version = '9.1'
$hash = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
if ((Test-Path "$Destination\bin\ffmpeg.exe") -and (Test-Path "$Destination\bin\ffprobe.exe") -and
    (Get-FileHash "$Destination\bin\ffmpeg.exe").Hash -eq 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07' -and
    (Get-FileHash "$Destination\bin\ffprobe.exe").Hash -eq 'DF0199F606FAA88E9AD192732A7C3987ACFB647663534C297772E17730611A08') { return }
$archive = "ffmpeg-$version-essentials_build.zip"
$url = "https://github.com/GyanD/codexffmpeg/releases/download/$version/$archive"
New-Item -ItemType Directory -Force $Destination | Out-Null
$zip = Join-Path (Split-Path -Parent $Destination) $archive
if (!(Test-Path $zip) -or (Get-FileHash $zip).Hash -ne $hash) {
    curl.exe -fsSL --retry 3 $url -o $zip
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $zip).Hash -ne $hash) { throw "Invalid FFmpeg archive from $url" }
}
tar.exe -xf $zip -C $Destination --strip-components=1
if ($LASTEXITCODE -ne 0) { throw 'Could not unpack FFmpeg' }
& "$Destination\bin\ffmpeg.exe" -version | Select-Object -First 1
