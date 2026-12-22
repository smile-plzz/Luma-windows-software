using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Luma.App;

/// <summary>
/// Short messages with at most one button. A message appears only when the result cannot be seen in the
/// gallery already; everything else goes to Activity. Errors stay until they are closed.
/// </summary>
public sealed partial class MainWindow
{
    private sealed record MessageAction(string Label, Func<Task> Run);

    private MessageAction? toastAction, errorAction;
    private Func<Task>? undo;

    /// <summary>Records something in Activity without interrupting.</summary>
    private void Note(string text)
    {
        recentActivity.Enqueue($"{DateTime.Now:t} · {text}");
        while (recentActivity.Count > 20) recentActivity.Dequeue();
    }

    private void Notify(string text, bool error = false, MessageAction? action = null)
    {
        Note(text);
        if (!error) { Notice.IsOpen = false; ShowToast(text, action); return; }
        HideToast();
        errorAction = action;
        NoticeButton.Content = action?.Label;
        NoticeButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        Notice.Message = text;
        Notice.Severity = InfoBarSeverity.Error;
        Notice.IsOpen = true;
        PlaceMessages();
        if (MapOverlay.Visibility == Visibility.Visible && MapNotice is not null)
        {
            MapNotice.Message = text;
            MapNotice.Severity = InfoBarSeverity.Error;
            MapNotice.IsOpen = true;
        }
    }

    /// <summary>Reports a change that can be taken back, with the Undo button or Ctrl+Z.</summary>
    private void NotifyUndo(string text, Func<Task> takeBack, bool visible = true, bool error = false)
    {
        undo = takeBack;
        if (visible) Notify(text, error, new("Undo", Undo)); else Note(text);
    }

    private Task Undo()
    {
        var takeBack = undo;
        undo = null;
        return takeBack is null ? Task.CompletedTask : Guard(takeBack, true);
    }

    private MessageAction ShowActivityAction => new("Show", () => { ShowActivity(this, new RoutedEventArgs()); return Task.CompletedTask; });

    private static string Items(long count) => $"{count:N0} {(count == 1 ? "item" : "items")}";
    private static string Files(long count) => $"{count:N0} {(count == 1 ? "file" : "files")}";

    private async void UndoShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (undo is null || !HandleShortcut(e)) return;
        HideToast();
        await Undo();
    }

    private async void ToastButtonClick(object sender, RoutedEventArgs e)
    {
        var action = toastAction;
        HideToast();
        if (action is not null) await Guard(action.Run);
    }

    private async void NoticeButtonClick(object sender, RoutedEventArgs e)
    {
        var action = errorAction;
        Notice.IsOpen = false;
        if (action is not null) await Guard(action.Run);
    }

    private void ShowToast(string text, MessageAction? action)
    {
        ToastText.Text = text;
        toastAction = action;
        ToastButton.Content = action?.Label;
        ToastButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        PlaceMessages();
        if (Toast.Visibility != Visibility.Visible)
        {
            Toast.Visibility = Visibility.Visible;
            AnimatePanelEntrance(Toast, 0f, 12f, 160);
        }
        // Longer messages stay longer: about 60 ms per character. A button needs time to be reached.
        toastTimer.Stop();
        toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(text.Length * 60, action is null ? 4000 : 8000, 10000));
        toastTimer.Start();
        (FrameworkElementAutomationPeer.FromElement(ToastText) ?? FrameworkElementAutomationPeer.CreatePeerForElement(ToastText))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>Centres messages over the gallery and keeps them above the selection bar.</summary>
    private void PlaceMessages()
    {
        var onMap = MapOverlay.Visibility == Visibility.Visible;
        var barShown = SelectionBar.Visibility == Visibility.Visible && !PageOpen;
        double left = 16, right = 16;
        if (!onMap && !PageOpen && GalleryList.ActualWidth > 0)
        {
            // The date bar and Details are beside the photos, so centre over the photos only.
            left = Math.Max(16, GalleryList.TransformToVisual(MainCanvas).TransformPoint(new(0, 0)).X);
            right = Math.Max(16, MainCanvas.ActualWidth - left - GalleryList.ActualWidth);
        }
        foreach (var message in new FrameworkElement[] { Toast, Notice })
        {
            Grid.SetColumn(message, onMap ? 0 : 1);
            Grid.SetColumnSpan(message, onMap ? 2 : 1);
            message.Margin = new Thickness(left, 0, right, onMap ? 112 : barShown ? 80 : 24);
        }
    }

    private void HideToast()
    {
        toastTimer.Stop();
        toastAction = null;
        Toast.Visibility = Visibility.Collapsed;
    }

    private void ToastPointerEntered(object sender, PointerRoutedEventArgs e) => toastTimer.Stop();
    private void ToastPointerExited(object sender, PointerRoutedEventArgs e) => toastTimer.Start();
    private void ToastGotFocus(object sender, RoutedEventArgs e) => toastTimer.Stop();
    private void ToastLostFocus(object sender, RoutedEventArgs e) { if (Toast.Visibility == Visibility.Visible) toastTimer.Start(); }
}
