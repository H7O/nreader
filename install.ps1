<#
Sets NReader up for the current Windows user:

  - copies the program to %LOCALAPPDATA%\Programs\NReader
  - makes it start when you sign in
  - adds a Start menu shortcut
  - asks Windows to show its icon on the taskbar instead of in the hidden-icons popup
  - starts it

Where the program comes from depends on where this script is. In an unzipped release it sits next
to nreader.exe and copies that. In a clone of the repository it builds the program from the code,
which needs the .NET SDK.

Run it again to update the installed copy. Nothing here needs administrator rights.
uninstall.ps1 undoes all of it.
#>
$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'NReader.csproj'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\NReader'
$exe = Join-Path $installDir 'nreader.exe'

# Starts NReader with only its tray icon showing.
function Start-NReader {
    $admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $admin) {
        Start-Process $exe -ArgumentList '--background'
        return
    }

    # From an administrator terminal the program would inherit administrator rights, and so would
    # every app opened from it. Explorer starts things as a normal program, but it cannot be handed
    # arguments, so it is given a throwaway shortcut that carries them.
    $link = Join-Path $env:TEMP 'nreader-start.lnk'
    $start = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
    $start.TargetPath = $exe
    $start.Arguments = '--background'
    $start.Save()
    Start-Process explorer.exe -ArgumentList "`"$link`""
    Start-Sleep -Seconds 2
    Remove-Item $link -ErrorAction SilentlyContinue
}

# Run from the installed folder itself, there is nothing to copy from: this is the copy.
$fromRelease = Test-Path (Join-Path $PSScriptRoot 'nreader.exe')
if ($fromRelease -and ($PSScriptRoot.TrimEnd('\') -eq $installDir)) {
    throw 'This is the installed copy. To update, run install.ps1 from a newly unzipped release.'
}

# Ask a running copy to save and close, so its files can be replaced.
if (Test-Path $exe) {
    Start-Process $exe -ArgumentList '--exit' -Wait
}

# Start from an empty folder, so that files of an older or differently built copy cannot mix in.
if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force }
New-Item -ItemType Directory -Force (Split-Path $installDir -Parent) | Out-Null

if ($fromRelease) {
    # An unzipped release: the finished program is right here.
    Copy-Item $PSScriptRoot $installDir -Recurse
    # Files that came from a download carry a mark that makes Windows warn before running them.
    Get-ChildItem $installDir -Recurse -File | Unblock-File
}
else {
    dotnet publish $project -c Release -o $installDir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'The build failed, so nothing was installed.' }
    Copy-Item (Join-Path $PSScriptRoot 'uninstall.ps1') $installDir
}

# Stop a copy that is still running from somewhere else, such as an unzipped download. Only one
# copy runs at a time, so the installed one would otherwise step aside for it.
Start-Process $exe -ArgumentList '--exit' -Wait

# Start at sign-in, showing only the tray icon.
Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'NReader' -Value "`"$exe`" --background"

# Start menu shortcut. Running it while NReader is already going opens the list.
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Programs')) 'NReader.lnk'
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $installDir
$shortcut.Description = 'Read the notifications you missed'
$shortcut.Save()

Start-NReader

# Windows 11 puts a new tray icon in the hidden-icons popup. This flips the same switch as
# Settings > Personalization > Taskbar > Other system tray icons. Windows only creates the
# entry once the icon has appeared, so wait for it.
$iconSettings = 'HKCU:\Control Panel\NotifyIconSettings'
$entry = $null
foreach ($attempt in 1..20) {
    Start-Sleep -Milliseconds 500
    $entry = Get-ChildItem $iconSettings -ErrorAction SilentlyContinue |
        Where-Object { "$($_.GetValue('ExecutablePath'))" -eq $exe } |
        Select-Object -First 1
    if ($entry) { break }
}

if (-not $entry) {
    Write-Host 'Installed. The icon may be in the hidden-icons popup (the ^ arrow). Drag it onto the taskbar to keep it visible.'
}
elseif ($entry.GetValue('IsPromoted') -ne 1) {
    Set-ItemProperty -Path $entry.PSPath -Name 'IsPromoted' -Value 1 -Type DWord
    # The taskbar reads the switch when the icon is added, so add it again.
    Start-Process $exe -ArgumentList '--exit' -Wait
    Start-NReader
    Write-Host 'Installed. The NReader icon is on the taskbar, next to the clock.'
}
else {
    Write-Host 'Installed. The NReader icon is on the taskbar, next to the clock.'
}
