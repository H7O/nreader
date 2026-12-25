<#
Clicks through the built program the way a person would, and reports what worked.

It starts a copy of NReader in demo mode, which shows made-up messages held in memory only, so your
real notifications and saved history are never read or changed. Then it drives the tray icon, the
list, the search box, the app chips and every menu, and checks the result of each step.

    dotnet build -c Release
    .\tests\click-through\click-through.ps1

Pass -Exe to test another copy, such as an unzipped release. Pass -ShotDir to also save pictures of
the list and menus into that folder. The exit code is 0 when every check passed.

Good to know before running it:

  - It opens the list and menus on your screen for about half a minute, and moves the mouse
    pointer for a moment. Leave the mouse alone while it runs.
  - It works in Windows PowerShell 5.1 and in PowerShell 7.
  - The right-click checks need a pointer that can be moved. Over remote desktop with its window
    minimized, or with the screen locked, there is none, and those checks are reported as skipped.
  - The checks know the demo messages in DevTools.cs by name and by count. Change one and the
    other has to follow.
  - The demo messages are dated relative to now. In the first ten minutes after midnight some of
    them fall under "Yesterday" and a few row counts come out different.

How it works: clicks on the tray icon and right-clicks on a message are posted straight to the
program's windows. Everything else goes through UI Automation, the interface a screen reader uses.
WPF only accepts a posted click while the real pointer is over its window, which is why the pointer
is parked on the list's title for the right-clicks and then put back.
#>
param([string]$Exe, [string]$ShotDir)

if (-not $Exe) {
    $repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $built = Get-ChildItem (Join-Path $repo 'bin\Release') -Filter nreader.exe -Recurse -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $built) { throw "No built nreader.exe was found. Run 'dotnet build -c Release' first, or pass -Exe." }
    $Exe = $built.FullName
}
if ($ShotDir) { New-Item -ItemType Directory -Force $ShotDir | Out-Null }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type -Namespace W -Name U -MemberDefinition @'
public delegate bool EnumProc(IntPtr hwnd, IntPtr lparam);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lparam);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder sb, int max);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
[DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
[DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
public struct RECT { public int L, T, R, B; }
public struct POINT { public int X, Y; }
'@
[void][W.U]::SetProcessDPIAware()

$AE = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]
$CtProp = $AE::ControlTypeProperty
$IdProp = $AE::AutomationIdProperty
$CT = [System.Windows.Automation.ControlType]
$InvokeP = [System.Windows.Automation.InvokePattern]::Pattern
$ValueP = [System.Windows.Automation.ValuePattern]::Pattern
$SelectP = [System.Windows.Automation.SelectionItemPattern]::Pattern
$ExpandP = [System.Windows.Automation.ExpandCollapsePattern]::Pattern
$ToggleP = [System.Windows.Automation.TogglePattern]::Pattern

# The menu item ends in a real ellipsis character. Built here so this file can stay plain ASCII,
# which Windows PowerShell 5.1 needs to read it correctly.
$ClearAll = 'Clear all' + [char]0x2026

# Window messages used below.
$WM_MOUSEMOVE = 0x200; $WM_LBUTTONDOWN = 0x201; $WM_LBUTTONUP = 0x202; $WM_RBUTTONDOWN = 0x204; $WM_RBUTTONUP = 0x205
$BM_CLICK = 0x00F5
$TrayIconMessage = 0x800     # what Windows Forms' NotifyIcon asks the taskbar to send it

$script:lines = New-Object System.Collections.Generic.List[string]
$script:fails = 0
$script:skips = 0
function Add-Skip([string]$name, [string]$why) { $script:skips++; $script:lines.Add("SKIP  $name  [$why]") }
function Add-Check([string]$name, $ok, [string]$detail = '') {
    if (-not $ok) { $script:fails++ }
    $mark = 'PASS'; if (-not $ok) { $mark = 'FAIL' }
    $tail = ''; if ($detail) { $tail = "  [$detail]" }
    $script:lines.Add("$mark  $name$tail")
}
function Add-Note([string]$text) { $script:lines.Add("      $text") }
function Wait-Until([scriptblock]$cond, [int]$ms = 4000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $ms) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 100 }
    return $false
}

# ---- finding the program's windows

