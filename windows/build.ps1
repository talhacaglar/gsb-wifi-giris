# GSBGiris.exe'yi derler, sonra kur.ps1'i yonetici olarak calistirir (tek UAC onayi):
#  - exe -> C:\Program Files\GSBGiris (yalnizca yoneticinin yazabildigi klasor)
#  - "GSB WiFi Giris" zamanlanmis gorevi (en yuksek ayricalik -> her tiklamada UAC sormaz)
#  - masaustu kisayolu -> schtasks /run
# Ek indirme yok: Windows'un kendi .NET Framework derleyicisi (csc.exe) kullanilir.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $here 'bin\GSBGiris.exe'

New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
& $csc /nologo /utf8output /codepage:65001 /target:exe /optimize+ `
    /win32manifest:"$here\app.manifest" /out:"$out" `
    /r:System.ServiceProcess.dll /r:System.Security.dll /r:System.Core.dll "$here\GSBGiris.cs"
if ($LASTEXITCODE -ne 0) { throw "Derleme basarisiz ($LASTEXITCODE)" }

$result   = Join-Path ([IO.Path]::GetTempPath()) 'GSBGiris-kurulum.txt'
$shortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'GSB WiFi Giriş.lnk'
Remove-Item $result -ErrorAction SilentlyContinue

$psArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$here\kur.ps1`"",
            '-SourceExe', "`"$out`"", '-User', "`"$env:USERDOMAIN\$env:USERNAME`"",
            '-ShortcutPath', "`"$shortcut`"", '-ResultFile', "`"$result`"")
Start-Process "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -Verb RunAs -ArgumentList $psArgs -Wait -WindowStyle Hidden

if (-not (Test-Path $result)) { throw 'Kurulum calismadi (UAC onayi verilmemis olabilir).' }
$r = (Get-Content $result -Raw).Trim(); Remove-Item $result
if ($r -ne 'OK') { throw $r }

# Onceki kurulum (LocalAppData) artik kullanilmiyor
Remove-Item (Join-Path $env:LOCALAPPDATA 'GSBGiris') -Recurse -Force -ErrorAction SilentlyContinue

"Kuruldu : $env:ProgramFiles\GSBGiris\GSBGiris.exe"
"Gorev   : GSB WiFi Giris (UAC sormadan calisir)"
"Kisayol : $shortcut"
