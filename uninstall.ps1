<#
Removes what install.ps1 set up: the program, its start-at-sign-in entry and its Start menu shortcut.

Your saved notification history in %LOCALAPPDATA%\NReader is kept, in case you install again.
Add -RemoveData to delete that too.
#>
param([switch]$RemoveData)

$ErrorActionPreference = 'Stop'

$installDir = Join-Path $env:LOCALAPPDATA 'Programs\NReader'
$exe = Join-Path $installDir 'nreader.exe'

if (Test-Path $exe) {
    Start-Process $exe -ArgumentList '--exit' -Wait
}

Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'NReader' -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'NReader.lnk') -ErrorAction SilentlyContinue

if (Test-Path $installDir) {
    Remove-Item $installDir -Recurse -Force
}

if ($RemoveData) {
    Remove-Item (Join-Path $env:LOCALAPPDATA 'NReader') -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'NReader and its saved history were removed.'
}
else {
    Write-Host 'NReader was removed. The saved history was kept.'
}
