namespace Pylon.Core.Services;

public interface IFolderPickerService
{
    string? PickFolder(string title);
}

public interface IShellLauncherService
{
    bool OpenFolder(string path);
    bool RevealInExplorer(string path);
    bool OpenFileWithDefaultApp(string path);
}

public sealed class NoopShellLauncherService : IShellLauncherService
{
    public bool OpenFolder(string path)
    {
        return false;
    }

    public bool RevealInExplorer(string path)
    {
        return false;
    }

    public bool OpenFileWithDefaultApp(string path)
    {
        return false;
    }
}

public interface IUiDispatcher
{
    void Invoke(Action action);
}

public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public void Invoke(Action action)
    {
        action();
    }
}
