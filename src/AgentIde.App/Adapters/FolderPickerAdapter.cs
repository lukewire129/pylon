using AgentIde.Core.Core.Services;
using Microsoft.Win32;

namespace AgentIde.App.Adapters;

public sealed class FolderPickerAdapter : IFolderPickerService
{
    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };

        return dialog.ShowDialog() == true
            ? dialog.FolderName
            : null;
    }
}
