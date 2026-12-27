using System.Runtime.InteropServices;
using Flick.App.Helpers;
using Flick.App.Models;

namespace Flick.App.Services;

/// <summary>
/// Lightweight native Win32 message window owning the system tray icon, context menu,
/// balloon notifications, and global save hotkeys (primary + up to 3 extra hotkeys).
/// Zero background threads or polling timers.
/// </summary>
public sealed class TrayAndHotkeyService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int PrimaryHotkeyId = 1;
    private const int ExtraHotkeyBaseId = 10;

    private const nuint MenuOpen = 1001;
    private const nuint MenuToggleRecord = 1002;
    private const nuint MenuSaveClip = 1003;
    private const nuint MenuOpenFolder = 1004;
    private const nuint MenuQuit = 1005;

    private readonly NativeMethods.WndProcDelegate _wndProc;
    private IntPtr _hwnd;
    private IntPtr _idleIcon;
    private IntPtr _recordingIcon;
    private bool _trayAdded;
    private bool _isRunning;
    private bool _canSave;
    private string _primaryHotkeyLabel = "Alt + S";
    private readonly Dictionary<int, int> _extraHotkeySeconds = [];
    private readonly List<string> _failedHotkeys = [];
    private readonly string _className;

    public IReadOnlyList<string> FailedHotkeys => _failedHotkeys;
    public bool PrimaryHotkeyRegistered { get; private set; }

    public event Action? OpenRequested;
    public event Action? ToggleRecordingRequested;
    public event Action<int?>? SaveRequested;
    public event Action? OpenFolderRequested;
    public event Action? QuitRequested;

    public TrayAndHotkeyService(bool showIcon = true)
    {
        _wndProc = WndProc;
        _className = $"FlickTrayWindow_{Guid.NewGuid():N}";
        CreateMessageWindow();
        if (!showIcon) return;
        LoadIcons();
        AddTrayIcon();
    }

    private void CreateMessageWindow()
    {
        var hInst = NativeMethods.GetModuleHandleW(null);
        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            lpszClassName = _className
        };
        NativeMethods.RegisterClassExW(ref wc);

        _hwnd = NativeMethods.CreateWindowExW(
            0, _className, "Flick Tray", 0,
            0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
    }

    private void LoadIcons()
    {
        var baseDir = AppContext.BaseDirectory;
        var idlePath = Path.Combine(baseDir, "Assets", "flick.ico");
        var recPath = Path.Combine(baseDir, "Assets", "flick-rec.ico");

        if (File.Exists(idlePath))
            _idleIcon = NativeMethods.LoadImageW(IntPtr.Zero, idlePath, NativeMethods.IMAGE_ICON, 16, 16, NativeMethods.LR_LOADFROMFILE);
        if (File.Exists(recPath))
            _recordingIcon = NativeMethods.LoadImageW(IntPtr.Zero, recPath, NativeMethods.IMAGE_ICON, 16, 16, NativeMethods.LR_LOADFROMFILE);
        if (_recordingIcon == IntPtr.Zero)
            _recordingIcon = _idleIcon;
    }

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon = _idleIcon,
            szTip = "Flick"
        };
        _trayAdded = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
    }

    public void UpdateState(bool isRunning, bool canSave, string label)
    {
        _isRunning = isRunning;
        _canSave = canSave;
        if (!_trayAdded || _hwnd == IntPtr.Zero)
            return;

        var tip = canSave ? $"Flick · {label} · {_primaryHotkeyLabel} to save" : $"Flick · {label}";
        if (tip.Length > 127)
            tip = tip[..127];

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            hIcon = canSave ? _recordingIcon : _idleIcon,
            szTip = tip
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    public void ShowBalloon(string title, string message, bool isError = false, bool silent = true)
    {
        if (!_trayAdded || _hwnd == IntPtr.Zero)
            return;

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_INFO,
            szInfoTitle = title.Length > 63 ? title[..63] : title,
            szInfo = message.Length > 255 ? message[..255] : message,
            dwInfoFlags = (isError ? NativeMethods.NIIF_ERROR : NativeMethods.NIIF_INFO) |
                          (silent ? NativeMethods.NIIF_NOSOUND : 0)
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    public void RegisterHotkeys(string primaryCombo, IEnumerable<ExtraHotkeyBinding> extras, bool disabled = false)
    {
        UnregisterAllHotkeys();
        _failedHotkeys.Clear();
        _extraHotkeySeconds.Clear();
        PrimaryHotkeyRegistered = false;
        _primaryHotkeyLabel = FormatHelper.FormatHotkeyDisplay(primaryCombo);

        if (disabled || _hwnd == IntPtr.Zero)
            return;

        if (TryParseHotkey(primaryCombo, out var pMods, out var pVk))
        {
            PrimaryHotkeyRegistered = NativeMethods.RegisterHotKey(
                _hwnd, PrimaryHotkeyId, pMods | NativeMethods.MOD_NOREPEAT, pVk);
            if (!PrimaryHotkeyRegistered)
                _failedHotkeys.Add(primaryCombo);
        }
        else if (!string.IsNullOrWhiteSpace(primaryCombo))
        {
            _failedHotkeys.Add(primaryCombo);
        }

        int i = 0;
        foreach (var extra in extras.Take(3))
        {
            if (string.IsNullOrWhiteSpace(extra.Combo))
                continue;
            if (extra.Combo.Equals(primaryCombo, StringComparison.OrdinalIgnoreCase))
                continue;
            int id = ExtraHotkeyBaseId + i;
            if (TryParseHotkey(extra.Combo, out var mods, out var vk) &&
                NativeMethods.RegisterHotKey(_hwnd, id, mods | NativeMethods.MOD_NOREPEAT, vk))
            {
                _extraHotkeySeconds[id] = Math.Clamp(extra.Seconds, 15, 300);
            }
            else
            {
                _failedHotkeys.Add(extra.Combo);
            }
            i++;
        }
    }

    private void UnregisterAllHotkeys()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        NativeMethods.UnregisterHotKey(_hwnd, PrimaryHotkeyId);
        for (int i = 0; i < 4; i++)
            NativeMethods.UnregisterHotKey(_hwnd, ExtraHotkeyBaseId + i);
    }

    private void ShowContextMenu()
    {
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;

        try
        {
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, MenuOpen, "Open Flick");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenuW(menu,
                NativeMethods.MF_STRING | (_canSave ? 0u : NativeMethods.MF_GRAYED),
                MenuSaveClip, $"Save clip ({_primaryHotkeyLabel})");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, MenuToggleRecord, _isRunning ? "Pause" : "Resume");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, MenuOpenFolder, "Open clips folder");
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_SEPARATOR, 0, null);
            NativeMethods.AppendMenuW(menu, NativeMethods.MF_STRING, MenuQuit, "Quit Flick");

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwnd);
            NativeMethods.TrackPopupMenuEx(menu, NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_BOTTOMALIGN,
                pt.X, pt.Y, _hwnd, IntPtr.Zero);
            NativeMethods.PostMessageW(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_TRAYICON:
                int subMsg = lParam.ToInt32() & 0xFFFF;
                if (subMsg == NativeMethods.WM_LBUTTONDBLCLK)
                    OpenRequested?.Invoke();
                else if (subMsg is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_CONTEXTMENU)
                    ShowContextMenu();
                return IntPtr.Zero;

            case NativeMethods.WM_COMMAND:
                nuint cmd = (nuint)(wParam.ToInt64() & 0xFFFF);
                switch (cmd)
                {
                    case MenuOpen: OpenRequested?.Invoke(); break;
                    case MenuToggleRecord: ToggleRecordingRequested?.Invoke(); break;
                    case MenuSaveClip: SaveRequested?.Invoke(null); break;
                    case MenuOpenFolder: OpenFolderRequested?.Invoke(); break;
                    case MenuQuit: QuitRequested?.Invoke(); break;
                }
                return IntPtr.Zero;

            case NativeMethods.WM_HOTKEY:
                int id = wParam.ToInt32();
                if (id == PrimaryHotkeyId)
                    SaveRequested?.Invoke(null);
                else if (_extraHotkeySeconds.TryGetValue(id, out var secs))
                    SaveRequested?.Invoke(secs);
                return IntPtr.Zero;
        }
        return NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public static bool TryParseHotkey(string? combo, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(combo))
            return false;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            var token = raw.ToUpperInvariant();
            switch (token)
            {
                case "ALT" or "MENU":
                    modifiers |= NativeMethods.MOD_ALT;
                    break;
                case "CTRL" or "CONTROL":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    break;
                case "SHIFT":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    break;
                case "WIN" or "SUPER" or "META":
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                default:
                    if (vk != 0) return false;
                    vk = ParseVirtualKey(token);
                    if (vk == 0) return false;
                    break;
            }
        }
        return vk != 0 && modifiers != 0;
    }

    private static uint ParseVirtualKey(string token)
    {
        if (token.Length == 1)
        {
            char c = token[0];
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
        }
        if (token.StartsWith('F') && int.TryParse(token[1..], out int fn) && fn is >= 1 and <= 24)
            return (uint)(0x70 + fn - 1);
        return token switch
        {
            "SPACE" => 0x20,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "PAUSE" => 0x13,
            _ => 0
        };
    }

    public void Dispose()
    {
        UnregisterAllHotkeys();
        if (_trayAdded && _hwnd != IntPtr.Zero)
        {
            var data = new NativeMethods.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
            _trayAdded = false;
        }
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_recordingIcon != IntPtr.Zero && _recordingIcon != _idleIcon)
        {
            NativeMethods.DestroyIcon(_recordingIcon);
            _recordingIcon = IntPtr.Zero;
        }
        if (_idleIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_idleIcon);
            _idleIcon = IntPtr.Zero;
        }
    }
}
