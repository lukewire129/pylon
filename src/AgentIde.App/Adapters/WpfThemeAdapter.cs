using System.Windows;
using System.Windows.Media;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using DrawingColor = System.Drawing.Color;

namespace AgentIde.App.Adapters;

public sealed class WpfThemeAdapter
{
    private const string DarkThemeUri = "Themes/DarkTheme.xaml";
    private const string LightThemeUri = "Themes/LightTheme.xaml";

    public static readonly DrawingColor DarkCanvasDrawingColor = DrawingColor.FromArgb(255, 17, 20, 26);
    public static readonly DrawingColor LightCanvasDrawingColor = DrawingColor.FromArgb(255, 248, 250, 252);

    private readonly IThemeService _themeService;

    public WpfThemeAdapter(IThemeService themeService)
    {
        _themeService = themeService;
        _themeService.ThemeChanged += OnThemeChanged;
    }

    public AppThemeMode CurrentTheme => _themeService.CurrentTheme;

    public DrawingColor CurrentCanvasDrawingColor =>
        CurrentTheme == AppThemeMode.Light ? LightCanvasDrawingColor : DarkCanvasDrawingColor;

    public void ApplyCurrentTheme()
    {
        ApplyTheme(_themeService.CurrentTheme);
    }

    public void ApplyTheme(AppThemeMode mode)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        var targetUri = new Uri(mode == AppThemeMode.Light ? LightThemeUri : DarkThemeUri, UriKind.Relative);
        var dictionaries = app.Resources.MergedDictionaries;

        var existingIndex = -1;
        for (var i = 0; i < dictionaries.Count; i++)
        {
            var src = dictionaries[i].Source?.OriginalString;
            if (src is not null &&
                (src.EndsWith(DarkThemeUri, StringComparison.OrdinalIgnoreCase) ||
                 src.EndsWith(LightThemeUri, StringComparison.OrdinalIgnoreCase)))
            {
                existingIndex = i;
                break;
            }
        }

        var nextDict = new ResourceDictionary { Source = targetUri };
        if (existingIndex >= 0)
        {
            dictionaries[existingIndex] = nextDict;
        }
        else
        {
            dictionaries.Add(nextDict);
        }

        var wpfUiTheme = mode == AppThemeMode.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
        ApplicationThemeManager.Apply(wpfUiTheme, WindowBackdropType.None);
    }

    public static void ApplyAvalonEditorTheme(TextEditor editor, string extension, AppThemeMode mode)
    {
        var isLight = mode == AppThemeMode.Light;
        editor.TextArea.SelectionBrush = new SolidColorBrush(
            isLight ? Color.FromArgb(64, 2, 132, 199) : Color.FromArgb(72, 56, 189, 248));
        editor.TextArea.SelectionForeground = null;
        editor.TextArea.SelectionCornerRadius = 2;

        var definition = HighlightingManager.Instance.GetDefinitionByExtension(extension);
        if (definition is null)
        {
            editor.SyntaxHighlighting = null;
            return;
        }

        ApplySyntaxPalette(definition, isLight);
        editor.SyntaxHighlighting = null;
        editor.SyntaxHighlighting = definition;
        editor.TextArea.TextView.Redraw();
    }

    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        Application.Current?.Dispatcher.Invoke(() => ApplyTheme(mode));
    }

    private static void ApplySyntaxPalette(IHighlightingDefinition definition, bool isLight)
    {
        var commentColor = isLight ? Color.FromRgb(21, 128, 61) : Color.FromRgb(106, 153, 85);
        var stringColor = isLight ? Color.FromRgb(180, 83, 9) : Color.FromRgb(206, 145, 120);
        var keywordColor = isLight ? Color.FromRgb(2, 102, 180) : Color.FromRgb(86, 156, 214);
        var numberColor = isLight ? Color.FromRgb(15, 118, 110) : Color.FromRgb(181, 206, 168);
        var symbolColor = isLight ? Color.FromRgb(126, 34, 206) : Color.FromRgb(220, 220, 170);
        var defaultColor = isLight ? Color.FromRgb(15, 23, 42) : Color.FromRgb(220, 227, 236);

        foreach (var color in definition.NamedHighlightingColors)
        {
            var name = color.Name ?? string.Empty;
            if (name.Contains("Comment", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(commentColor);
            }
            else if (name.Contains("String", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Char", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(stringColor);
            }
            else if (name.Contains("Keyword", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Visibility", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Modifiers", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("ValueType", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("ReferenceType", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Heading", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(keywordColor);
            }
            else if (name.Contains("Number", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Digit", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(numberColor);
            }
            else if (name.Contains("Method", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Attribute", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("XmlTag", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("Link", StringComparison.OrdinalIgnoreCase))
            {
                color.Foreground = new SimpleHighlightingBrush(symbolColor);
            }
            else
            {
                color.Foreground = new SimpleHighlightingBrush(defaultColor);
            }
        }
    }
}
