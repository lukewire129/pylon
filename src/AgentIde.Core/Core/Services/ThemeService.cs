using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IThemeService
{
    AppThemeMode CurrentTheme { get; }
    bool IsDarkTheme { get; }
    event EventHandler<AppThemeMode>? ThemeChanged;

    void SetTheme(AppThemeMode mode);
    void ToggleTheme();
}

public sealed class ThemeService : IThemeService
{
    private AppThemeMode _currentTheme = AppThemeMode.Dark;

    public AppThemeMode CurrentTheme => _currentTheme;
    public bool IsDarkTheme => _currentTheme == AppThemeMode.Dark;

    public event EventHandler<AppThemeMode>? ThemeChanged;

    public void SetTheme(AppThemeMode mode)
    {
        if (_currentTheme == mode)
        {
            return;
        }

        _currentTheme = mode;
        ThemeChanged?.Invoke(this, mode);
    }

    public void ToggleTheme()
    {
        SetTheme(_currentTheme == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark);
    }
}
