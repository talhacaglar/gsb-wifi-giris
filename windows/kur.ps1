param(
    [Parameter(Mandatory = $true)][string]$SourceExe,
    [Parameter(Mandatory = $true)][string]$User,
    [Parameter(Mandatory = $true)][string]$ShortcutPath,
    [Parameter(Mandatory = $true)][string]$ResultFile
)
# Yonetici olarak calisir (build.ps1 baslatir):
#  1) exe'yi yalnizca yoneticinin yazabildigi C:\Program Files\GSBGiris klasorune kopyalar
#  2) "GSB WiFi Giris" gorevini en yuksek ayricalikla kaydeder (tetikleyici yok, sadece elle calisir)
#  3) masaustu kisayolunu "schtasks /run" ile UAC sormadan calisacak sekilde ayarlar
$ErrorActionPreference = 'Stop'
$TaskName = 'GSB WiFi Giris'
$dir = Join-Path $env:ProgramFiles 'GSBGiris'
$exe = Join-Path $dir 'GSBGiris.exe'
try {
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item $SourceExe $exe -Force

    $action    = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dir
    $principal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                    -ExecutionTimeLimit (New-TimeSpan -Minutes 15) -MultipleInstances IgnoreNew -Priority 4
    Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings `
        -Description 'GSB WiFi portal girisi + WireSock (Discord). Masaustu kisayolu ile calisir.' -Force | Out-Null

    $ws  = New-Object -ComObject WScript.Shell
    $lnk = $ws.CreateShortcut($ShortcutPath)
    $lnk.TargetPath       = Join-Path $env:WINDIR 'System32\schtasks.exe'
    $lnk.Arguments        = "/run /tn `"$TaskName`""
    $lnk.WorkingDirectory = $dir
    $lnk.WindowStyle      = 7   # schtasks penceresi gorunmesin
    $lnk.Description      = 'GSB WiFi portal girisi + WireSock (Discord)'
    $lnk.IconLocation     = "$env:WINDIR\System32\imageres.dll,170"
    $lnk.Save()

    'OK' | Set-Content $ResultFile
}
catch {
    "HATA: $($_.Exception.Message)" | Set-Content $ResultFile
}
