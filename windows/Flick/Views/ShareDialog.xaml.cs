using Flick.App.Helpers;
using Flick.App.Models;
using Flick.App.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI;

namespace Flick.App.Views;

/// <summary>Compresses the selected range for one platform and offers the file to drag, copy or find.</summary>
public sealed partial class ShareDialog : ContentDialog
{
    // Outlines on a 24x24 grid, the same marks as the Linux build. Filled ones use even-odd holes.
    private static readonly Dictionary<string, (Color Accent, bool DarkText, string Data, bool Filled)> Looks = new()
    {
        ["discord"] = (ColorHelper.FromArgb(255, 0x58, 0x65, 0xF2), false, "F0 M19.3,6.3 C17.9,5.6 16.4,5.2 14.9,4.9 L14.3,6.1 C12.8,5.9 11.2,5.9 9.7,6.1 L9.1,4.9 C7.6,5.2 6.1,5.6 4.7,6.3 C2.1,10.2 1.4,14 1.8,17.7 C3.6,19 5.4,19.8 7.1,20.3 L8.2,18.5 C7.5,18.2 6.9,17.9 6.3,17.5 L6.7,17.2 C10.1,18.8 13.9,18.8 17.3,17.2 L17.7,17.5 C17.1,17.9 16.5,18.2 15.8,18.5 L16.9,20.3 C18.6,19.8 20.4,19 22.2,17.7 C22.7,13.4 21.6,9.6 19.3,6.3 Z M6.6,13.1 A1.9,2.2 0 1 1 10.4,13.1 A1.9,2.2 0 1 1 6.6,13.1 Z M13.6,13.1 A1.9,2.2 0 1 1 17.4,13.1 A1.9,2.2 0 1 1 13.6,13.1 Z", true),
        ["whatsapp"] = (ColorHelper.FromArgb(255, 0x25, 0xD3, 0x66), true, "M12,3 A8.8,8.8 0 0 1 19.6,16.4 L20.5,21 L15.8,19.7 A8.8,8.8 0 1 1 12,3 Z M9.1,8.6 C8,9 8.6,11.6 10.4,13.4 C12.2,15.2 14.6,15.8 15.2,14.6", false),
        ["telegram"] = (ColorHelper.FromArgb(255, 0x26, 0xA5, 0xE4), false, "M20.6,4.4 L3.3,11.2 C2.1,11.7 2.1,12.4 3.1,12.7 L7.6,14.1 L18,7.5 C18.5,7.2 18.9,7.4 18.6,7.7 L10.2,15.3 L9.9,19.7 C10.3,19.7 10.5,19.5 10.8,19.2 L13,17.1 L17.5,20.4 C18.3,20.9 18.9,20.6 19.1,19.6 L21.9,6 C22.2,4.8 21.5,4.2 20.6,4.4 Z", true),
        ["x"] = (ColorHelper.FromArgb(255, 0x20, 0x21, 0x24), false, "M4.5,4 L8.5,4 L19.5,20 L15.5,20 Z M19.2,4 L4.8,20", false),
        ["reddit"] = (ColorHelper.FromArgb(255, 0xFF, 0x45, 0x00), false, "M4.5,13.8 C4.5,10.5 7.9,8.5 12,8.5 C16.1,8.5 19.5,10.5 19.5,13.8 C19.5,17 16.1,19.4 12,19.4 C7.9,19.4 4.5,17 4.5,13.8 Z M12,8.5 L13.3,4.3 L16.8,5 M9.4,16.2 C10.5,17.1 13.5,17.1 14.6,16.2 M9,12.8 L9,13.2 M15,12.8 L15,13.2", false),
        ["youtube"] = (ColorHelper.FromArgb(255, 0xFF, 0x00, 0x00), false, "F0 M5.5,4.5 L18.5,4.5 A4,4 0 0 1 22.5,8.5 L22.5,15.5 A4,4 0 0 1 18.5,19.5 L5.5,19.5 A4,4 0 0 1 1.5,15.5 L1.5,8.5 A4,4 0 0 1 5.5,4.5 Z M9.8,8.2 L16,12 L9.8,15.8 Z", true),
        ["gif"] = (ColorHelper.FromArgb(255, 0xA8, 0x55, 0xF7), false, "", false),
        ["custom"] = (ColorHelper.FromArgb(255, 0xF2, 0xB3, 0x3D), true, "M4,7 L20,7 M4,12 L20,12 M4,17 L20,17 M9,4.5 L9,9.5 M15,9.5 L15,14.5 M10.5,14.5 L10.5,19.5", false),
    };

