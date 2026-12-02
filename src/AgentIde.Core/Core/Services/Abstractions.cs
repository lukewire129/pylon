namespace AgentIde.Core.Core.Services;

public interface IFolderPickerService
{
    string? PickFolder(string title);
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
