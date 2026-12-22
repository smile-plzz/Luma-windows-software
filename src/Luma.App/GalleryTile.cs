using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

public enum TileAction { Select, Add, Remove, Open }

/// <summary>One photo in the gallery. Screen readers see a list item that can be selected and opened.</summary>
public sealed partial class GalleryTile : StackPanel
{
    /// <summary>Set by the window, which owns the selection.</summary>
    public static Action<MediaCard, TileAction>? Requested { get; set; }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(GalleryTile owner) : FrameworkElementAutomationPeer(owner), ISelectionItemProvider, IInvokeProvider
    {
        private MediaCard? Card => ((GalleryTile)Owner).DataContext as MediaCard;
        private void Ask(TileAction action) { if (Card is { } card) Requested?.Invoke(card, action); }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string GetClassNameCore() => nameof(GalleryTile);
        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface is PatternInterface.SelectionItem or PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);

        public bool IsSelected => Card?.IsSelected == true;
        public IRawElementProviderSimple? SelectionContainer => null;
        public void Select() => Ask(TileAction.Select);
        public void AddToSelection() => Ask(TileAction.Add);
        public void RemoveFromSelection() => Ask(TileAction.Remove);
        public void Invoke() => Ask(TileAction.Open);
    }
}