    private readonly App _app;
    private readonly string _source;
    private readonly double _start, _end;
    private readonly List<AudioTrackInfo> _tracks;
    private SharePresetInfo _preset = SharePresetInfo.All[0];
    private int _targetMb = 20;
    private bool _updating;
    private CancellationTokenSource? _cts;
    private string _output = "";

    public ShareDialog(App app, string source, double start, double end, List<AudioTrackInfo> tracks)
    {
        InitializeComponent();
        (_app, _source, _start, _end, _tracks) = (app, source, start, end, tracks);
        NameText.Text = Path.GetFileName(source);
        LengthText.Text = $"{FormatHelper.FormatDuration(Math.Round(start))} – {FormatHelper.FormatDuration(Math.Round(end))} · {Math.Round(end - start)}s";
        var thumb = app.Ffmpeg.GetThumbnailPath(source);
        if (File.Exists(thumb)) Thumb.Source = ReadyThumb.Source = new BitmapImage(new Uri(thumb)) { DecodePixelWidth = 288 };
        foreach (var preset in SharePresetInfo.All) Platforms.Children.Add(PlatformButton(preset));
        Select(_preset);
    }

    private ToggleButton PlatformButton(SharePresetInfo preset)
    {
        var look = Looks[preset.Id];
        var button = new ToggleButton { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), Padding = new Thickness(0), Tag = preset };
        var selected = new SolidColorBrush(look.Accent);
        var selectedText = new SolidColorBrush(look.DarkText ? ColorHelper.FromArgb(255, 14, 15, 17) : Colors.White);
        foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            button.Resources["ToggleButtonBackgroundChecked" + state] = selected;
            button.Resources["ToggleButtonForegroundChecked" + state] = selectedText;
        }
        if (look.Data.Length == 0) button.Content = new TextBlock { Text = "GIF", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
        else
        {
            var path = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load(
                $"<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='24' Height='24' StrokeStartLineCap='Round' StrokeEndLineCap='Round' Data='{look.Data}'/>");
            // Follow the button's text colour, which changes with its state.
            button.Loaded += (_, _) => Paint();
            button.Checked += (_, _) => Paint();
            button.Unchecked += (_, _) => Paint();
            void Paint()
            {
                var brush = button.IsChecked == true ? selectedText : button.Foreground;
                if (look.Filled) path.Fill = brush;
                else (path.Stroke, path.StrokeThickness) = (brush, 1.8);
            }
            button.Content = new Viewbox { Width = 20, Height = 20, Child = path };
        }
        ToolTipService.SetToolTip(button, preset.Id == "custom" ? "Custom size" : preset.Label);
        AutomationProperties.SetName(button, preset.Id == "custom" ? "Custom size" : preset.Label);
        button.Click += (_, _) => Select(preset);
        return button;
    }

    private void Select(SharePresetInfo preset)
    {
        _preset = preset;
        _targetMb = preset.DefaultTargetMb ?? 0;
        foreach (var button in Platforms.Children.OfType<ToggleButton>()) button.IsChecked = button.Tag == preset;
        ErrorText.Visibility = Visibility.Collapsed;

        (int Mb, string Note)[] sizes = preset.Id switch
        {
            "discord" => [(20, "Free"), (50, "Nitro Basic"), (100, "Nitro")],
            "custom" => [(8, ""), (25, ""), (50, ""), (100, "")],
            _ => []
        };
        Sizes.Children.Clear();
        Sizes.ColumnDefinitions.Clear();
        Sizes.Visibility = sizes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SizeBox.Visibility = preset.Id == "custom" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (mb, note) in sizes)
        {
            Sizes.ColumnDefinitions.Add(new ColumnDefinition());
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = $"{mb} MB", HorizontalAlignment = HorizontalAlignment.Center });
            if (note.Length > 0) label.Children.Add(new TextBlock { Text = note, FontSize = 11, Opacity = 0.8, HorizontalAlignment = HorizontalAlignment.Center });
            var pill = new ToggleButton { Content = label, Tag = mb, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 5, 4, 5) };
            pill.Click += (_, _) => SetTarget(mb);
            Grid.SetColumn(pill, Sizes.Children.Count);
            Sizes.Children.Add(pill);
        }
        SetTarget(_targetMb);
    }

    private void SetTarget(int mb)
    {
        _targetMb = mb;
        foreach (var pill in Sizes.Children.OfType<ToggleButton>()) pill.IsChecked = (int)pill.Tag == mb;
        _updating = true;
        SizeBox.Value = Math.Max(2, mb);
        _updating = false;

        bool audio = _tracks.Any(t => !t.IsMuted && t.VolumePercent > 0.5);
        var plan = FfmpegService.PlanShareExport(_preset, Target, _end - _start, audio);
        PlanTitle.Text = _preset.Id == "custom" ? "Custom size" : _preset.Label;
        PlanDescription.Text = _preset.Description;
        PlanSummary.Text = _preset.IsGif ? $"~{plan.EstimatedMb:0.0} MB · GIF 480p 15 fps" : $"~{plan.EstimatedMb:0.0} MB · H.264 {plan.ResolutionLabel}";
        WarningText.Text = plan.Warning ?? "";
        WarningText.Visibility = plan.Warning is null ? Visibility.Collapsed : Visibility.Visible;
        ExportButton.Content = ExportLabel;
    }

    private int? Target => _preset.HasSizePicker ? _targetMb : _preset.DefaultTargetMb;

    private string ExportLabel => _preset.Id switch
    {
        "gif" => "Create GIF",
        "discord" or "custom" => "Compress and export",
        _ => $"Export for {_preset.Label}"
    };

    private void SizeBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_updating && !double.IsNaN(args.NewValue)) SetTarget((int)Math.Clamp(args.NewValue, 2, 500));
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            return;
        }
        using var cts = _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            var progress = new Progress<double>(p => Progress.Value = p);
            var (preset, target) = (_preset, Target);
            var result = await Task.Run(() => _app.Ffmpeg.ExportShareAsync(_source, _start, _end, _tracks, preset, target, null, progress, cts.Token));
            _output = result.OutputPath;
            Title = "Ready to share";
            OutputName.Text = Path.GetFileName(_output);
            OutputSummary.Text = result.Summary;
            DragHint.Text = preset.Id is "custom" or "gif" ? "Drag this into any app" : $"Drag this into {preset.Label} or any app";
            CopyButton.Content = "Copy file";
            Picker.Visibility = Visibility.Collapsed;
            Ready.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
        _cts = null;
        SetBusy(false);
    }

    private void SetBusy(bool busy)
    {
        foreach (var control in Platforms.Children.Concat(Sizes.Children).OfType<Control>().Append(SizeBox)) control.IsEnabled = !busy;
        ErrorText.Visibility = busy ? Visibility.Collapsed : ErrorText.Visibility;
        Progress.Value = 0;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.Content = busy ? "Cancel" : ExportLabel;
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args) => _cts?.Cancel();

    private void Again_Click(object sender, RoutedEventArgs e)
    {
        Title = "Share to...";
        Ready.Visibility = Visibility.Collapsed;
        Picker.Visibility = Visibility.Visible;
    }

    private async void Copy_Click(object sender, RoutedEventArgs e) =>
        CopyButton.Content = await ClipLibraryService.CopyFileToClipboardAsync(_output) ? "Copied" : "Could not copy";

    private void Reveal_Click(object sender, RoutedEventArgs e) => ClipLibraryService.RevealInExplorer(_output);

    private async void File_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            args.Data.SetStorageItems([await StorageFile.GetFileFromPathAsync(_output)]);
        }
        catch { args.Cancel = true; }
        finally { deferral.Complete(); }
    }
}
