using System.Runtime.InteropServices;

namespace Grove.Cli;

/// <summary>
/// Ctrl+B prefix keys are letters (v, x, l, q). With a Korean IME in Hangul mode the first jamo stays in
/// composition inside the host terminal and is not delivered until the next key, so a prefix key needed
/// two presses. While the prefix is active we flip the foreground window's IME to alphanumeric and restore
/// the previous mode afterwards. Best effort: hosts that ignore WM_IME_CONTROL keep the old behaviour.
/// </summary>
internal static class ImeModeSwitcher
{
    private const uint WM_IME_CONTROL = 0x0283;
    private const nint IMC_GETCONVERSIONMODE = 0x0001;
    private const nint IMC_SETCONVERSIONMODE = 0x0002;
    private const int IME_CMODE_NATIVE = 0x0001; // Hangul (native) input
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint TimeoutMs = 200;

    public readonly record struct Saved(nint ImeWindow, int Mode);

    /// <summary>Switches to alphanumeric if the IME is in native mode. Returns what to restore, or null.</summary>
    public static Saved? ForceAlphanumeric()
    {
        try
        {
            var ime = ImmGetDefaultIMEWnd(GetForegroundWindow());
            if (ime == 0 || !Send(ime, IMC_GETCONVERSIONMODE, 0, out var mode))
            {
                return null;
            }

            var current = (int)mode;
            if ((current & IME_CMODE_NATIVE) == 0)
            {
                return null; // already English
            }

            return Send(ime, IMC_SETCONVERSIONMODE, current & ~IME_CMODE_NATIVE, out _)
                ? new Saved(ime, current)
                : null;
        }
        catch
        {
            return null; // imm32 unavailable etc.
        }
    }

    public static void Restore(Saved? saved)
    {
        if (saved is not { } s)
        {
            return;
        }

        try
        {
            Send(s.ImeWindow, IMC_SETCONVERSIONMODE, s.Mode, out _);
        }
        catch
        {
            // best effort
        }
    }

    private static bool Send(nint ime, nint command, nint value, out nint result) =>
        SendMessageTimeout(ime, WM_IME_CONTROL, command, value, SMTO_ABORTIFHUNG, TimeoutMs, out result) != 0;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("imm32.dll")]
    private static extern nint ImmGetDefaultIMEWnd(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeout(nint hWnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}
