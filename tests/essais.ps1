# Compile et lance les essais sans casque (son de Windows, réglages de SteamVR). -Son : essaie aussi le vrai son de ce PC.
param([switch]$Son)
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$out = Join-Path ([IO.Path]::GetTempPath()) "lunaquest-essais.exe"
& "$fw\csc.exe" /nologo /platform:x64 /out:"$out" /r:System.Web.Extensions.dll "$PSScriptRoot\Essais.cs" "$PSScriptRoot\..\src\SteamVr.cs" "$PSScriptRoot\..\src\Son.cs"
if ($LASTEXITCODE -ne 0) { exit 1 }
if ($Son) { & $out --son } else { & $out }
exit $LASTEXITCODE
