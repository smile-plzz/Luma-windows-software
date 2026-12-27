using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>A focusable panel that can choose its mouse pointer, for drawing and resize handles.</summary>
public sealed partial class CursorHost : Grid
{
    private InputSystemCursorShape? cursor;

    public CursorHost() => IsTabStop = true;

    public InputSystemCursorShape? Cursor
    {
        get => cursor;
        set
        {
            if (cursor == value) return;
            cursor = value;
            ProtectedCursor = value is { } shape ? InputSystemCursor.Create(shape) : null;
        }
    }

    // A plain panel is invisible to screen readers.
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