function Get-AppWindows {
    $list = New-Object System.Collections.Generic.List[object]
    $target = $script:proc.Id
    $cb = [W.U+EnumProc] {
        param($h, $l)
        [uint32]$owner = 0
        [void][W.U]::GetWindowThreadProcessId($h, [ref]$owner)
        if ($owner -eq $target) {
            $t = New-Object System.Text.StringBuilder 128; [void][W.U]::GetWindowText($h, $t, 128)
            $c = New-Object System.Text.StringBuilder 128; [void][W.U]::GetClassName($h, $c, 128)
            $list.Add([pscustomobject]@{ H = $h; Title = $t.ToString(); Class = $c.ToString(); Visible = [W.U]::IsWindowVisible($h) })
        }
        return $true
    }
    [void][W.U]::EnumWindows($cb, [IntPtr]::Zero)
    return $list.ToArray()
}
# The list window, an open menu, and the yes/no question are told apart by their window class.
function Get-Flyout { @(Get-AppWindows) | Where-Object { $_.Title -eq 'NReader' -and $_.Class -like 'HwndWrapper*' } | Select-Object -First 1 }
function Test-FlyoutVisible { $f = Get-Flyout; return ($null -ne $f -and $f.Visible) }
function Get-Popups { @(@(Get-AppWindows) | Where-Object { $_.Visible -and $_.Title -eq '' -and $_.Class -like 'HwndWrapper*' }) }
function Get-Question { @(Get-AppWindows) | Where-Object { $_.Visible -and $_.Class -eq '#32770' } | Select-Object -First 1 }

# ---- the tray icon

# The tray icon's hidden window is told about each mouse event on the icon by a private message.
function Send-Tray([int]$mouseMessage) {
    foreach ($w in @(Get-AppWindows)) {
        if ($w.Class -like 'WindowsForms10.Window*') { [void][W.U]::PostMessage($w.H, $TrayIconMessage, [IntPtr]::Zero, [IntPtr]$mouseMessage) }
    }
}
function Open-List {
    if (-not (Test-FlyoutVisible)) {
        Start-Sleep -Milliseconds 400      # a click right after closing is ignored on purpose
        Send-Tray $WM_LBUTTONUP
        [void](Wait-Until { Test-FlyoutVisible })
    }
    $f = Get-Flyout
    $script:hwnd = $f.H
    $script:root = $AE::FromHandle($f.H)
}

# ---- reading the list through UI Automation

function Find-AllOf($el, $prop, $value) { @($el.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition $prop, $value))) }
function Find-ById([string]$id) { $script:root.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition $IdProp, $id)) }
function Test-Shown($el) { return ($null -ne $el -and -not $el.Current.IsOffscreen -and -not $el.Current.BoundingRectangle.IsEmpty) }
function Get-Texts($el) { @(Find-AllOf $el $CtProp $CT::Text | ForEach-Object { $_.Current.Name }) }
# Only the rows on screen exist, because the list builds them as they scroll into view.
function Get-Rows {
    $list = Find-ById 'List'
    if ($null -eq $list) { return @() }
    @($list.FindAll($Scope::Children, (New-Object System.Windows.Automation.PropertyCondition $CtProp, $CT::ListItem)))
}
function Get-Chips { @(Find-AllOf $script:root $CtProp $CT::RadioButton | Where-Object { Test-Shown $_ }) }

# ---- menus

function Get-MenuItems {
    $all = @()
    foreach ($w in (Get-Popups)) { $all += @(Find-AllOf ($AE::FromHandle($w.H)) $CtProp $CT::MenuItem) }
    return $all
}
function Get-MenuNames { @(Get-MenuItems | ForEach-Object { $_.Current.Name }) }
function Invoke-MenuItem([string]$name) {
    $item = Get-MenuItems | Where-Object { $_.Current.Name -eq $name } | Select-Object -First 1
    if ($null -eq $item) { return $false }
    $item.GetCurrentPattern($InvokeP).Invoke()
    return $true
}

# ---- the yes/no question

