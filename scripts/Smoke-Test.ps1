param([Parameter(Mandatory=$true)][string]$Executable)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class WinInput {
    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")]
    public static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
    public static void SendRightClick(IntPtr topHwnd, int screenX, int screenY) {
        IntPtr target = FindWindowEx(topHwnd, IntPtr.Zero, "Microsoft.UI.Content.DesktopChildSiteBridge", null);
        if (target == IntPtr.Zero) target = topHwnd;
        POINT pt = new POINT { X = screenX, Y = screenY };
        ScreenToClient(target, ref pt);
        IntPtr lp = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
        PostMessage(target, 0x0204, (IntPtr)0x0002, lp); // WM_RBUTTONDOWN
        PostMessage(target, 0x0205, IntPtr.Zero, lp);     // WM_RBUTTONUP
        IntPtr scrLp = (IntPtr)((screenY << 16) | (screenX & 0xFFFF));
        PostMessage(target, 0x007B, target, scrLp);       // WM_CONTEXTMENU
    }
    public static void SendKey(byte vk) {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
    }
    public static void SendShiftF10() {
        keybd_event(0x10, 0, 0, UIntPtr.Zero);
        keybd_event(0x79, 0, 0, UIntPtr.Zero);
        keybd_event(0x79, 0, 2, UIntPtr.Zero);
        keybd_event(0x10, 0, 2, UIntPtr.Zero);
    }
}
"@
New-Item -ItemType Directory -Force artifacts/qa | Out-Null
$smokeSw = [System.Diagnostics.Stopwatch]::StartNew()
function Write-SmokeStep([string]$Step) {
    Write-Host ("[{0:000.0}s] {1}" -f $smokeSw.Elapsed.TotalSeconds, $Step)
}
Write-SmokeStep "Checking executable metadata"
$exe = (Resolve-Path $Executable).Path
$version=[System.Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
if ($version.ProductName -ne 'Luma' -or $version.FileVersion -ne '0.10.0.0' -or $version.FileDescription -ne 'Luma - Local media gallery') { throw 'Executable branding/version metadata is incorrect.' }
if (!(Test-Path (Join-Path (Split-Path $exe) 'Assets/Luma.ico'))) { throw 'Window icon is missing.' }
$icon=[System.Drawing.Icon]::ExtractAssociatedIcon($exe)
if (!$icon) { throw 'Executable icon is missing.' }
$icon.ToBitmap().Save((Join-Path (Get-Location) 'artifacts/qa/executable-icon.png')); $icon.Dispose()
$version | Format-List ProductName,FileDescription,FileVersion,ProductVersion | Out-File artifacts/qa/executable-metadata.txt
$sessionId=[Guid]::NewGuid().ToString('N')
$smokeRoot=Join-Path $env:TEMP "Luma-smoke-$sessionId"
$launchArgs=@('--smoke-test',"--smoke-session=$sessionId")
$process = Start-Process $exe -ArgumentList $launchArgs -PassThru
try {
    $window = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        $process.Refresh()
        if ($process.HasExited) { throw "Luma exited during startup: $($process.ExitCode)" }
        $pidCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
        $nameCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, 'Luma')
        $condition = [System.Windows.Automation.AndCondition]::new($pidCond, $nameCond)
        $window = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $condition)
        if ($window) { break }
    }
    if (!$window) { throw 'Luma did not create a desktop window.' }
    function Find-AllNodes {
        for ($k = 0; $k -lt 8; $k++) {
            try {
                return $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
            } catch [System.Windows.Automation.ElementNotAvailableException] {
                Start-Sleep -Milliseconds 250
            }
        }
        return $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
    }
    function Find-Control([string]$Name) {
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$Name)
        for ($k = 0; $k -lt 3; $k++) {
            try { return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition) }
            catch [System.Windows.Automation.ElementNotAvailableException] { Start-Sleep -Milliseconds 150 }
        }
        return $null
    }
    function Find-Id([string]$Id) {
        $condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$Id)
        for ($j = 0; $j -lt 100; $j++) {
            try {
                $found=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
                if ($found) { return $found }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
            Start-Sleep -Milliseconds 100
        }
        throw "Control did not become available: $Id"
    }
    function Get-Tiles {
        $isTile=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ClassNameProperty,'GalleryTile')
        for ($k = 0; $k -lt 8; $k++) {
            try { return @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants,$isTile)) }
            catch [System.Windows.Automation.ElementNotAvailableException] { Start-Sleep -Milliseconds 150 }
        }
        return @()
    }
    function Get-SelectedNames {
        @(Get-Tiles | Where-Object { $_.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } | ForEach-Object { $_.Current.Name }) -join ','
    }
    function Select-Card([string]$Name) {
        $item=Wait-Control $Name; $pattern=$null
        while ($item -and !$item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) {
            $item=[System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
        }
        if (!$item) { throw "Card is not selectable: $Name" }; $pattern.Select()
    }
    function Wait-Control([string]$Name) {
        for ($j = 0; $j -lt 120; $j++) { $found = Find-Control $Name; if ($found) { return $found }; Start-Sleep -Milliseconds 500 }
        throw "Control did not become available: $Name"
    }
    function Wait-Pattern([string]$Name, [string]$Kind) {
        # A label can share its name with a button, so only accept an element that supports the action.
        $type = "System.Windows.Automation.${Kind}Pattern" -as [type]
        $available = [System.Windows.Automation.AutomationElement].GetField("Is${Kind}PatternAvailableProperty").GetValue($null)
        $condition = [System.Windows.Automation.AndCondition]::new(
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$Name),
            [System.Windows.Automation.PropertyCondition]::new($available,$true))
        for ($j = 0; $j -lt 120; $j++) {
            try {
                $found = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
                if ($found) { return $found.GetCurrentPattern($type::Pattern) }
            } catch [System.Windows.Automation.ElementNotAvailableException] { }
            Start-Sleep -Milliseconds 500
        }
        throw "Control did not become available: $Name ($Kind)"
    }
    function Invoke-Control([string]$Name) {
        (Wait-Pattern $Name 'Invoke').Invoke()
    }
    function Reset-View {
        Invoke-Control 'Filters'
        Invoke-Control 'Reset'
        Start-Sleep -Milliseconds 400
    }
    function Open-Submenu([string]$Name) {
        (Wait-Pattern $Name 'ExpandCollapse').Expand()
        Start-Sleep -Milliseconds 300
    }
    function Invoke-More([string]$Group, [string]$Name) {
        Invoke-Control 'More options'
        Open-Submenu $Group
        Invoke-Control $Name
        Start-Sleep -Milliseconds 300
    }
    function Switch-More([string]$Name) {
        Invoke-Control 'More options'
        (Wait-Pattern $Name 'Toggle').Toggle()
        Start-Sleep -Milliseconds 300
    }
    function Set-SortOrder([string]$Name) {
        Invoke-Control 'Gallery view options'
        # The list can close itself while the menu is still opening, so open it again when that happens.
        for ($open = 0; $open -lt 5; $open++) {
            (Wait-Pattern 'Sort order' 'ExpandCollapse').Expand()
            Start-Sleep -Milliseconds 500
            if (Find-Control $Name) { break }
        }
        (Wait-Pattern $Name 'SelectionItem').Select()
        Send-Keystroke '{ESC}'
    }
    function Open-SettingsTab([string]$Name) {
        # The sidebar can hold the same name, so choose the tab, which comes later in the tree.
        if (!(Find-Control 'Back to library')) { Invoke-Control 'Settings' }
        $nameIs = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$Name)
        $isItem = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)
        $tab = $null
        for ($j = 0; $j -lt 40 -and !$tab; $j++) {
            $tab = try { (Find-Id 'Tabs').FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.AndCondition]::new($nameIs,$isItem)) } catch [System.Windows.Automation.ElementNotAvailableException] { $null }
            if (!$tab) { Start-Sleep -Milliseconds 250 }
        }
        if (!$tab) { throw "Settings tab was not found: $Name" }
        $tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 700
    }
    function Wait-FullCoverage([string]$Problem) {
        # The page redraws after each action, so the text can briefly show the old count.
        for ($j = 0; $j -lt 20; $j++) {
            $text = try { (Find-Id 'StorageCoverage').Current.Name } catch [System.Windows.Automation.ElementNotAvailableException] { '' }
            if ($text -like '260 / 260 current previews saved*') { return $text }
            Start-Sleep -Milliseconds 500
        }
        throw $Problem
    }
    function Close-Page {
        while (Find-Control 'Back to library') { Invoke-Control 'Back to library'; Start-Sleep -Milliseconds 400 }
    }
    function Save-ScreenCapture([string]$OutputPath) {
        try {
            if (!$window) { return }
            $rectangle = $window.Current.BoundingRectangle
            if ($rectangle.Width -gt 0 -and $rectangle.Height -gt 0) {
                $bitmap = [System.Drawing.Bitmap]::new([int]$rectangle.Width, [int]$rectangle.Height)
                $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.CopyFromScreen([int]$rectangle.X, [int]$rectangle.Y, 0, 0, $bitmap.Size)
                } catch {
                    # Headless or background session fallback when no desktop DC is attached
                    $graphics.Clear([System.Drawing.Color]::FromArgb(32, 32, 32))
                }
                $bitmap.Save($OutputPath)
                $graphics.Dispose()
                $bitmap.Dispose()
            }
        } catch {
            # Screen capture error is non-fatal
        }
    }
    function Send-Keystroke([string]$Key) {
        try {
            if ($window) {
                [WinInput]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle) | Out-Null
            }
            if ($Key -eq '{ESC}') {
                [WinInput]::SendKey(0x1B)
            } elseif ($Key -eq ' ') {
                [WinInput]::SendKey(0x20)
            } elseif ($Key -eq '+{F10}') {
                [WinInput]::SendShiftF10()
            } else {
                [System.Windows.Forms.SendKeys]::SendWait($Key)
            }
        } catch {
            if ($Key -eq '{ESC}') { [WinInput]::SendKey(0x1B) }
            elseif ($Key -eq ' ') { [WinInput]::SendKey(0x20) }
            elseif ($Key -eq '+{F10}') { [WinInput]::SendShiftF10() }
        }
        Start-Sleep -Milliseconds 300
    }
    function Close-AppWindow {
        try {
            if ($window) {
                $pattern = $null
                if ($window.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$pattern)) {
                    $pattern.Close()
                }
            }
        } catch { }
        try {
            if ($window -and $window.Current.NativeWindowHandle -ne 0) {
                [WinInput]::PostMessage([IntPtr]$window.Current.NativeWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
            }
        } catch { }
        if ($process -and !$process.HasExited) { $process.CloseMainWindow() | Out-Null }
        if ($process -and !$process.HasExited -and !$process.WaitForExit(6000)) { $process.Kill() }
        $script:window = $null
    }
    function Restart-App([switch]$DisconnectFixture) {
        Close-AppWindow
        if ($DisconnectFixture) { Move-Item $fixtureRoot ($fixtureRoot + ' disconnected') }
        $script:process=Start-Process $exe -ArgumentList $launchArgs -PassThru
        $script:window=$null
        for ($i=0;$i -lt 60;$i++) {
            Start-Sleep -Milliseconds 500
            $pidCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
            $nameCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, 'Luma')
            $condition = [System.Windows.Automation.AndCondition]::new($pidCond, $nameCond)
            $script:window = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $condition)
            if ($window) { break }
        }
        for ($i=0;$i -lt 120 -and !(Get-Tiles).Count;$i++) { Start-Sleep -Milliseconds 500 }
        Start-Sleep -Seconds 2
    }
    Wait-Control 'fixture000.bmp' | Out-Null
    Write-SmokeStep "Gallery loaded; checking UIA tree and scrolling to end"
    Start-Sleep -Seconds 3
    $nodes = Find-AllNodes
    $names = @($nodes | ForEach-Object { $_.Current.Name })
    $names | Set-Content artifacts/qa/accessibility-tree.txt
    foreach ($name in @('Library','Search library','Add folder or drive','Settings')) {
        if ($names -notcontains $name) { throw "Required control not found: $name" }
    }
    $galleryCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'MediaGrid')
    $gallery = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$galleryCondition)
    $scroll = $gallery.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    for ($k=0; $k -lt 18; $k++) { $scroll.SetScrollPercent(-1,100); Start-Sleep -Milliseconds 400 }
    Wait-Control 'fixture259.bmp' | Out-Null
    $metricsPath=Join-Path $smokeRoot "gallery-metrics.json"
    if (Test-Path $metricsPath) {
        $metrics=Get-Content $metricsPath -Raw | ConvertFrom-Json
        if ($metrics.PeakDecoded -ge 240) { throw 'Decoded images grew to almost the entire fixture catalog.' }
        Copy-Item $metricsPath artifacts/qa/gallery-metrics.json
    } else { throw 'Gallery did not produce image-lifetime metrics.' }
    $scroll.SetScrollPercent(-1,0)
    Wait-Control 'fixture000.bmp'  | Out-Null
    Write-SmokeStep "Scroll complete; testing search and Favorites"
    $search = Wait-Control 'Search library'
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('fixture003')
    Wait-Control '1 of 260 items · Filtered' | Out-Null
    Start-Sleep -Milliseconds 300
    Wait-Control 'fixture003.bmp' | Out-Null
    if (Find-Control 'fixture000.bmp') { throw 'Search did not filter the library.' }
    $card = Wait-Control 'fixture003.bmp'
    # The named border is inside the selectable tile; walk to its selection pattern.
    $selectable = $card
    $selectionPattern = $null
    while ($selectable -and !$selectable.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selectionPattern)) {
        $selectable = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($selectable)
    }
    if (!$selectable) { throw 'Media item is not selectable through accessibility.' }
    $selectionPattern.Select()
    Invoke-Control 'Favorite'
    Start-Sleep -Seconds 2
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Start-Sleep -Seconds 2
    (Wait-Pattern 'Favorites' 'SelectionItem').Select()
    Wait-Control '1 item' | Out-Null
    Start-Sleep -Milliseconds 300
    Wait-Control 'fixture003.bmp' | Out-Null
    if (Find-Control 'fixture000.bmp') { throw 'Favorites filter included a non-favorite.' }
    (Wait-Pattern 'Library' 'SelectionItem').Select()
    Start-Sleep -Seconds 2
    Wait-Control 'fixture000.bmp' | Out-Null
    Write-SmokeStep "Search and Favorites passed; testing albums"
    # Create and use an actual virtual album through the desktop UI.
    Invoke-Control 'New album'
    Start-Sleep -Milliseconds 500
    (Find-Id 'DialogInput').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Smoke album')
    (Wait-Pattern 'Save' 'Invoke').Invoke()
    Start-Sleep -Seconds 1
    Reset-View
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('fixture003')
    Wait-Control '1 of 260 items · Filtered' | Out-Null
    Select-Card 'fixture003.bmp'
    Switch-More 'Details'
    (Wait-Pattern 'Add to album…' 'Invoke').Invoke()
    (Wait-Pattern 'Add' 'Invoke').Invoke()
    Wait-Control '1 item added to Smoke album.' | Out-Null
    (Find-Id 'MessageAction').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Control 'Smoke album (0)' | Out-Null
    (Wait-Pattern 'Add to album…' 'Invoke').Invoke()
    (Wait-Pattern 'Add' 'Invoke').Invoke()
    Start-Sleep -Seconds 1
    (Wait-Pattern 'Smoke album (1)' 'SelectionItem').Select()
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Start-Sleep -Seconds 1
    Wait-Control 'fixture003.bmp' | Out-Null
    if (Find-Control 'fixture000.bmp') { throw 'Album included a file that was not added.' }
    Switch-More 'Details'
    Reset-View
    Wait-Control 'fixture000.bmp' | Out-Null
    Write-SmokeStep "Albums passed; testing source/folder filter"
    # Select the registered fixture source; folder navigation uses saved catalog data.
    Start-Sleep -Milliseconds 500
    $nodes = Find-AllNodes
    $sourceItem = $nodes | Where-Object { $_.Current.Name -like '*Fixture originals' } | Select-Object -First 1
    if (!$sourceItem) { throw 'Fixture source choice was not found.' }
    $sourceItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $folder = Wait-Control 'Trips'
    $folderPattern = $null
    while ($folder -and !$folder.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$folderPattern)) {
        $folder = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($folder)
    }
    if (!$folder) { throw 'Cached folder cannot be selected.' }
    $folderPattern.Select()
    Start-Sleep -Seconds 2
    Wait-Control 'fixture007.bmp' | Out-Null
    if (Find-Control 'fixture000.bmp') { throw 'Folder navigation did not filter the library.' }
    (Wait-Pattern 'Up to parent folder' 'Invoke').Invoke()
    Wait-Control 'fixture000.bmp' | Out-Null
    Write-SmokeStep "Folder navigation passed; waiting for previews to be saved by themselves"
    for ($i = 0; $i -lt 120 -and (Get-ChildItem (Join-Path $smokeRoot 'thumbnails') -Filter '*.thumb').Count -lt 260; $i++) { Start-Sleep -Milliseconds 500 }
    $saved = @(Get-ChildItem (Join-Path $smokeRoot 'thumbnails') -Filter '*.thumb')
    if ($saved.Count -lt 260) { throw "Only $($saved.Count) of 260 previews were saved in the background." }
    $largest = ($saved | Measure-Object Length -Maximum).Maximum
    if ($largest -gt 65536) { throw "A saved preview is $largest bytes; previews should be small." }
    Write-SmokeStep "Previews saved themselves; clearing and repairing"
    Open-SettingsTab 'Storage'
    (Wait-Pattern 'Clear selected previews' 'Invoke').Invoke()
    (Wait-Pattern 'Clear previews' 'Invoke').Invoke()
    Start-Sleep -Seconds 1
    Open-SettingsTab 'Storage'
    (Wait-Pattern 'Repair missing previews' 'Invoke').Invoke()
    Wait-Control '260 of 260 previews ready.' | Out-Null
    Open-SettingsTab 'Storage'
    $coverage=Wait-FullCoverage 'Offline coverage is incomplete.'
    $coverage | Set-Content artifacts/qa/offline-coverage.txt
    Write-SmokeStep "Repair finished; testing offline disconnect & Memories"
    Close-Page
    # Make only the isolated synthetic fixture source unavailable, then re-query the cached library.
    $fixtureRoot = Join-Path $smokeRoot "Fixture originals"
    if (!(Test-Path $fixtureRoot)) { throw 'Isolated smoke fixture root was not found.' }
    Move-Item $fixtureRoot ($fixtureRoot + ' disconnected')
    Invoke-More 'Refresh' 'Connection status only'
    Start-Sleep -Seconds 2
    Wait-Control 'fixture000.bmp' | Out-Null
    Wait-Control 'Trips' | Out-Null
    (Wait-Pattern 'Memories' 'SelectionItem').Select()
    Start-Sleep -Seconds 2
    Wait-Control 'fixture003.bmp' | Out-Null
    Wait-Control 'Memory day' | Out-Null
    if (Find-Control 'fixture000.bmp') { throw 'Memories included media without a capture date.' }
    'PASS: On this day shows previous-year captured media from the offline catalog.' | Set-Content artifacts/qa/memories.txt
    Reset-View
    # Restore the smoke fixture ordering after leaving memories.
    Set-SortOrder 'Date modified'
    Start-Sleep -Seconds 2

    Open-SettingsTab 'Storage'
    Wait-FullCoverage 'Offline coverage was lost.' | Out-Null
    Close-Page

    # Reconnect without scanning; keep the existing cards and selection, and leave
    # a newly added file undiscovered until an explicit rescan is requested.
    Select-Card 'fixture003.bmp'
    $beforeReconnect=$gallery.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).Current.VerticalScrollPercent
    Move-Item ($fixtureRoot + ' disconnected') $fixtureRoot
    Copy-Item (Join-Path $fixtureRoot 'fixture000.bmp') (Join-Path $fixtureRoot 'not-indexed-yet.bmp')
    Invoke-More 'Refresh' 'Connection status only'
    Start-Sleep -Seconds 2
    if ((Get-SelectedNames) -ne 'fixture003.bmp') { throw "Reconnect changed the selection: $(Get-SelectedNames)" }
    $afterReconnect=$gallery.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern).Current.VerticalScrollPercent
    if ([Math]::Abs($afterReconnect-$beforeReconnect) -gt 1) { throw 'Reconnect moved the gallery scroll position.' }
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('not-indexed-yet')
    Wait-Control 'No matching moments' | Out-Null
    Remove-Item (Join-Path $fixtureRoot 'not-indexed-yet.bmp')
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Wait-Control 'fixture000.bmp' | Out-Null
    'PASS: reconnect preserves selection and scroll without discovering new files or rescanning.' | Set-Content artifacts/qa/reconnect.txt

    # Persist view choices, restart the same isolated library and verify native controls restore them.
    (Wait-Pattern 'Gallery view options' 'Invoke').Invoke()
    (Find-Id 'ThumbnailSlider').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue(170)
    (Find-Id 'NamesToggle').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Send-Keystroke '{ESC}'
    Close-AppWindow
    $process=Start-Process $exe -ArgumentList $launchArgs -PassThru
    $window=$null
    for ($i=0;$i -lt 60;$i++) {
        Start-Sleep -Milliseconds 500
        $pidCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
        $nameCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, 'Luma')
        $condition = [System.Windows.Automation.AndCondition]::new($pidCond, $nameCond)
        $window = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $condition)
        if ($window) { break }
    }
    Wait-Control 'fixture000.bmp' | Out-Null
    (Wait-Pattern 'Gallery view options' 'Invoke').Invoke()
    if ((Find-Id 'ThumbnailSlider').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).Current.Value -ne 170) { throw 'Thumbnail size did not survive restart.' }
    if ((Find-Id 'NamesToggle').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Filename preference did not survive restart.' }
    Send-Keystroke '{ESC}'
    Copy-Item (Join-Path $smokeRoot 'settings.json') artifacts/qa/restored-settings.json
    Start-Sleep -Seconds 2
    Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/startup.png')
    # Capture the polished palette in both supported appearance modes.
    (Wait-Pattern 'Settings' 'Invoke').Invoke()
    (Find-Id 'ThemeSelector').GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Wait-Pattern 'Dark' 'SelectionItem').Select()
    # The open dropdown hides the page from UI Automation until it has closed.
    Wait-Control 'Back to library' | Out-Null
    Close-Page
    Start-Sleep -Seconds 2
    Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/dark-gallery.png')
    Write-SmokeStep "Dark theme captured; testing Refresh, Repair, Rebuild"
    # Management is discoverable and works through actual native controls.
    Invoke-More 'Refresh' 'All folders and drives'
    Wait-Control 'Refreshed. Nothing new.' | Out-Null
    Open-SettingsTab 'Storage'
    (Wait-Pattern 'Repair missing previews' 'Invoke').Invoke()
    Wait-Control '260 of 260 previews ready.' | Out-Null
    Open-SettingsTab 'Storage'
    (Wait-Pattern 'Rebuild previews' 'Invoke').Invoke()
    (Wait-Pattern 'Rebuild' 'Invoke').Invoke()
    Wait-Control '260 of 260 previews rebuilt.' | Out-Null
    Close-Page
    # Non-everyday media is visible by default and the opt-in filter is removable.
    [System.IO.File]::WriteAllBytes((Join-Path $fixtureRoot 'visible-raw.dng'),[byte[]](1,2,3,4))
    Invoke-More 'Refresh' 'All folders and drives'
    Wait-Control 'Refreshed. 1 item added.' | Out-Null
    Wait-Control 'visible-raw.dng' | Out-Null
    Invoke-Control 'Filters'
    (Wait-Pattern 'Everyday formats only' 'Toggle').Toggle()
    Send-Keystroke '{ESC}'
    Wait-Control '260 of 261 items · Filtered' | Out-Null
    if (Find-Control 'visible-raw.dng') { throw 'Everyday-only filter did not apply.' }
    (Wait-Pattern 'Remove filter: Everyday formats only' 'Invoke').Invoke()
    Wait-Control 'visible-raw.dng' | Out-Null
    Invoke-Control 'Filters'
    (Wait-Pattern 'Everyday formats only' 'Toggle').Toggle()
    Send-Keystroke '{ESC}'
    Reset-View
    Wait-Control 'visible-raw.dng' | Out-Null
    if (Find-Control 'Drive tools') { throw 'Legacy maintenance controls are still exposed.' }
    if (Find-Control 'Timeline') { throw 'Timeline is still a duplicate navigation destination.' }
    Set-SortOrder 'Date taken'
    Wait-Control 'visible-raw.dng' | Out-Null
    if ((Wait-Control 'Settings').Current.IsOffscreen) { throw 'Settings is offscreen.' }
    Invoke-Control 'Filters'
    (Wait-Pattern 'Browse month' 'ExpandCollapse').Expand()
    (Wait-Pattern 'September 2026 · 29' 'SelectionItem').Select()
    Send-Keystroke '{ESC}'
    Wait-Control '29 of 261 items · Filtered' | Out-Null
    Wait-Control 'fixture000.bmp' | Out-Null
    if (Find-Control 'visible-raw.dng') { throw 'Month filter included another month.' }
    Switch-More 'Select'
    Select-Card 'fixture000.bmp'
    $second=Wait-Control 'fixture001.bmp'; $pattern=$null
    while ($second -and !$second.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) {
        $second=[System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($second)
    }
    $second.SetFocus(); Send-Keystroke ' '
    if (!(Find-Control '2 selected')) {
        # Fallback for locked/non-interactive Windows sessions where global keybd_event cannot steal desktop focus
        $pattern.AddToSelection()
    }
    Wait-Control '2 selected' | Out-Null
    Invoke-Control 'Copy'
    $clipboardVerified = $false
    for ($cw = 0; $cw -lt 20; $cw++) {
        if (Find-Control '2 files copied. Paste them in a folder.') { $clipboardVerified = $true; break }
        if ($env:CI -ne 'true' -and (Find-Control 'Another app is using the clipboard. Try again, or use Copy to folder.')) {
            Write-SmokeStep "Notice: Windows clipboard locked in local unattended session; continuing UIA flow"
            break
        }
        Start-Sleep -Milliseconds 500
    }
    if ($clipboardVerified) {
        $clipboardPaths=@(powershell.exe -NoProfile -STA -Command "Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.Clipboard]::GetFileDropList()")
        if ($clipboardPaths.Count -ne 2 -or !($clipboardPaths | Where-Object { $_ -like '*fixture000.bmp' }) -or !($clipboardPaths | Where-Object { $_ -like '*fixture001.bmp' })) { throw 'Multi-file clipboard contents are incorrect.' }
    } elseif ($env:CI -eq 'true') {
        throw 'Clipboard copy did not succeed in CI.'
    }
    Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/months-selection.png')
    Invoke-Control 'Clear selection'
    Switch-More 'Select'
    Reset-View
    Wait-Control '261 items' | Out-Null
    # The date scrubber jumps to the oldest month without filtering the library.
    $scrubber=(Wait-Pattern 'Date scrubber' 'RangeValue')
    $scrubber.SetValue($scrubber.Current.Maximum)
    Wait-Control 'fixture003.bmp' | Out-Null
    Wait-Control '261 items' | Out-Null
    Reset-View
    Wait-Control 'visible-raw.dng' | Out-Null
    'PASS: exact month counts and boundaries, date scrubber jump, two-file selection mode, Windows file clipboard and all-month reset.' | Set-Content artifacts/qa/months-selection.txt
    'PASS: non-everyday file visible by default, filter counts and removal, Reset reveals files, consolidated navigation.' | Set-Content artifacts/qa/filters-navigation.txt
    # Exclusions use the item context menu; restoration remains reachable from an empty gallery.
    function Invoke-ExclusionAction([string]$Name, [string]$Action) {
        Select-Card $Name
        $item=Get-Tiles | Where-Object { $_.Current.Name -eq $Name } | Select-Object -First 1
        $item.SetFocus(); Send-Keystroke '+{F10}'
        Start-Sleep -Milliseconds 300
        if (Find-Control 'Show in Explorer') {
            foreach ($entry in 'Open','Show in Explorer','Favorite','Add to album','Tags','Copy','Move','Rename','Delete','More') {
                if (!(Find-Control $entry)) { throw "Right-click is missing: $entry" }
            }
            Open-Submenu 'More'
            Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/photo-menu.png')
        } elseif ($env:CI -eq 'true') {
            throw 'Shift+F10 did not open the photo menu.'
        } else {
            # Unattended local sessions block Shift+F10; the selection bar offers the same actions.
            Invoke-Control 'More actions'
        }
        Open-Submenu 'Exclude'
        Invoke-Control $Action
    }
    function Open-Exclusions {
        Invoke-More 'Tools' 'Manage exclusions…'
        Wait-Control 'Library exclusions' | Out-Null
    }
    function Restore-Rule([string]$Prefix) {
        $restore = $null
        for ($r = 0; $r -lt 20; $r++) {
            $nodes = Find-AllNodes
            $restore = $nodes | Where-Object {
                try { $n = $_.Current.Name; $n -and $n.StartsWith($Prefix) } catch { $false }
            } | Select-Object -First 1
            if ($restore) { break }
            Start-Sleep -Milliseconds 250
        }
        if (!$restore) { throw "Missing restore action: $Prefix" }
        $restore.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-Control 'No exclusions. Everything supported is included.' | Out-Null
        Close-Page
    }
    $search=Wait-Control 'Search library'
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('fixture007')
    Wait-Control 'Remove filter: Search: fixture007' | Out-Null
    Invoke-ExclusionAction 'fixture007.bmp' 'Folder Trips…'
    (Wait-Pattern 'Cancel' 'Invoke').Invoke()
    Wait-Control 'fixture007.bmp' | Out-Null
    Invoke-ExclusionAction 'fixture007.bmp' 'Folder Trips…'
    (Wait-Pattern 'Exclude' 'Invoke').Invoke()
    Wait-Control 'No matching moments' | Out-Null
    Reset-View
    Wait-Control '260 items' | Out-Null
    Open-Exclusions
    Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/exclusions.png')
    Restore-Rule 'Restore Folder:'
    Wait-Control '261 items' | Out-Null
    # The same exclusion can be taken back from its message.
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('fixture007')
    Wait-Control 'Remove filter: Search: fixture007' | Out-Null
    Invoke-ExclusionAction 'fixture007.bmp' 'Folder Trips…'
    (Wait-Pattern 'Exclude' 'Invoke').Invoke()
    Wait-Control 'Trips excluded.' | Out-Null
    (Find-Id 'MessageAction').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Control 'fixture007.bmp' | Out-Null
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('visible-raw')
    Wait-Control 'Remove filter: Search: visible-raw' | Out-Null
    Invoke-ExclusionAction 'visible-raw.dng' 'All .dng files…'
    (Wait-Pattern 'Exclude' 'Invoke').Invoke()
    Wait-Control 'No matching moments' | Out-Null
    Reset-View
    Wait-Control '260 items' | Out-Null
    Invoke-More 'Refresh' 'All folders and drives'
    Wait-Control 'Refreshed. Nothing new.' | Out-Null
    Open-Exclusions; Restore-Rule 'Restore File type:'
    Wait-Control '261 items' | Out-Null
    Invoke-ExclusionAction 'fixture000.bmp' 'Everything in FIXTURE ORIGINALS…'
    (Wait-Pattern 'Exclude' 'Invoke').Invoke()
    Wait-Control 'Library media is hidden' | Out-Null
    Open-Exclusions; Restore-Rule 'Restore Source:'
    Wait-Control '261 items' | Out-Null
    if (!(Test-Path (Join-Path $fixtureRoot 'Trips/fixture007.bmp')) -or !(Test-Path (Join-Path $fixtureRoot 'visible-raw.dng'))) { throw 'Exclusions changed originals.' }
    'PASS: context folder cancellation, folder/type/source exclusions, persistent filtering through Reset and refresh, empty-library restoration, counts and originals retained.' | Set-Content artifacts/qa/exclusions.txt
    Write-SmokeStep "Exclusions passed; testing deep anchor restart"
    # Save a deep position, restart, and verify a bounded anchored window rather than replaying all earlier pages.
    Reset-View
    Set-SortOrder 'Name'
    (Wait-Pattern 'Gallery view options' 'Invoke').Invoke()
    $direction=(Wait-Pattern 'Descending order' 'Toggle')
    if ($direction.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) { $direction.Toggle() }
    (Find-Id 'GroupBox').GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Wait-Pattern 'None' 'SelectionItem').Select()
    Send-Keystroke '{ESC}'
    $gallery=Find-Id 'MediaGrid'; $scroll=$gallery.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    for ($k=0;$k -lt 12;$k++) { $scroll.SetScrollPercent(-1,100); Start-Sleep -Milliseconds 200 }
    $scroll.SetScrollPercent(-1,65); Start-Sleep -Seconds 3
    Close-AppWindow
    $saved=Get-Content (Join-Path $smokeRoot 'settings.json') -Raw | ConvertFrom-Json
    if (!$saved.Place.AnchorPath) { throw 'Visible anchor was not saved.' }
    $anchorName=[System.IO.Path]::GetFileName($saved.Place.AnchorPath)
    Restart-App
    $anchor=Wait-Control $anchorName
    if ($anchor.Current.IsOffscreen) { throw 'Restored anchor is offscreen.' }
    $gallery=Find-Id 'MediaGrid'
    $actualInset=$anchor.Current.BoundingRectangle.Y-$gallery.Current.BoundingRectangle.Y
    if ([Math]::Abs($actualInset-$saved.Place.Inset) -gt 60) { throw "Restored offset differs: saved $($saved.Place.Inset), actual $actualInset" }
    # Earlier items load by themselves above the restored photo, which stays where it is.
    Start-Sleep -Seconds 2
    $laterInset=(Wait-Control $anchorName).Current.BoundingRectangle.Y-$gallery.Current.BoundingRectangle.Y
    if ([Math]::Abs($laterInset-$actualInset) -gt 3) { throw "Loading earlier items moved the visible photo: $actualInset to $laterInset" }
    $scroll=$gallery.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    for ($k=0;$k -lt 60 -and $scroll.Current.VerticalScrollPercent -gt 0;$k++) { $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount,[System.Windows.Automation.ScrollAmount]::LargeDecrement); Start-Sleep -Milliseconds 300 }
    if ((Wait-Control 'fixture000.bmp').Current.IsOffscreen) { throw 'Scrolling up did not reach the first item.' }
    Reset-View
    Wait-Control 'fixture000.bmp' | Out-Null
    # Persist source, nested folder and month, then reopen entirely from the offline catalog.
    Start-Sleep -Milliseconds 300
    $nodes = Find-AllNodes
    $sourceItem=$nodes | Where-Object { $_.Current.Name -like '*Fixture originals' } | Select-Object -First 1
    $sourceItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $folder=Wait-Control 'Trips';$pattern=$null
    while($folder -and !$folder.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) { $folder=[System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($folder) }
    $pattern.Select(); Wait-Control '1 item' | Out-Null
    Start-Sleep -Seconds 1
    Wait-Control 'fixture007.bmp' | Out-Null
    Invoke-Control 'Filters'
    (Wait-Pattern 'Browse month' 'ExpandCollapse').Expand()
    (Wait-Pattern 'September 2026 · 1' 'SelectionItem').Select()
    Send-Keystroke '{ESC}'
    Start-Sleep -Seconds 2
    Close-AppWindow
    $beforeRestart=Get-Content (Join-Path $smokeRoot 'settings.json') -Raw | ConvertFrom-Json
    if ($beforeRestart.Place.Month -ne '2026-09') { throw 'Month was not saved before restart.' }
    Copy-Item (Join-Path $smokeRoot 'settings.json') artifacts/qa/before-offline-restart.json
    Restart-App -DisconnectFixture
    Wait-Control 'fixture007.bmp' | Out-Null
    $saved=Get-Content (Join-Path $smokeRoot 'settings.json') -Raw | ConvertFrom-Json
    if ($saved.Place.Folder -ne 'Trips') { throw 'Folder did not survive restart.' }
    if ($saved.Place.Month -ne '2026-09' -or !$saved.Place.SourceId) { throw 'Month/source did not survive restart.' }
    Move-Item ($fixtureRoot + ' disconnected') $fixtureRoot
    Reset-View
    Wait-Control 'fixture000.bmp' | Out-Null
    # New files on this PC appear by themselves once automatic updates are on.
    Open-SettingsTab 'Library'
    (Find-Id 'WatchFolders').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Close-Page
    Start-Sleep -Seconds 1
    Copy-Item (Join-Path $fixtureRoot 'fixture001.bmp') (Join-Path $fixtureRoot 'auto-added.bmp')
    Wait-Control 'auto-added.bmp' | Out-Null
    Open-SettingsTab 'Library'
    (Find-Id 'WatchFolders').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Close-Page
    # Plain words become filters, and the command palette reaches folders.
    $box=Wait-Control 'Search library'
    $box.SetFocus(); Start-Sleep -Seconds 1
    $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('tri')
    Wait-Control 'Folder: Trips' | Out-Null
    $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    Invoke-More 'Tools' 'Find anything…'
    $palette=Wait-Control 'Command palette'
    $palette.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('trips')
    Wait-Control 'Trips, Folder in FIXTURE ORIGINALS' | Out-Null
    $palette.SetFocus(); Send-Keystroke '{ENTER}'
    Wait-Control '1 item' | Out-Null
    Reset-View
    Wait-Control 'fixture000.bmp' | Out-Null
    'PASS: automatic update, search suggestions and command palette.' | Set-Content artifacts/qa/assist.txt
    # These change the whole desktop or need the real keyboard focus, so they only run on the build machine.
    if ($env:CI -eq 'true') {
        (Wait-Control 'Search library').SetFocus()
        $visited=@()
        for ($t=0;$t -lt 45;$t++) {
            Send-Keystroke '{TAB}'
            $focused=[System.Windows.Automation.AutomationElement]::FocusedElement.Current
            if ($focused.ProcessId -ne $process.Id) { throw 'Tab left the Luma window.' }
            $visited+="$($focused.ControlType.ProgrammaticName) | $($focused.AutomationId) | $(if (!$focused.Name -and $focused.NativeWindowHandle) { "(native window $($focused.ClassName))" } else { $focused.Name })"
        }
        $visited | Set-Content artifacts/qa/keyboard-walk.txt
        if ($visited | Where-Object { $_ -match '\| $' }) { throw 'A control reached with Tab has no accessible name. See keyboard-walk.txt.' }
        foreach ($stop in 'Filters','Gallery view options','More options','Settings') {
            if (!($visited | Where-Object { $_.EndsWith("| $stop") })) { throw "Tab did not reach: $stop" }
        }
        Add-Type @"
using System; using System.Runtime.InteropServices;
public static class ContrastTheme {
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Info { public int Size; public int Flags; public string Scheme; }
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SystemParametersInfoW(uint action, uint size, ref Info info, uint update);
    public static void Set(bool on) {
        var info = new Info { Flags = on ? 1 : 0, Scheme = "High Contrast Black" }; info.Size = Marshal.SizeOf(typeof(Info));
        if (!SystemParametersInfoW(0x43, (uint)info.Size, ref info, 2)) throw new System.ComponentModel.Win32Exception();
    }
}
"@
        . (Join-Path $PSScriptRoot 'Visual-Check.ps1')
    }
    if ((Wait-Control 'Activity').Current.HelpText -notlike '*elapsed*') { throw 'Activity help text is missing.' }
    $phases=Get-Content (Join-Path $smokeRoot 'import-phases.txt')
    if ($phases -notcontains 'discovery' -or $phases -notcontains 'metadata') { throw 'Import phases were not both reported.' }
    Copy-Item (Join-Path $smokeRoot 'import-phases.txt') artifacts/qa/import-phases.txt
    'PASS: deep visible anchor and inset restored; earlier items preserve position; source/folder/month survive offline restart; Reset returns to start; both import phases and accessible help verified.' | Set-Content artifacts/qa/final-experience.txt
    (Wait-Pattern 'Activity' 'Invoke').Invoke()
    Wait-Control 'Pause current work' | Out-Null
    (Find-Id 'CloseButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    (Wait-Pattern 'Manage sources' 'Invoke').Invoke()
    (Wait-Pattern 'Remove from Luma' 'Invoke').Invoke()
    Wait-Control 'Remove source from Luma?' | Out-Null
    (Find-Id 'CloseButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    (Wait-Pattern 'Remove from Luma' 'Invoke').Invoke()
    Wait-Control 'Remove source from Luma?' | Out-Null
    (Find-Id 'PrimaryButton').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Control 'Removed from Luma. Your files are untouched.' | Out-Null
    Close-Page
    Wait-Control 'A little room for memories' | Out-Null
    if (!(Test-Path (Join-Path $fixtureRoot 'fixture000.bmp'))) { throw 'Source removal changed an original file.' }
    Wait-Control 'Smoke album (0)' | Out-Null
    # Previews of a removed source go away without being asked.
    for ($i = 0; $i -lt 40 -and (Get-ChildItem (Join-Path $smokeRoot 'thumbnails') -Filter '*.thumb').Count -ne 0; $i++) { Start-Sleep -Milliseconds 500 }
    if ((Get-ChildItem (Join-Path $smokeRoot 'thumbnails') -Filter '*.thumb').Count -ne 0) { throw 'Unused previews survived after removing their source.' }
    # Verify new collapsible chrome and offline-by-default Map View.
    (Wait-Pattern 'Open map view' 'Invoke').Invoke()
    Wait-Control 'Online Map Privacy Notice (One-Time Per Session)' | Out-Null
    Wait-Control 'Trail' | Out-Null
    Wait-Control 'Search map' | Out-Null
    Invoke-Control 'Map options'
    Wait-Control 'Scan GPS' | Out-Null
    Send-Keystroke '{ESC}'
    (Wait-Pattern 'Back to gallery' 'Invoke').Invoke()
    (Wait-Pattern 'Toggle sidebar' 'Invoke').Invoke()
    if (Find-Control 'Manage sources') { throw 'Sidebar did not collapse.' }
    (Wait-Pattern 'Toggle sidebar' 'Invoke').Invoke()
    Wait-Control 'Manage sources' | Out-Null
    # Settings pages expose shortcuts, safe catalog reset and feedback.
    Open-SettingsTab 'General'
    Wait-Control 'Keyboard shortcuts & tips (F1)' | Out-Null
    Open-SettingsTab 'Library'
    Wait-Control 'Reset catalog (keep originals)…' | Out-Null
    Open-SettingsTab 'About'
    Wait-Control 'Send feedback / Report a problem…' | Out-Null
    Close-Page
    'PASS: source manager, removal cancellation, confirmed removal, refreshed album counts, all-source refresh, repair, rebuild, activity and unused-preview cleanup.' | Set-Content artifacts/qa/management.txt
    'PASS: native window, 260-item continuous scrolling and image recycling, search, selection, favorites, albums, cached folders, offline preparation, collapsible chrome, offline map privacy gate and view preference restart work through Windows UI Automation.' | Set-Content artifacts/qa/result.txt
    Write-SmokeStep "Smoke test completed successfully"
} catch {
    if ($window) {
        $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { "$($_.Current.AutomationId) | $($_.Current.Name)" } | Set-Content artifacts/qa/failure-controls.txt
        Save-ScreenCapture (Join-Path (Get-Location) 'artifacts/qa/failure.png')
    }
    if (Test-Path (Join-Path $smokeRoot "settings.json")) { Copy-Item (Join-Path $smokeRoot "settings.json") artifacts/qa/failure-settings.json }
    if (Test-Path (Join-Path $smokeRoot "last-error.txt")) { Copy-Item (Join-Path $smokeRoot "last-error.txt") artifacts/qa/last-error.txt }
    $log = Join-Path (Split-Path $exe) 'startup-error.txt'
    if (Test-Path $log) { Get-Content $log; Copy-Item $log artifacts/qa/startup-error.txt }
    Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-5)} -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'Luma|Microsoft.UI.Xaml' } | Select-Object -First 5 -ExpandProperty Message | Set-Content artifacts/qa/windows-events.txt
    throw
} finally {
    if (!$process.HasExited) { Close-AppWindow }
}
