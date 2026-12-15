namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// Runs usage publishes one at a time, off the caller's thread. Several requests can arrive within
/// a second (app start, then one quota answer per agent), and each publish reads every transcript
/// of the week. Run side by side they repeat that read, and whichever ends last wins the file,
/// so older quota numbers could replace newer ones. Here a request that arrives while one runs
/// waits, a newer request replaces the waiting one, and the newest request always runs last.
/// </summary>
public sealed class UsageLedgerPublishGate
{
    private readonly object _sync = new();
    private Action? _waiting;
    private Task _drain = Task.CompletedTask;
    private bool _running;

    /// <summary>The returned task ends when nothing is running or waiting any more.</summary>
    public Task Request(Action publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        lock (_sync)
        {
            if (_running)
            {
                _waiting = publish;
                return _drain;
            }

            _running = true;
            _drain = Task.Run(() => Drain(publish));
            return _drain;
        }
    }

    private void Drain(Action publish)
    {
        var current = publish;
        while (true)
        {
            try
            {
                current();
            }
            catch (Exception)
            {
                // The card keeps the previous summary. A failed pass must not block the next one.
            }

            lock (_sync)
            {
                if (_waiting is null)
                {
                    _running = false;
                    return;
                }

                current = _waiting;
                _waiting = null;
            }
        }
    }
}
