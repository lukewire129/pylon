using System.Windows;
using System.Windows.Controls;
using AgentIde.App.Adapters;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Workspace;

namespace AgentIde.App.Views.Workspace;

public partial class CodeViewerTabView : UserControl
{
    public CodeViewerTabView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += (_, _) => SyncEditor();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        SyncEditor();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Dispatcher.Invoke(ApplyTheme);
    }

    private void SyncEditor()
    {
        if (DataContext is not CodeViewerTabViewModel vm)
        {
            return;
        }

        if (!string.Equals(CodeEditor.Text, vm.Content, StringComparison.Ordinal))
        {
            CodeEditor.Text = vm.Content;
        }

        ApplyTheme();
    }

    private void ApplyTheme()
    {
        if (DataContext is not CodeViewerTabViewModel vm)
        {
            return;
        }

        var mode = App.ThemeService?.CurrentTheme ?? AppThemeMode.Dark;
        WpfThemeAdapter.ApplyAvalonEditorTheme(CodeEditor, vm.Extension, mode);
    }
}
