# Runs inside Smoke-Test.ps1, on the build machine only: uses its helpers, the real keyboard and the system contrast theme.
# 1. Completes everyday tasks with the keyboard alone. 2. Walks every page with Tab. 3. Captures each screen in three themes and two sizes.
$checks = Join-Path (Get-Location) 'artifacts/qa/visual'
New-Item -ItemType Directory $checks -Force | Out-Null
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class WindowTools {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
"@
$handle = [IntPtr]$window.Current.NativeWindowHandle
function Send-Text([string]$Text) { Send-Keystroke $Text; Start-Sleep -Milliseconds 500 }
function Get-Focused { [System.Windows.Automation.AutomationElement]::FocusedElement.Current }
function Move-FocusTo([string]$Name) {
    for ($t = 0; $t -lt 70; $t++) {
        if ((Get-Focused).Name -eq $Name) { return }
        Send-Keystroke '{TAB}'
    }
    throw "Keyboard could not reach: $Name"
}
function Open-ByKeyboard([string]$Command, [string]$Expect) {
    Send-Text '^k'
    Wait-Control 'Command palette' | Out-Null
    Send-Text $Command
    Send-Text '{ENTER}'
    if ($Expect) { Wait-Control $Expect | Out-Null }
    Start-Sleep -Milliseconds 700
}
function Wait-Gone([string]$Name) {
    for ($g = 0; $g -lt 60; $g++) { if (!(Find-Control $Name)) { return }; Start-Sleep -Milliseconds 250 }
    throw "Still visible: $Name"
}

Write-SmokeStep 'Keyboard-only tasks'
$log = @()
Send-Text '^f'
Send-Text 'fixture003'
Send-Text '{ENTER}'
Wait-Control 'Remove filter: Search: fixture003' | Out-Null
Move-FocusTo 'fixture003.bmp'
Send-Keystroke ' '
Wait-Control 'Clear selection' | Out-Null
$log += 'search and select a photo'
Open-ByKeyboard 'show or hide details' 'Close details'
Move-FocusTo 'Add a tag'
Send-Text 'keyboardtag{ENTER}'
Wait-Control 'Remove tag keyboardtag' | Out-Null
$log += 'add a tag in Details'
Open-ByKeyboard 'manage tags' 'Rename tag keyboardtag'
Move-FocusTo 'Rename tag keyboardtag'
Send-Text '{ENTER}'
Find-Id 'DialogInput' | Out-Null
for ($t = 0; $t -lt 10 -and (Get-Focused).AutomationId -ne 'DialogInput'; $t++) { Send-Keystroke '{TAB}' }
Send-Text '^a'
Send-Text 'renamedtag'
Move-FocusTo 'Save'
Send-Text '{ENTER}'
Wait-Control 'Rename tag renamedtag' | Out-Null
$log += 'rename a tag'
Move-FocusTo 'Delete tag renamedtag'
Send-Text '{ENTER}'
Wait-Control 'Delete tag?' | Out-Null
Move-FocusTo 'Delete'
Send-Text '{ENTER}'
Wait-Gone 'Delete tag renamedtag'
$log += 'delete a tag'
Send-Text '{ESC}'
Wait-Gone 'Back to library'
$log += 'close a page with Esc'
Open-ByKeyboard 'show or hide details' ''
Wait-Gone 'Close details'
Open-ByKeyboard 'reset filters' '262 items'
Move-FocusTo 'Filters'
Send-Text '{ENTER}'
Wait-Control 'Reset' | Out-Null
Send-Text '{ESC}'
Wait-Gone 'Reset'
$log += 'open and close Filters'
$log | ForEach-Object { "PASS: $_" } | Set-Content (Join-Path $checks 'keyboard-tasks.txt')

$screens = @(
    @('settings-general','settings','ThemeSelector'), @('settings-library','manage folders','WatchFolders'),
    @('settings-storage','storage and previews',''), @('settings-privacy','privacy',''), @('settings-about','about luma',''),
    @('tags','manage tags',''), @('exclusions','manage exclusions',''), @('duplicates','find duplicates',''))
Write-SmokeStep 'Tab walk on every page'
$walk = @()
foreach ($screen in $screens + ,@('map','map','')) {
    Open-ByKeyboard $screen[1] $(if ($screen[0] -eq 'map') { 'Back to gallery' } else { 'Back to library' })
    for ($t = 0; $t -lt 40; $t++) {
        Send-Keystroke '{TAB}'
        $f = Get-Focused
        if ($f.ProcessId -ne $process.Id) { throw "Tab left the Luma window on $($screen[0])." }
        $walk += "$($screen[0]) | $($f.ControlType.ProgrammaticName) | $($f.ClassName) | $($f.AutomationId) | $(if (!$f.Name -and $f.NativeWindowHandle) { '(native window)' } else { $f.Name })"
    }
    if ($screen[0] -eq 'map') { Invoke-Control 'Back to gallery' } else { Close-Page }
}
$walk | Select-Object -Unique | Set-Content (Join-Path $checks 'page-walk.txt')
$unnamed = @($walk | Where-Object { $_ -match '\| $' } | Select-Object -Unique)
if ($unnamed.Count) { throw "Controls without an accessible name: $($unnamed -join '; ')" }

Write-SmokeStep 'Capturing screens'
Get-ChildItem C:\Windows\Web -Recurse -Include *.jpg | Where-Object Length -gt 60kb | Select-Object -First 30 | ForEach-Object { $n = 0 } { Copy-Item $_ (Join-Path $fixtureRoot ("photo{0:00}.jpg" -f $n)); $n++ }
Open-ByKeyboard 'refresh all' ''
Wait-Control "Scan complete: $(262 + $n) media files. Metadata saved. Navigate or Reset to apply new dates without shifting your current view." | Out-Null
Open-ByKeyboard 'natural proportions' ''
Set-SortOrder 'Date modified'
try { Set-DisplayResolution -Width 1920 -Height 1080 -Force -ErrorAction Stop | Out-Null } catch { "Display stays as is: $_" | Set-Content (Join-Path $checks 'display.txt') }
function Get-WindowPicture {
    $r = $window.Current.BoundingRectangle
    $bitmap = [System.Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $dc = $graphics.GetHdc()
    [WindowTools]::PrintWindow($handle, $dc, 2) | Out-Null
    $graphics.ReleaseHdc($dc); $graphics.Dispose()
    return $bitmap
}
function Save-Window([string]$Name) {
    Start-Sleep -Milliseconds 900
    $bitmap = Get-WindowPicture
    $bitmap.Save((Join-Path $checks "$Name.png")); $bitmap.Dispose()
}
function Assert-NoBlankTiles([string]$When) {
    # Fixture pictures are strong gradients. A tile without its picture is one flat colour.
    for ($try = 0; $try -lt 12; $try++) {
        Start-Sleep -Milliseconds 500
        $origin = $window.Current.BoundingRectangle; $view = (Find-Id 'MediaGrid').Current.BoundingRectangle
        $bitmap = Get-WindowPicture
        $checked = 0; $blank = @()
        foreach ($tile in Get-Tiles) {
            try { $name = $tile.Current.Name; $r = $tile.Current.BoundingRectangle } catch { continue }
            if ($name -notlike 'fixture*' -or $r.IsEmpty -or $r.Y -lt $view.Y -or $r.Bottom -gt $view.Bottom) { continue }
            $checked++
            $values = @(foreach ($across in 0.15, 0.5, 0.85) { $c = $bitmap.GetPixel([int]($r.X - $origin.X + $r.Width * $across), [int]($r.Y - $origin.Y + $r.Height * 0.2)); $c.R; })
            $range = $values | Measure-Object -Minimum -Maximum
            if ($range.Maximum - $range.Minimum -lt 20) { $blank += $name }
        }
        if ($checked -ge 6 -and !$blank.Count) { $bitmap.Dispose(); return "PASS: $When, $checked pictures shown" }
        if ($try -eq 11) { $bitmap.Save((Join-Path $checks 'blank-tiles.png')) }
        $bitmap.Dispose()
    }
    throw "$When left $($blank.Count) of $checked tiles without a picture: $($blank -join ', ')"
}

Write-SmokeStep 'Pictures stay after resizing, opening Details and loading more'
Reset-View
Set-SortOrder 'Date taken'
# Newest first puts the fixtures at the top.
Invoke-Control 'Gallery view options'
$direction = Wait-Pattern 'Descending order' 'Toggle'
if ($direction.Current.ToggleState -ne 'On') { $direction.Toggle() }
Send-Text '{ESC}'
$shown = @()
foreach ($layout in 'uniform grid','natural proportions') {
    Open-ByKeyboard $layout ''
    foreach ($size in @(1024,768), @(1900,1000), @(1100,900), @(1900,1000)) {
        [WindowTools]::SetWindowPos($handle, [IntPtr]::Zero, 0, 0, $size[0], $size[1], 0x14) | Out-Null
        $shown += Assert-NoBlankTiles "$layout at $($size -join ' x ')"
    }
    Open-ByKeyboard 'show or hide details' ''
    $shown += Assert-NoBlankTiles "$layout with Details"
    Open-ByKeyboard 'show or hide details' ''
    $shown += Assert-NoBlankTiles "$layout after Details"
    $list = (Find-Id 'MediaGrid').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    for ($s = 0; $s -lt 5; $s++) { $list.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, [System.Windows.Automation.ScrollAmount]::LargeIncrement); Start-Sleep -Milliseconds 300 }
    $shown += Assert-NoBlankTiles "$layout after scrolling"
    $list.SetScrollPercent(-1, 0)
}
$shown | Set-Content (Join-Path $checks 'pictures-shown.txt')

Write-SmokeStep 'Choosing a month with the mouse'
$bar = (Wait-Control 'Date scrubber').Current.BoundingRectangle
[WinInput]::SetForegroundWindow($handle) | Out-Null
$x = [int]($bar.X + $bar.Width / 2); $y = [int]($bar.Y + 30)
$opened = $false
foreach ($way in 'pointing','clicking') {
    [WindowTools]::SetCursorPos($x, $y) | Out-Null
    # Small real movements; placing the cursor alone does not always count as input.
    for ($m = 0; $m -lt 4; $m++) { [WindowTools]::mouse_event(1, 0, 1, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 150 }
    if ($way -eq 'clicking') { [WindowTools]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 80; [WindowTools]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
    Start-Sleep -Seconds 1
    $months = @(Find-AllNodes | ForEach-Object { try { $_.Current.Name } catch { } } | Where-Object { $_ -match '20\d\d, [\d,]+ items?$' })
    $under = [System.Windows.Automation.AutomationElement]::FromPoint([System.Windows.Point]::new($x, $y)).Current
    "$way at $x,$y in $bar over '$($under.Name)' ($($under.ClassName)) showed: $($months -join '; ')" | Add-Content (Join-Path $checks 'month-panel.txt')
    if ($months.Count) { $opened = $true; break }
}
Save-Window 'month-panel-first'
if (!$opened) { throw "The months did not open with the mouse. $(Get-Content (Join-Path $checks 'month-panel.txt') -Raw)" }
Wait-Control 'August 2026, 31 items' | Out-Null
Save-Window 'month-panel'
Invoke-Control 'August 2026, 31 items'
Start-Sleep -Seconds 1
if ((Wait-Control 'fixture030.bmp').Current.IsOffscreen) { throw 'Choosing August 2026 did not show it.' }
[WindowTools]::SetCursorPos(5, 5) | Out-Null
(Wait-Pattern 'Date scrubber' 'RangeValue').SetValue(0)

foreach ($theme in 'light','dark','contrast') {
    if ($theme -eq 'contrast') { [ContrastTheme]::Set($true); Start-Sleep -Seconds 5 } else { Open-ByKeyboard "theme: $theme" '' }
    try {
        foreach ($size in @(1024,768), @(1920,1080)) {
            [WindowTools]::SetWindowPos($handle, [IntPtr]::Zero, 0, 0, $size[0], $size[1], 0x14) | Out-Null
            Start-Sleep -Seconds 2
            $tag = "$theme-$($size[0])"
            Save-Window "$tag-gallery"
            Send-Text '^k'; Save-Window "$tag-palette"; Send-Text '{ESC}'
            foreach ($screen in $screens) { Open-ByKeyboard $screen[1] 'Back to library'; Save-Window "$tag-$($screen[0])"; Close-Page }
            Open-ByKeyboard 'map' 'Back to gallery'; Save-Window "$tag-map"; Invoke-Control 'Back to gallery'
        }
    } finally { if ($theme -eq 'contrast') { [ContrastTheme]::Set($false); Start-Sleep -Seconds 3 } }
}
Open-ByKeyboard 'uniform grid' ''
