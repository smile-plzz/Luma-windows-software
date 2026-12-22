# Drives the real app with about 300,000 items: month jumps must be quick, and photos must stay in place
# while later months load above them. Uses UI Automation only, never the keyboard or mouse.
param([Parameter(Mandatory=$true)][string]$Executable, [int]$JumpLimit = 300)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class TestWindow {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
"@
$Element = [System.Windows.Automation.AutomationElement]; $Below = [System.Windows.Automation.TreeScope]::Descendants
$Amount = [System.Windows.Automation.ScrollAmount]
$exe = (Resolve-Path $Executable).Path
$out = Join-Path (Get-Location) 'artifacts/qa/timeline'
New-Item -ItemType Directory -Force $out | Out-Null
$session = [Guid]::NewGuid().ToString('N')
$root = Join-Path $env:TEMP "Luma-smoke-$session"
$report = @()

function Start-Luma {
    $script:process = Start-Process $exe -ArgumentList '--smoke-test',"--smoke-session=$session" -PassThru
    $mine = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($Element::ProcessIdProperty, $process.Id),
        [System.Windows.Automation.PropertyCondition]::new($Element::NameProperty, 'Luma'))
    for ($i = 0; $i -lt 240; $i++) {
        Start-Sleep -Milliseconds 250
        if ($process.HasExited) { throw 'Luma closed during startup.' }
        $script:window = $Element::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $mine)
        if ($window -and (Find 'ClassName' 'GalleryTile')) { break }
    }
    if (!$window) { throw 'Luma did not create a window.' }
    $script:handle = [IntPtr]$window.Current.NativeWindowHandle
    [TestWindow]::SetWindowPos($handle, [IntPtr]1, 40, 40, 1280, 850, 0x10) | Out-Null
    Start-Sleep -Seconds 2
}
function Stop-Luma {
    if (!$process -or $process.HasExited) { return }
    try { $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
    if (!$process.WaitForExit(10000)) { $process.Kill(); $process.WaitForExit() }
}
function Find([string]$Property, [string]$Value) {
    $window.FindFirst($Below, [System.Windows.Automation.PropertyCondition]::new($Element::"${Property}Property", $Value))
}
function Get-Tiles {
    # Photos fully on screen, from the top. Windows reports a cut-off photo's visible part only, so those are
    # left out. Containers change while scrolling, so a failed read is repeated.
    $shown = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($Element::ClassNameProperty, 'GalleryTile'),
        [System.Windows.Automation.PropertyCondition]::new($Element::IsOffscreenProperty, $false))
    for ($try = 0; $try -lt 80; $try++) {
        try {
            $view = (Find 'AutomationId' 'MediaGrid').Current.BoundingRectangle
            $tiles = @($window.FindAll($Below, $shown) | ForEach-Object { $c = $_.Current; $r = $c.BoundingRectangle; if (!$r.IsEmpty -and $r.Y -gt $view.Y + 1 -and $r.Bottom -lt $view.Bottom - 1) { [pscustomobject]@{ Name = $c.Name; X = $r.X; Y = $r.Y } } } | Sort-Object Y, X)
            if ($tiles.Count) { return $tiles }
        } catch { }
        Start-Sleep -Milliseconds 50
    }
    throw 'No photos are visible.'
}
function Save-Picture([string]$Name) {
    $r = $window.Current.BoundingRectangle
    $bitmap = [System.Drawing.Bitmap]::new([int]$r.Width, [int]$r.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap); $dc = $graphics.GetHdc()
    [TestWindow]::PrintWindow($handle, $dc, 2) | Out-Null
    $graphics.ReleaseHdc($dc); $bitmap.Save((Join-Path $out "$Name.png")); $graphics.Dispose(); $bitmap.Dispose()
}
function Compare-Tiles($Before, $After, [string]$When) {
    # Photos seen both times must have moved by the same distance and stayed in their column.
    $moves = @(foreach ($old in $Before) {
        $new = $After | Where-Object Name -eq $old.Name | Select-Object -First 1
        if (!$new) { continue }
        if ([Math]::Abs($new.X - $old.X) -gt 2) { throw "$When moved $($old.Name) sideways." }
        $new.Y - $old.Y
    })
    if (!$moves.Count) { throw "$When replaced every photo on screen." }
    $range = $moves | Measure-Object -Minimum -Maximum
    if ($range.Maximum - $range.Minimum -gt 3) { throw "$When changed the space between photos." }
    return $range.Maximum
}

