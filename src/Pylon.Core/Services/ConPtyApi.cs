using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pylon.Core.Services;

/// <summary>
/// The pseudo-console implementation a session runs on: the bundled one (conpty.dll + OpenConsole.exe from the
/// Microsoft.Windows.Console.ConPTY package, the same engine Windows Terminal ships) or the one built into Windows.
/// The bundled one gives every Windows version, Windows 10 included, the current ConPTY: its rendering and resize
/// fixes and its pass-through of extended key input (win32-input-mode, kitty keyboard).
/// A handle must be resized and closed by the API that created it, so a session keeps the instance it started on.
/// </summary>
public sealed class ConPtyApi
{
    /// <summary>Set to "inbox" to force the ConPTY built into Windows (to compare, or if the bundled one misbehaves).</summary>
    public const string OverrideEnvironmentVariable = "PYLON_CONPTY";

    private const string BundledLibraryName = "pylon-bundled-conpty";

    private static readonly Lazy<ConPtyApi?> BundledInstance = new(TryLoadBundled);
    private static IntPtr _bundledHandle;

    public static ConPtyApi Inbox { get; } = new(isBundled: false, "Windows 내장 ConPTY");

    /// <summary>The bundled ConPTY, or null when it is missing, disabled or cannot run in this process.</summary>
    public static ConPtyApi? Bundled => BundledInstance.Value;

    /// <summary>What new sessions start on.</summary>
    public static ConPtyApi Preferred => Bundled ?? Inbox;

    /// <summary>
    /// The Windows build whose ConPTY the bundled OpenConsole matches or exceeds: win32-input-mode, reflow on resize.
    /// Code that gates on "Windows 11 ConPTY" should test <see cref="EffectiveBuild"/> instead of the OS build.
    /// </summary>
    public const int BundledEquivalentBuild = 26100;

    /// <summary>
    /// The ConPTY build new sessions in this install run on, without loading it: the OS build, or at least
    /// <see cref="BundledEquivalentBuild"/> when the bundled OpenConsole is present and not disabled.
    /// </summary>
    public static int EffectiveBuild
    {
        get
        {
            var osBuild = Environment.OSVersion.Version.Build;
            var bundled = OperatingSystem.IsWindows() &&
                          !string.Equals(Environment.GetEnvironmentVariable(OverrideEnvironmentVariable), "inbox", StringComparison.OrdinalIgnoreCase) &&
                          FindBundledFiles(AppContext.BaseDirectory) is not null;
            return bundled ? Math.Max(osBuild, BundledEquivalentBuild) : osBuild;
        }
    }

    public bool IsBundled { get; }
    public string Description { get; }

    private ConPtyApi(bool isBundled, string description)
    {
        IsBundled = isBundled;
        Description = description;
    }

    public int Create(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr handle) =>
        IsBundled
            ? BundledNative.ConptyCreatePseudoConsole(size, input, output, flags, out handle)
            : InboxNative.CreatePseudoConsole(size, input, output, flags, out handle);

    public int Resize(IntPtr handle, Coord size) =>
        IsBundled
            ? BundledNative.ConptyResizePseudoConsole(handle, size)
            : InboxNative.ResizePseudoConsole(handle, size);

    public void Close(IntPtr handle)
    {
        if (IsBundled)
        {
            BundledNative.ConptyClosePseudoConsole(handle);
        }
        else
        {
            InboxNative.ClosePseudoConsole(handle);
        }
    }

    /// <summary>
    /// Where the bundled files sit for this process, or null when this process cannot use them.
    /// conpty.dll is x64 only (the app ships for win-x64); it starts the OpenConsole.exe built for the machine,
    /// which it looks for in a folder named after that architecture next to itself (x64 on ARM64 runs arm64\).
    /// </summary>
    public static (string Library, string Host)? FindBundledFiles(string baseDirectory)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return null;
        }

        var hostFolder = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (hostFolder is null)
        {
            return null;
        }

        var library = Path.Combine(baseDirectory, "conpty.dll");
        var host = Path.Combine(baseDirectory, hostFolder, "OpenConsole.exe");
        return File.Exists(library) && File.Exists(host) ? (library, host) : null;
    }

    private static ConPtyApi? TryLoadBundled()
    {
        if (!OperatingSystem.IsWindows() ||
            string.Equals(Environment.GetEnvironmentVariable(OverrideEnvironmentVariable), "inbox", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (FindBundledFiles(AppContext.BaseDirectory) is not { } files ||
            !NativeLibrary.TryLoad(files.Library, out var handle))
        {
            return null;
        }

        if (!NativeLibrary.TryGetExport(handle, "ConptyCreatePseudoConsole", out _) ||
            !NativeLibrary.TryGetExport(handle, "ConptyResizePseudoConsole", out _) ||
            !NativeLibrary.TryGetExport(handle, "ConptyClosePseudoConsole", out _))
        {
            NativeLibrary.Free(handle);
            return null;
        }

        _bundledHandle = handle;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(ConPtyApi).Assembly, ResolveBundled);
        }
        catch (InvalidOperationException)
        {
            // Another resolver owns this assembly; the bundled ConPTY cannot be bound, so stay on the inbox one.
            return null;
        }

        return new ConPtyApi(isBundled: true, $"번들 ConPTY (OpenConsole, {files.Host})");
    }

    private static IntPtr ResolveBundled(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == BundledLibraryName ? _bundledHandle : IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    private static class InboxNative
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int CreatePseudoConsole(Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern void ClosePseudoConsole(IntPtr hPC);
    }

    private static class BundledNative
    {
        [DllImport(BundledLibraryName)]
        public static extern int ConptyCreatePseudoConsole(Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport(BundledLibraryName)]
        public static extern int ConptyResizePseudoConsole(IntPtr hPC, Coord size);

        [DllImport(BundledLibraryName)]
        public static extern void ConptyClosePseudoConsole(IntPtr hPC);
    }
}
