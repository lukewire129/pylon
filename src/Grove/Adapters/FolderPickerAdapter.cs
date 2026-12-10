using Grove.Core.Core.Services;
using Microsoft.Win32;

namespace Grove.Adapters;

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