try {
    Start-Luma; Stop-Luma
    python (Join-Path $PSScriptRoot 'fill_library.py') $root
    if ($LASTEXITCODE) { throw 'The test library could not be filled.' }
    foreach ($layout in 'Uniform','Adaptive') {
        $settings = Get-Content (Join-Path $root 'settings.json') -Raw | ConvertFrom-Json
        $settings.LayoutMode = $layout; $settings.WelcomeSeen = $true; $settings.RememberPlace = $false
        $settings | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $root 'settings.json') -Encoding utf8
        $log = Join-Path $root 'month-jumps.txt'
        if (Test-Path $log) { Remove-Item $log }
        Start-Luma
        $bar = (Find 'Name' 'Date scrubber').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
        if ($bar.Current.Maximum -lt 300) { throw 'The date bar does not cover the whole library.' }
        foreach ($month in 40, 122, 200, 334, 60) {
            $bar.SetValue($month)
            Start-Sleep -Milliseconds 900
            $first = Get-Tiles
            Start-Sleep -Milliseconds 1200
            $later = Get-Tiles
            if ([Math]::Abs((Compare-Tiles $first $later "$layout, month ${month}: loading more")) -gt 2) { throw "$layout, month ${month}: photos moved while more loaded." }
            if ($bar.Current.Value -ne $month) { throw "$layout, month ${month}: the bar shows month $($bar.Current.Value)." }
        }
        # The last of several quick choices wins.
        20, 250, 90, 300, 150 | ForEach-Object { $bar.SetValue($_) }
        Start-Sleep -Seconds 3
        if ($bar.Current.Value -ne 150) { throw "$layout, quick choices: the bar shows month $($bar.Current.Value)." }
        Save-Picture "$layout-jump"
        $scroll = (Find 'AutomationId' 'MediaGrid').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        $before = Get-Tiles; $start = $bar.Current.Value
        for ($step = 0; $step -lt 90; $step++) {
            1..6 | ForEach-Object { $scroll.Scroll($Amount::NoAmount, $Amount::SmallDecrement) }
            Start-Sleep -Milliseconds 120
            $after = Get-Tiles
            Compare-Tiles $before $after "$layout, scrolling up, step $step" | Out-Null
            $before = $after
        }
        Start-Sleep -Milliseconds 600
        if ($bar.Current.Value -ge $start) { throw "$layout, scrolling up did not reach a later month." }
        if (!(Find 'AutomationId' 'BackToStart')) { throw 'Back to newest is missing.' }
        (Find 'AutomationId' 'BackToStart').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 2
        if ($bar.Current.Value -ne 0) { throw 'Back to newest did not reach the newest month.' }
        $times = @(Get-Content $log | ForEach-Object { [int]($_ -split ' ')[1] })
        $middle = ($times | Sort-Object)[[int][Math]::Floor($times.Count / 2)]
        $report += "$layout month jumps: $($times -join ', ') ms, median $middle ms"
        if ($middle -gt $JumpLimit) { throw "Month jumps are too slow: $($report[-1])" }
        Stop-Luma
    }
    $report += 'PASS: about 300,000 items, quick month jumps, steady photos while later months load above, last choice wins, Back to newest.'
} catch {
    if ($process -and !$process.HasExited) { try { Save-Picture 'failure' } catch { } }
    if (Test-Path (Join-Path $root 'last-error.txt')) { Copy-Item (Join-Path $root 'last-error.txt') $out }
    throw
} finally {
    $report | Tee-Object (Join-Path $out 'timeline.txt')
    Stop-Luma
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
}
