using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Luma.App;
public sealed partial class MainWindow
{
    private MediaCard? contextCard;
    private void ExclusionMenuClosed(object sender,object e)=>contextCard=null;
    private async void ExcludeFolder(object sender,RoutedEventArgs e)=>await Guard(()=>ExcludeSelected("folder"));
    private async void ExcludeSource(object sender,RoutedEventArgs e)=>await Guard(()=>ExcludeSelected("source"));
    private async void ExcludeType(object sender,RoutedEventArgs e)=>await Guard(()=>ExcludeSelected("type"));
    private async Task ExcludeSelected(string kind)
    {
        if(operation || scanning) { Notify("Luma is still working. Pause it before changing exclusions.", action: ShowActivityAction); return; }
        var media=(contextCard ?? PrimarySelectedCard())?.Item.Media;
        if(media is null) { Notify("Select a photo or video first."); return; }
        var value=kind=="type" ? Path.GetExtension(media.RelativePath) : kind=="folder" ? Path.GetDirectoryName(media.RelativePath) ?? "" : "";
        if(kind=="folder" && value.Length==0)kind="source";
        await Guard(()=>ConfirmExclusion(new(kind,kind=="type" ? "" : media.SourceId,value)),true);
    }
    private async Task ConfirmExclusion(LibraryExclusion rule)
    {
        var sources=await Task.Run(()=>catalog.SourcesAsync());
        var root=sources.FirstOrDefault(s=>s.Id==rule.SourceId)?.RootPath ?? rule.SourceId;
        var scope=rule.Kind switch { "type"=>$"All {rule.Value.ToLowerInvariant()} files across every source", "source"=>$"Entire source: {root}",_=>$"Folder and subfolders: {Path.Combine(root,rule.Value)}" };
        if(!await Confirm("Exclude from Luma?",scope+"\n\nHide matching media and skip it in future scans. Originals and saved organization stay intact. Affected paused scan checkpoints will restart. Restore the rule in Manage exclusions to show saved media again.","Exclude"))return;
        await ApplyExclusion(rule, true);
        NotifyUndo($"{ExclusionName(rule, root)} excluded.", () => ApplyExclusion(rule, false));
    }

    private async Task ApplyExclusion(LibraryExclusion rule, bool exclude)
    {
        await Task.Run(() => catalog.SetExclusionAsync(rule, exclude));
        InvalidateMapCache(resetBackfillCheck: true);
        await LoadAlbums();
        await Refresh();
        if (PageOpen) await RenderPage(false);
    }

    private static string ExclusionName(LibraryExclusion rule, string root) => rule.Kind switch
    {
        "type" => $"{rule.Value.ToLowerInvariant()} files",
        "source" => root,
        _ => Path.GetFileName(rule.Value.TrimEnd('/', '\\'))
    };
}
