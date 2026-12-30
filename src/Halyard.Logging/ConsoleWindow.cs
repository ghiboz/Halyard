using System.Runtime.InteropServices;
using System.Text;

namespace Halyard.Logging;

/// <summary>
/// A console for apps that have none (OutputType WinExe): the one of the terminal that started the app,
/// otherwise a new window. Closing that window closes the app: this is how Windows works.
/// </summary>
public static class ConsoleWindow
{
    private const uint ParentProcess = 0xFFFFFFFF;

    /// <summary>Does nothing if there is already a console, or outside Windows.</summary>
    public static void Open()
    {
        if (!OperatingSystem.IsWindows() || GetConsoleWindow() != 0) return;
        if (!AttachConsole(ParentProcess) && !AllocConsole()) return;

        // .NET may have already decided that there is no console: give it the new one.
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try { Console.OutputEncoding = encoding; }
        catch (IOException) { /* output redirected */ }
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), encoding) { AutoFlush = true });
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllocConsole();
}
