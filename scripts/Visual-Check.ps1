# Runs inside Smoke-Test.ps1, on the build machine only: uses its helpers, the real keyboard and the system contrast theme.
# 1. Completes everyday tasks with the keyboard alone. 2. Walks every page with Tab. 3. Captures each screen in three themes and two sizes.
$checks = Join-Path (Get-Location) 'artifacts/qa/visual'
New-Item -ItemType Directory $checks -Force | Out-Null
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class WindowTools {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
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
function Save-Window([string]$Name) {
    Start-Sleep -Milliseconds 900
    $r = $window.Current.BoundingRectangle
    $bitmap = [System.Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $dc = $graphics.GetHdc()
    [WindowTools]::PrintWindow($handle, $dc, 2) | Out-Null
    $graphics.ReleaseHdc($dc)
    $bitmap.Save((Join-Path $checks "$Name.png"))
    $graphics.Dispose(); $bitmap.Dispose()
}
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
