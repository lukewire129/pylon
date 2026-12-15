using System.Text;
using System.Text.Json;

namespace Pylon.Core.Plugins.Cards;

/// <summary>
/// Where the user last put each plugin's card: its own window (the default) or the fixed panel on the right.
/// Also which cards are in the panel now, so they come back after a restart. Windows do not come back.
/// Kept in its own small file next to state.json; losing it only means cards open in windows again.
/// </summary>
public sealed class PluginCardPlacementStore
{
    public const string FileName = "plugin-cards.json";

    private sealed record Saved(List<string>? Panel, List<string>? Open);

    private readonly string _path;
    private readonly List<string> _panel;
    private readonly List<string> _open;

    public PluginCardPlacementStore(string path)
    {
        _path = path;
        var saved = Read(path);
        _panel = Clean(saved?.Panel);
        _open = Clean(saved?.Open);
        foreach (var id in _open.Where(id => !_panel.Contains(id, StringComparer.Ordinal)))
        {
            _panel.Add(id);
        }
    }

    /// <summary>The file next to the given state file.</summary>
    public static PluginCardPlacementStore ForStateFile(string stateFilePath)
        => new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateFilePath)) ?? ".", FileName));

    /// <summary>Cards that were in the panel, in the order they were added.</summary>
    public IReadOnlyList<string> OpenInPanel => _open.ToArray();

    public bool PrefersPanel(string pluginId) => _panel.Contains(pluginId, StringComparer.Ordinal);

    public void PutInPanel(string pluginId)
    {
        var changed = AddOnce(_panel, pluginId);
        changed |= AddOnce(_open, pluginId);
        if (changed)
        {
            Save();
        }
    }

    public void PutInWindow(string pluginId)
    {
        var changed = _panel.Remove(pluginId);
        changed |= _open.Remove(pluginId);
        if (changed)
        {
            Save();
        }
    }

    /// <summary>Closed in the panel: opening it again still uses the panel.</summary>
    public void CloseInPanel(string pluginId)
    {
        if (_open.Remove(pluginId))
        {
            Save();
        }
    }

    private static bool AddOnce(List<string> list, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || list.Contains(id, StringComparer.Ordinal))
        {
            return false;
        }

        list.Add(id);
        return true;
    }

    private static List<string> Clean(List<string>? ids)
        => (ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

    private static Saved? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch
        {
            return null;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Saved(_panel, _open)), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // Best effort: the places still hold until the app closes.
        }
    }
}
