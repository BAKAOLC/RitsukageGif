using Avalonia.Controls;
using Avalonia.Input;

namespace RitsukageGif.Desktop
{
    internal sealed partial class ImageEditorWindow
    {
        private void EditorKeyDown(object? sender, KeyEventArgs args)
        {
            if (_loading is not null)
            {
                if (args.Key == Key.Escape) _loading.Cancel();
                args.Handled = true;
                return;
            }

            if (args.Handled || Session.IsEditingText ||
                FocusManager.GetFocusedElement() is TextBox or CompactNumberInput) return;
            if (_empty)
            {
                if (args.Key == Key.Escape) Close();
                args.Handled = args.Key == Key.Escape || TryDocumentShortcut(args);
                return;
            }

            if (Session.HandleNumberCaptionKey(args.Key, args.KeyModifiers, true))
            {
                args.Handled = true;
                return;
            }

            switch (args)
            {
                case { Key: Key.Enter, KeyModifiers: KeyModifiers.None } when IsStripEditing && HasStripSelection:
                    _ = RunAsync(ApplyStripAsync);
                    args.Handled = true;
                    return;
                case { Key: Key.Escape, KeyModifiers: KeyModifiers.None } when IsStripEditing:
                    SetStripMode(null);
                    args.Handled = true;
                    return;
                case { Key: Key.Space, KeyModifiers: KeyModifiers.None }:
                    Session.Tool = Session.Tool == ScreenshotTool.Select ? _lastDrawingTool : ScreenshotTool.Select;
                    args.Handled = true;
                    return;
            }

            if (!SelectionCommands.TryResolve(args.Key, args.KeyModifiers, out var definition,
                    annotations: Session))
            {
                args.Handled = TryDocumentShortcut(args) || TryZoomShortcut(args);
                return;
            }

            if (definition!.Command == SelectionCommand.TogglePolylineArrows)
            {
                args.Handled = Session.HandlePolylineArrowKey(args.Key);
                return;
            }

            args.Handled = ExecuteCommandCore(definition.Command, definition.Tool);
        }

        private bool TryDocumentShortcut(KeyEventArgs args)
        {
            switch (args)
            {
                case { Key: Key.N, KeyModifiers: KeyModifiers.Control }: _ = RunAsync(NewImageAsync); break;
                case { Key: Key.O, KeyModifiers: KeyModifiers.Control }: OpenImage(); break;
                case { Key: Key.V, KeyModifiers: KeyModifiers.Control }: PasteImage(); break;
                case { Key: Key.B, KeyModifiers: KeyModifiers.Control } when !_empty: ToggleInspector(); break;
                default: return false;
            }

            return true;
        }

        private bool TryZoomShortcut(KeyEventArgs args)
        {
            if (args.KeyModifiers != KeyModifiers.Control &&
                args is not { KeyModifiers: KeyModifiers.Control | KeyModifiers.Shift, Key: Key.OemPlus })
                return false;
            switch (args.Key)
            {
                case Key.D0 or Key.NumPad0: _viewport.FitToViewport(); break;
                case Key.D1 or Key.NumPad1: _viewport.ActualSize(); break;
                case Key.OemMinus or Key.Subtract: _viewport.SetZoom(_viewport.Zoom / 1.25); break;
                case Key.OemPlus or Key.Add: _viewport.SetZoom(_viewport.Zoom * 1.25); break;
                default: return false;
            }

            return true;
        }

        private void ExecuteCommand(SelectionCommand command)
        {
            ExecuteCommandCore(command, null);
        }

        private bool ExecuteCommandCore(SelectionCommand command, ScreenshotTool? tool)
        {
            // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
            switch (command)
            {
                case SelectionCommand.Cancel:
                    if (Session.IsDrawing) Session.CancelGesture();
                    else Close();
                    break;
                case SelectionCommand.SelectTool: Session.SelectDrawingTool(tool ?? ScreenshotTool.Select); break;
                case SelectionCommand.SimulateWheelUp: _simulatedWheel.Raise(1); break;
                case SelectionCommand.SimulateWheelDown: _simulatedWheel.Raise(-1); break;
                case SelectionCommand.Undo: Session.Undo(); break;
                case SelectionCommand.Redo: Session.Redo(); break;
                case SelectionCommand.Clear: Session.DeleteSelectedAnnotation(); break;
                case SelectionCommand.ClearAnnotations: Session.ClearAnnotations(); break;
                case SelectionCommand.ToggleAnnotations: Session.ToggleAnnotations(); break;
                case SelectionCommand.ToggleSecondaryEditing: Session.ToggleSecondaryEditing(); break;
                case SelectionCommand.RenumberAnnotations: Session.RenumberAnnotations(); break;
                case SelectionCommand.FinishPolyline: Session.FinishPolyline(); break;
                case SelectionCommand.Copy: Session.RequestComplete(ScreenshotOutputAction.Copy); break;
                case SelectionCommand.Save: Session.RequestComplete(ScreenshotOutputAction.Save); break;
                case SelectionCommand.QuickSave: Session.RequestComplete(ScreenshotOutputAction.QuickSave); break;
                case SelectionCommand.Print when ScreenshotPrintService.IsSupported:
                    Session.RequestComplete(ScreenshotOutputAction.Print); break;
                case SelectionCommand.RecognizeText: Session.RequestRecognition(RecognitionMode.Text); break;
                case SelectionCommand.RecognizeTextAndCopy:
                    _ = RunAsync(async () =>
                    {
                        // ReSharper disable once InlineTemporaryVariable
                        if (RecognitionRequested is { } recognize)
                            await recognize(this, await ComposeSdrAsync(), RecognitionMode.Text, true, _lifetime.Token);
                    });
                    break;
                case SelectionCommand.RecognizeQr: Session.RequestRecognition(RecognitionMode.Barcode); break;
                case SelectionCommand.RecognizeTable: Session.RequestRecognition(RecognitionMode.Table); break;
                case SelectionCommand.RecognizeFormula: Session.RequestRecognition(RecognitionMode.Formula); break;
                case SelectionCommand.Translate: Session.RequestTranslation(); break;
                default: return false;
            }

            return true;
        }
    }
}
