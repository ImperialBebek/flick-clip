using System.Runtime.InteropServices;
using Flick.App.Services;

namespace Flick.App;

public static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string message, string title, uint type);

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var cli = CommandLine.Parse(args);
            if (cli.Action == "launch") return App.Run(cli.Startup);
            string result;
            switch (cli.Action)
            {
                case "help": result = CommandLine.Help; break;
                case "version": result = $"Flick {Updates.Current}"; break;
                case "update":
                    var release = Updates.CheckAsync().GetAwaiter().GetResult();
                    if (release is null) result = "No newer Windows release found.";
                    else if (cli.CheckOnly) result = $"Flick {release.Version} is available.";
                    else
                    {
                        var installed = Updates.InstallAsync(release).GetAwaiter().GetResult();
                        Updates.SwitchInstallation(installed);
                        result = $"Installed Flick {release.Version}. Quit the current version before opening {installed}.";
                    }
                    if (cli.Notify) MessageBoxW(0, result, "Flick", 64);
                    break;
                default:
                    var command = cli.LastSeconds is int seconds ? $"save:{seconds}" : cli.Action;
                    if (!SingleInstanceService.TrySendCommand(command, out result))
                        result = "ERROR: Could not reach Flick. Start the app first.";
                    break;
            }
            return Report(result, result.StartsWith("ERROR:", StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            return Report(ex.Message, true);
        }
    }

    private static int Report(string message, bool error)
    {
        if (!Console.IsOutputRedirected || Console.OpenStandardOutput() == Stream.Null)
            AttachConsole(uint.MaxValue);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
        output.WriteLine(message);
        return error ? 1 : 0;
    }
}
