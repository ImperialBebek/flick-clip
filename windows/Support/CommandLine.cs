using Flick.App.Models;

namespace Flick.App;

internal sealed class CommandLine
{
    public const string Help = """
        Flick for Windows
          Flick [run] [--background | --headless] [--test-source]
          Flick library | save [--last SECONDS] | pause | resume | status | reselect | quit
          Flick update [--check] [--notify]
          Flick FILE.mp4
        Recording overrides for this session
          -d, --duration 15..600         -f, --fps 15..144
          -b, --bitrate KBPS             -e, --encoder auto|amf|nvenc|qsv
          -a, --audio system|auto|none   -m, --mic auto|none
          --mic-device ENDPOINT_ID       --monitor auto|INDEX (zero-based)
          --game-window                  capture only the detected game window
          --codec auto|h264|av1          --resolution native|720|1080|1440
          -o, --output DIRECTORY         -k, --hotkey COMBO
          --no-hotkey                    --reselect
        """;

    public string Action { get; private set; } = "launch";
    public int? LastSeconds { get; private set; }
    public bool Headless { get; private set; }
    public bool CheckOnly { get; private set; }
    public bool Notify { get; private set; }
    public StartupOptions Startup { get; private set; } = new();
    private readonly List<Action<AppSettings>> overrides = [];

    public void Apply(AppSettings settings)
    {
        foreach (var change in overrides) change(settings);
    }

    public static CommandLine Parse(string[] args)
    {
        var cmd = new CommandLine();
        bool background = false, test = false, noKeys = false, reselect = false;
        string? clip = null, key = null;
        int index = 0;
        string Next(string option) => index < args.Length && !string.IsNullOrWhiteSpace(args[index])
            ? args[index++] : throw new ArgumentException($"Missing value for {option}.");
        int Number(string option, int min, int max) =>
            int.TryParse(Next(option), out int n) && n >= min && n <= max ? n :
            throw new ArgumentException($"{option} requires a number from {min} to {max}.");
        string Choice(string option, params string[] values)
        {
            string value = Next(option).ToLowerInvariant();
            return values.Contains(value) ? value :
                throw new ArgumentException($"{option} expects {string.Join(", ", values)}.");
        }

        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            var verb = args[index++];
            switch (verb.ToLowerInvariant())
            {
                case "run": case "library": break;
                case "save":
                    cmd.Action = "save";
                    if (index < args.Length && args[index] == "--last")
                    {
                        index++;
                        cmd.LastSeconds = Number("--last", 1, 600);
                    }
                    break;
                case "status": case "pause": case "resume": case "quit": case "reselect":
                    cmd.Action = verb.ToLowerInvariant();
                    break;
                case "update":
                    cmd.Action = "update";
                    while (index < args.Length)
                    {
                        switch (args[index++])
                        {
                            case "--check": cmd.CheckOnly = true; break;
                            case "--notify": cmd.Notify = true; break;
                            default: throw new ArgumentException("Use update [--check] [--notify].");
                        }
                    }
                    break;
                default:
                    if (!verb.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(verb))
                        throw new ArgumentException($"Unknown command or missing clip: {verb}");
                    clip = Path.GetFullPath(verb);
                    break;
            }
        }
        if (cmd.Action != "launch" && index < args.Length)
            throw new ArgumentException($"Unexpected argument: {args[index]}");

        while (index < args.Length)
        {
            var option = args[index++];
            switch (option)
            {
                case "-h": case "--help": cmd.Action = "help"; break;
                case "-V": case "--version": cmd.Action = "version"; break;
                case "--background": background = true; break;
                case "--headless": case "--no-notify": cmd.Headless = background = true; break;
                case "--test-source": test = true; break;
                case "--no-hotkey": noKeys = true; break;
                case "--reselect": reselect = true; break;
                case "-k": case "--hotkey": key = Next(option); break;
                case "-d": case "--duration":
                    var seconds = Number(option, 15, 600);
                    cmd.overrides.Add(s => s.Seconds = seconds);
                    break;
                case "-f": case "--fps":
                    var fps = Number(option, 15, 144);
                    cmd.overrides.Add(s => s.Fps = fps);
                    break;
                case "-b": case "--bitrate":
                    var kbps = Number(option, 2000, 80000);
                    cmd.overrides.Add(s => s.BitrateMbps = (kbps + 500) / 1000);
                    break;
                case "-e": case "--encoder":
                    var encoder = Choice(option, "auto", "amf", "nvenc", "qsv", "h264_amf", "h264_nvenc", "h264_qsv");
                    cmd.overrides.Add(s => s.Encoder = encoder is "auto" || encoder.StartsWith("h264_") ? encoder : "h264_" + encoder);
                    break;
                case "--codec":
                    var codec = Choice(option, "auto", "h264", "av1");
                    cmd.overrides.Add(s => s.Codec = codec);
                    break;
                case "--resolution":
                    var resolution = Choice(option, "native", "720", "1080", "1440");
                    cmd.overrides.Add(s => s.MaxHeight = resolution == "native" ? 0 : int.Parse(resolution));
                    break;
                case "--game-window": cmd.overrides.Add(s => s.GameWindow = true); break;
                case "--monitor":
                    int monitor = -1;
                    if (index < args.Length && args[index] == "auto") index++;
                    else monitor = Number(option, 0, 63);
                    cmd.overrides.Add(s => { s.MonitorIndex = monitor; s.GameWindow = false; });
                    break;
                case "-a": case "--audio":
                    var audio = Choice(option, "none", "auto", "system", "wasapi");
                    cmd.overrides.Add(s => { s.SystemAudio = audio != "none"; s.PerAppAudio = audio == "auto"; });
                    break;
                case "-m": case "--mic":
                    var mic = Choice(option, "none", "auto", "wasapi");
                    cmd.overrides.Add(s => s.Microphone = mic != "none");
                    break;
                case "--mic-device":
                    var device = Next(option);
                    cmd.overrides.Add(s => s.MicDevice = device);
                    break;
                case "-o": case "--output":
                    var path = Path.GetFullPath(Next(option));
                    cmd.overrides.Add(s => s.OutputFolder = path);
                    break;
                default: throw new ArgumentException($"Unknown option: {option}");
            }
        }
        cmd.Startup = new StartupOptions
        {
            StartInBackground = background, OpenLibrary = !background,
            TestSource = test, ReselectMonitor = reselect, OpenClipPath = clip,
            ApplyOverrides = cmd.Apply, Headless = cmd.Headless, NoHotkey = noKeys, HotkeyOverride = key
        };
        return cmd;
    }
}