# It is a standard Windows message box. Its parts are found by their window class, and a button is
# pressed by sending it the message a click would.
function Get-QuestionParts([string]$class) {
    $q = Get-Question
    if ($null -eq $q) { return @() }
    @(@($AE::FromHandle($q.H).FindAll($Scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) | Where-Object { $_.Current.ClassName -eq $class })
}
function Get-QuestionText { (@(Get-QuestionParts 'Static' | ForEach-Object { $_.Current.Name })) -join ' ' }
function Send-Answer([string]$button) {
    $b = Get-QuestionParts 'Button' | Where-Object { $_.Current.Name -eq $button } | Select-Object -First 1
    if ($null -eq $b) { return $false }
    [void][W.U]::PostMessage([IntPtr]$b.Current.NativeWindowHandle, $BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
    return (Wait-Until { $null -eq (Get-Question) })
}

# ---- right-clicking a message

function Send-RightClick($el) {
    $r = $el.Current.BoundingRectangle
    $pt = New-Object 'W.U+POINT'
    $pt.X = [int]($r.X + $r.Width / 2); $pt.Y = [int]($r.Y + $r.Height / 2)
    [void][W.U]::ScreenToClient($script:hwnd, [ref]$pt)
    $where = [IntPtr](($pt.Y -shl 16) -bor ($pt.X -band 0xFFFF))
    [void][W.U]::PostMessage($script:hwnd, $WM_MOUSEMOVE, [IntPtr]::Zero, $where)
    [void][W.U]::PostMessage($script:hwnd, $WM_RBUTTONDOWN, [IntPtr]2, $where)
    [void][W.U]::PostMessage($script:hwnd, $WM_RBUTTONUP, [IntPtr]::Zero, $where)
}
function Open-RowMenu([string]$titleText) {
    $row = Get-Rows | Where-Object { (Get-Texts $_) -contains $titleText } | Select-Object -First 1
    if ($null -eq $row) { return $false }

    # WPF only accepts a posted click while the real pointer is over its window. Park the pointer on
    # the list's title, where a stray click does nothing, and put it back as soon as the menu is up.
    $was = New-Object 'W.U+POINT'; [void][W.U]::GetCursorPos([ref]$was)
    $r = New-Object 'W.U+RECT'; [void][W.U]::GetWindowRect($script:hwnd, [ref]$r)
    $parkX = $r.L + 150; $parkY = $r.T + 22
    try {
        foreach ($attempt in 1..5) {
            [void][W.U]::SetCursorPos($parkX, $parkY)
            Start-Sleep -Milliseconds 250

            # The pointer does not always stay where it was put. Over remote desktop the far end
            # can move it straight back, and so can a hand on the mouse. Then park it again.
            $now = New-Object 'W.U+POINT'; [void][W.U]::GetCursorPos([ref]$now)
            if ([Math]::Abs($now.X - $parkX) -gt 3 -or [Math]::Abs($now.Y - $parkY) -gt 3) { continue }

            Send-RightClick $row
            if (Wait-Until { (Get-MenuNames).Count -ge 5 } 1200) { return $true }
        }
        return $false
    }
    finally { [void][W.U]::SetCursorPos($was.X, $was.Y) }
}

# ---- pictures, only with -ShotDir

function Save-Shot($handle, [string]$name, [int]$inset = 0) {
    if (-not $ShotDir) { return }
    try {
        $r = New-Object 'W.U+RECT'; [void][W.U]::GetWindowRect($handle, [ref]$r)
        $w = $r.R - $r.L - 2 * $inset; $h = $r.B - $r.T - 2 * $inset
        if ($w -le 0 -or $h -le 0) { return }
        $bmp = New-Object System.Drawing.Bitmap $w, $h
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($r.L + $inset, $r.T + $inset, 0, 0, (New-Object System.Drawing.Size $w, $h))
        $g.Dispose(); $bmp.Save((Join-Path $ShotDir $name), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    }
    catch { Add-Note "could not save $name" }
}

# ================================================================== the run

# Right-clicking a message needs the real pointer (see Open-RowMenu). Asking where it is fails when
# there is no screen to point at, and the checks that depend on it are then skipped.
$probe = New-Object 'W.U+POINT'
$canPoint = [W.U]::GetCursorPos([ref]$probe)
$pointerChecks = @(
    'right-click on a message opens its menu',
    'Delete removes that one message, and its empty day heading',
    'the selection moves to the message below the deleted one',
    'Delete all from an app removes its messages and its chip',
    'Stop saving an app is offered',
    'the ... menu lists the app that was stopped',
    'its submenu offers to save that app again',
    'after that, the stopped-apps entry is gone')

$script:proc = Start-Process $Exe -ArgumentList '--demo', '--background' -PassThru
try {
    $ok = Wait-Until { @(@(Get-AppWindows) | Where-Object { $_.Class -like 'WindowsForms10.Window*' }).Count -gt 0 } 10000
    Start-Sleep -Milliseconds 700
    Add-Check 'starts in the background: a tray icon and no window' ($ok -and -not (Test-FlyoutVisible))

    # --- open, place, badge
    Send-Tray $WM_LBUTTONUP
    Add-Check 'left-click on the tray icon opens the list' (Wait-Until { Test-FlyoutVisible })
    Open-List
    $r = New-Object 'W.U+RECT'; [void][W.U]::GetWindowRect($script:hwnd, [ref]$r)
    $scale = [W.U]::GetDpiForWindow($script:hwnd) / 96.0
    $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $gapRight = $area.Right - $r.R; $gapBottom = $area.Bottom - $r.B
    Add-Check 'the list sits in the bottom-right corner, above the taskbar' ([Math]::Abs($gapRight - 12 * $scale) -le 2 -and [Math]::Abs($gapBottom - 12 * $scale) -le 2) "gap right $gapRight px, bottom $gapBottom px, size $($r.R - $r.L)x$($r.B - $r.T), scale $scale"
    $badge = Find-ById 'NewBadgeText'
    Add-Check 'the header says 3 new' ((Test-Shown $badge) -and $badge.Current.Name -eq '3 new')
    $rows = Get-Rows
    Add-Check 'the list shows messages' ($rows.Count -ge 5) "$($rows.Count) rows on screen"
    Start-Sleep -Milliseconds 300
    Save-Shot $script:hwnd 'list.png'

    # --- toggle, and "new" is cleared by closing
    Send-Tray $WM_LBUTTONUP
    Add-Check 'a second click on the tray icon closes it' (Wait-Until { -not (Test-FlyoutVisible) })
    Open-List
    Add-Check 'after closing and reopening, nothing is marked new' ((Test-FlyoutVisible) -and -not (Test-Shown (Find-ById 'NewBadgeText')))

    # --- search
    $search = Find-ById 'SearchBox'
    $search.GetCurrentPattern($ValueP).SetValue('omar')
    $ok = Wait-Until { (Get-Rows).Count -eq 4 }
    $texts = Get-Texts (Find-ById 'List')
    Add-Check 'typing in Search narrows the list to matches' ($ok -and ($texts -contains 'Omar') -and -not ($texts -contains 'Layla Haddad')) "$((Get-Rows).Count) rows"
    $search.GetCurrentPattern($ValueP).SetValue('zzzz')
    $ok = Wait-Until { (Get-Rows).Count -eq 0 -and (Test-Shown (Find-ById 'EmptyTitle')) }
    Add-Check 'a search with no hits says "No matches"' ($ok -and (Find-ById 'EmptyTitle').Current.Name -eq 'No matches')
    (Find-ById 'ClearSearch').GetCurrentPattern($InvokeP).Invoke()
    Add-Check 'the clear button empties the search' (Wait-Until { (Get-Rows).Count -ge 5 -and (Find-ById 'SearchBox').GetCurrentPattern($ValueP).Current.Value -eq '' })

    # --- what a screen reader is told
    $firstMessage = Get-Rows | Where-Object { (Get-Texts $_) -contains 'Layla Haddad' } | Select-Object -First 1
    $chipNames = @(Get-Chips | ForEach-Object { $_.Current.Name })
    Add-Check 'a screen reader hears the message, not a class name' ($firstMessage.Current.Name -like '*Telegram Desktop*Layla Haddad*seat*') $firstMessage.Current.Name
    Add-Check 'a screen reader hears names for the buttons, search box and chips' ((Find-ById 'MoreButton').Current.Name -eq 'More' -and (Find-ById 'SearchBox').Current.Name -eq 'Search' -and @($chipNames | Where-Object { $_ }).Count -eq 7) ("More='" + (Find-ById 'MoreButton').Current.Name + "' Search='" + (Find-ById 'SearchBox').Current.Name + "' chips: " + ($chipNames -join ' | '))

    # --- chips. Chosen the way a keyboard or screen reader does it. A mouse click ends in the same place.
    $chips = Get-Chips
    Add-Check 'one filter chip per app, plus All' ($chips.Count -eq 7) "$($chips.Count) chips"
    $whatsApp = $chips | Where-Object { (Get-Texts $_) -contains 'WhatsApp' } | Select-Object -First 1
    $whatsApp.GetCurrentPattern($SelectP).Select()
    $ok = Wait-Until { (Get-Rows).Count -eq 6 } 2000
    $apps = @(Get-Texts (Find-ById 'List') | Where-Object { $_ -in 'WhatsApp', 'Telegram Desktop', 'Outlook', 'Phone Link' } | Sort-Object -Unique)
    Add-Check 'choosing a chip shows only that app' ($ok -and $apps.Count -eq 1 -and $apps[0] -eq 'WhatsApp') "$((Get-Rows).Count) rows, apps shown: $($apps -join ', ')"
    $all = Get-Chips | Where-Object { (Get-Texts $_) -contains 'All' } | Select-Object -First 1
    $all.GetCurrentPattern($SelectP).Select()
    Add-Check 'choosing All shows everything again' (Wait-Until { (Get-Rows).Count -gt 6 } 2000) "$((Get-Rows).Count) rows"

    # --- the menu on a message. Narrowed by search first, so every row is on screen and can be counted.
    if ($canPoint) {
        (Find-ById 'SearchBox').GetCurrentPattern($ValueP).SetValue('whatsapp')
        [void](Wait-Until { (Get-Rows).Count -eq 6 })
        $ok = Open-RowMenu 'Omar'
        $names = Get-MenuNames
        Add-Check $pointerChecks[0] ($ok -and ($names -contains 'Copy text') -and ($names -contains 'Delete') -and ($names -contains 'Delete all from WhatsApp') -and ($names -contains 'Stop saving WhatsApp')) ($names -join ' | ')
        foreach ($w in (Get-Popups)) { Save-Shot $w.H 'message-menu.png' ([int](10 * $scale)) }
        [void](Invoke-MenuItem 'Delete')
        Add-Check $pointerChecks[1] (Wait-Until { (Get-Rows).Count -eq 4 }) "$((Get-Rows).Count) rows"
        $next = Get-Rows | Where-Object { (Get-Texts $_) -contains 'Nadia' } | Select-Object -First 1
        Add-Check $pointerChecks[2] ($null -ne $next -and $next.GetCurrentPattern($SelectP).Current.IsSelected)
        [void](Open-RowMenu 'Nadia')
        [void](Invoke-MenuItem 'Delete all from WhatsApp')
        $ok = Wait-Until { (Get-Rows).Count -eq 0 }
        (Find-ById 'SearchBox').GetCurrentPattern($ValueP).SetValue('')
        $ok = $ok -and (Wait-Until { (Get-Chips).Count -eq 6 })
        Add-Check $pointerChecks[3] ($ok -and -not ((Get-Texts $script:root) -contains 'WhatsApp')) "$((Get-Chips).Count) chips"
        [void](Open-RowMenu 'Layla Haddad')
        Add-Check $pointerChecks[4] (Invoke-MenuItem 'Stop saving Telegram Desktop')
        Start-Sleep -Milliseconds 400
    }
    else {
        $why = 'the mouse pointer cannot be moved in this session: a remote desktop window is minimized, or the screen is locked'
        foreach ($name in $pointerChecks) { Add-Skip $name $why }
    }

    # --- the "..." menu
    (Find-ById 'MoreButton').GetCurrentPattern($InvokeP).Invoke()
    $ok = Wait-Until { (Get-MenuNames).Count -ge 4 }
    $names = Get-MenuNames
    Add-Check 'the ... menu opens' ($ok -and ($names -contains $ClearAll) -and ($names -contains 'Start with Windows') -and ($names -contains 'Exit')) ($names -join ' | ')
    $startItem = Get-MenuItems | Where-Object { $_.Current.Name -eq 'Start with Windows' } | Select-Object -First 1
    if ($startItem) { Add-Note ("Start with Windows shows as " + $startItem.GetCurrentPattern($ToggleP).Current.ToggleState + ". It is On only for the copy that Windows starts at sign-in.") }
    if ($canPoint) {
        Add-Check $pointerChecks[5] ($names -contains 'Apps not being saved')
        $sub = Get-MenuItems | Where-Object { $_.Current.Name -eq 'Apps not being saved' } | Select-Object -First 1
        if ($sub) { $sub.GetCurrentPattern($ExpandP).Expand() }
        Add-Check $pointerChecks[6] (Wait-Until { (Get-MenuNames) -contains 'Save Telegram Desktop again' })
        [void](Invoke-MenuItem 'Save Telegram Desktop again')
        Start-Sleep -Milliseconds 500
        if ((Get-MenuNames).Count -eq 0) { (Find-ById 'MoreButton').GetCurrentPattern($InvokeP).Invoke(); [void](Wait-Until { (Get-MenuNames).Count -ge 4 }) }
        Add-Check $pointerChecks[7] (-not ((Get-MenuNames) -contains 'Apps not being saved')) ((Get-MenuNames) -join ' | ')
    }
    foreach ($w in (Get-Popups | Select-Object -First 1)) { Save-Shot $w.H 'more-menu.png' ([int](10 * $scale)) }

    # --- Clear all asks first
    $before = (Get-Rows).Count
    [void](Invoke-MenuItem $ClearAll)
    $ok = Wait-Until { $null -ne (Get-Question) }
    $asked = ''; if ($ok) { $asked = ((Get-QuestionText) -replace '\s+', ' ').Trim() }
    Add-Check 'Clear all asks before deleting, and the list stays open behind the question' ($ok -and (Test-FlyoutVisible) -and $asked -like '*Delete all*saved notifications*cannot be undone*') $asked
    Add-Check 'answering No keeps everything' ((Send-Answer 'No') -and (Test-FlyoutVisible) -and (Get-Rows).Count -eq $before -and $before -gt 0) "$((Get-Rows).Count) rows"

    # --- the tray menu
    Send-Tray $WM_RBUTTONUP
    $ok = Wait-Until { (Get-MenuNames).Count -ge 4 }
    $names = Get-MenuNames
    Add-Check 'right-click on the tray icon opens its menu' ($ok -and $names[0] -eq 'Open' -and ($names -contains $ClearAll) -and ($names -contains 'Exit')) ($names -join ' | ')
    Add-Check 'opening the tray menu puts the list away' (-not (Test-FlyoutVisible))
    foreach ($w in (Get-Popups | Select-Object -First 1)) { Save-Shot $w.H 'tray-menu.png' ([int](10 * $scale)) }
    [void](Invoke-MenuItem $ClearAll)
    $ok = Wait-Until { $null -ne (Get-Question) }
    Add-Check 'Clear all from the tray menu opens the list and asks over it' ($ok -and (Test-FlyoutVisible))
    [void](Send-Answer 'Yes')
    Open-List
    $ok = Wait-Until { (Get-Rows).Count -eq 0 -and (Test-Shown (Find-ById 'EmptyTitle')) }
    Add-Check 'answering Yes empties the list, which then says "Nothing here yet"' ($ok -and (Find-ById 'EmptyTitle').Current.Name -eq 'Nothing here yet' -and (Get-Chips).Count -eq 0)
    Send-Tray $WM_RBUTTONUP
    [void](Wait-Until { (Get-MenuNames) -contains 'Open' })
    Add-Check 'with nothing saved, Clear all is greyed out' (-not (Get-MenuItems | Where-Object { $_.Current.Name -eq $ClearAll } | Select-Object -First 1).Current.IsEnabled)
    [void](Invoke-MenuItem 'Open')
    Add-Check 'Open in the tray menu shows the list' (Wait-Until { Test-FlyoutVisible })
    Send-Tray $WM_RBUTTONUP
    [void](Wait-Until { (Get-MenuNames) -contains 'Exit' })
    [void](Invoke-MenuItem 'Exit')
    Add-Check 'Exit quits the program' ($script:proc.WaitForExit(6000)) "exit code $($script:proc.ExitCode)"
}
catch {
    $script:fails++
    $script:lines.Add("FAIL  the test itself stopped: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))")
}
finally {
    if (-not $script:proc.HasExited) { Stop-Process -Id $script:proc.Id -Force }
}

$script:lines
$passed = @($script:lines | Where-Object { $_ -like 'PASS*' }).Count
"$passed passed, $($script:fails) failed, $($script:skips) skipped"
if ($script:fails -gt 0) { exit 1 }
