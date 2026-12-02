using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentIde.Core.ViewModels.Features.Workspace;
using ICSharpCode.AvalonEdit.Highlighting;

namespace AgentIde.App.Views.Workspace;

public partial class CodeViewerTabView : UserControl
{
    public CodeViewerTabView()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncEditor();
        DataContextChanged += (_, _) => SyncEditor();
    }

    private void SyncEditor()
    {
        if (DataContext is not CodeViewerTabViewModel vm)
        {
            return;
        }

        CodeEditor.Text = vm.Content;
        var baseDefinition = HighlightingManager.Instance.GetDefinitionByExtension(vm.Extension);
        if (baseDefinition is not null)
        {
            ApplyDarkPalette(baseDefinition);
            CodeEditor.SyntaxHighlighting = baseDefinition;
        }
        else
        {
            CodeEditor.SyntaxHighlighting = null;
        }
    }

    private static void ApplyDarkPalette(IHighlightingDefinition definition)
    {
        foreach (var color in definition.NamedHighlightingColors)
        {
            var name = color.Name ?? string.Empty;
            if (name.Contains("Comment", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(106, 153, 85));
            }
            else if (name.Contains("String", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Char", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(206, 145, 120));
            }
            else if (name.Contains("Keyword", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Visibility", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Modifiers", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("ValueType", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("ReferenceType", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(86, 156, 214));
            }
            else if (name.Contains("Number", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Digit", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(181, 206, 168));
            }
            else if (name.Contains("Method", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Attribute", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("XmlTag", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(220, 220, 170));
            }
            else
            {
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(220, 227, 236));
            }
        }
    }
}
