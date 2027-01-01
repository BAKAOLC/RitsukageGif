using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RitsukageGif.Desktop
{
    public sealed partial class MainWindow
    {
        private readonly ComboBox _outputSelector = new()
        {
            IsVisible = false, MinHeight = 0, Height = 24, FontSize = 12,
            Padding = new(4, 0), Margin = new(0, 5, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        private string[] _displayOutputs = [];
        private PointerPressedEventArgs? _previewPress;
        private bool _updatingOutputs;

        private void ConfigureOutputSelector()
        {
            _outputSelector.Bind(ToolTip.TipProperty, LiveText.Resource("OutputPreview"));
            _outputSelector.SelectionChanged += async (_, _) =>
            {
                if (_updatingOutputs || _outputSelector.SelectedItem is not ComboBoxItem { Tag: string path }) return;
                await LoadPreviewAsync(path);
            };
        }

        private void RefreshOutputs()
        {
            var outputs = _host.LastAnimationOutputs;
            if (_displayOutputs.SequenceEqual(outputs, StringComparer.Ordinal)) return;
            _displayOutputs = [.. outputs];
            _updatingOutputs = true;
            try
            {
                _outputSelector.ItemsSource = outputs.Select(path =>
                {
                    var item = new ComboBoxItem
                    {
                        Tag = path,
                        Content = new TextBlock
                        {
                            Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                    };
                    ToolTip.SetTip(item, path);
                    return item;
                }).ToArray();
                _outputSelector.SelectedIndex = Array.IndexOf(_displayOutputs, SelectedOutput);
                _outputSelector.IsVisible = outputs.Count > 1;
            }
            finally
            {
                _updatingOutputs = false;
            }
        }

        private void SelectOutput(string path)
        {
            RefreshOutputs();
            _host.SelectedAnimationOutput = path;
            _updatingOutputs = true;
            try
            {
                _outputSelector.SelectedIndex = Array.IndexOf(_displayOutputs, path);
            }
            finally
            {
                _updatingOutputs = false;
            }

            RefreshFromHost();
        }

        private void ConfigurePreviewActions()
        {
            _image.PointerPressed += (sender, args) =>
            {
                if (SelectedOutput is not { } path) return;
                var buttons = args.GetCurrentPoint(_image).Properties;
                if (buttons.IsRightButtonPressed)
                {
                    _ = RunMainActionAsync(() => _host.CopyFilesAsync([path]));
                }
                else if (buttons.IsLeftButtonPressed)
                {
                    _previewPress = args;
                    args.Pointer.Capture(_image);
                }
            };
            _image.PointerCaptureLost += (_, _) => _previewPress = null;
            _image.PointerMoved += (sender, args) =>
            {
                if (_previewPress is not { } press || SelectedOutput is not { } path) return;
                var delta = args.GetPosition(_image) - press.GetPosition(_image);
                var tap = Application.Current?.PlatformSettings?.GetTapSize(args.Pointer.Type) ?? new Size(4, 4);
                if (Math.Abs(delta.X) <= tap.Width && Math.Abs(delta.Y) <= tap.Height) return;
                args.Pointer.Capture(null);
                _ = RunMainActionAsync(async () =>
                {
                    var data = new DataTransfer();
                    data.Add(DataTransferItem.CreateFile(new ClipboardFileReference(path, StorageProvider)));
                    await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
                });
            };
            _image.PointerReleased += (sender, args) =>
            {
                if (_previewPress is null || args.InitialPressMouseButton != MouseButton.Left) return;
                args.Pointer.Capture(null);
                if (SelectedOutput is { } path)
                    _ = RunMainActionAsync(() => _host.ShowAnimationEditorAsync(path));
            };
        }

        private void RefreshStreamStatus()
        {
            var streams = _host.Streams;
            ToolTip.SetTip(_status, streams.Count == 0
                ? _host.Status
                : string.Join(Environment.NewLine,
                    streams.Select(stream =>
                    {
                        var state = UiText.Get(stream.State switch
                        {
                            "recording" => "StageRecording",
                            "encoding" => "StageEncoding",
                            "complete" => "RecordingComplete",
                            "cancelled" => "Cancelled",
                            _ => "RecordingFailed",
                        });
                        return $"{stream.Name}: {state} · {stream.Encoded} / {stream.Captured}" +
                               (stream.Error is { Length: > 0 } error ? $" · {error}" : "");
                    })));
        }
    }
}
