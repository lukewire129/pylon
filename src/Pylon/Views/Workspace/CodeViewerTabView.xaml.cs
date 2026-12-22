using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

public partial class CodeViewerTabView : UserControl
{
    private CodeViewerTabViewModel? _boundVm;
    private bool _isSyncingText;
    private bool _hasInitialTextSync;

    public CodeViewerTabView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
        CodeEditor.TextChanged += OnEditorTextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as CodeViewerTabViewModel);
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
            App.ThemeService.ThemeChanged += OnThemeChanged;
        }

        SyncEditor();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
        if (App.ThemeService is not null)
        {
            App.ThemeService.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachViewModel(e.NewValue as CodeViewerTabViewModel);
        SyncEditor();
    }

    private void AttachViewModel(CodeViewerTabViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }

        DetachViewModel();
        _boundVm = vm;
        _hasInitialTextSync = false;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CodeViewerTabViewModel.Content))
        {
            Dispatcher.Invoke(() => SyncEditorTextOnly(preserveViewport: _hasInitialTextSync));
        }
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_isSyncingText || _boundVm is null || _boundVm.IsReadOnly)
        {
            return;
        }

        if (!string.Equals(_boundVm.Content, CodeEditor.Text, StringComparison.Ordinal))
        {
            _boundVm.Content = CodeEditor.Text;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (_boundVm is { CanSave: true })
            {
                _boundVm.SaveCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Dispatcher.Invoke(ApplyTheme);
    }

    private void SyncEditor()
    {
        SyncEditorTextOnly(preserveViewport: _hasInitialTextSync);
        ApplyTheme();
    }

    private void SyncEditorTextOnly(bool preserveViewport = false)
    {
        if (_boundVm is null)
        {
            return;
        }

        _isSyncingText = true;
        try
        {
            AvalonEditTextSync.SetText(CodeEditor, _boundVm.Content, preserveViewport);
            _hasInitialTextSync = true;
        }
        finally
        {
            _isSyncingText = false;
        }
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
