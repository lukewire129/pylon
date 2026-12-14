namespace Pylon.Core.Workers;

public interface ILocalApiInfo
{
    string BaseUrl { get; }
    string SessionToken { get; }
    bool IsRunning { get; }
    event EventHandler? Ready;
}
