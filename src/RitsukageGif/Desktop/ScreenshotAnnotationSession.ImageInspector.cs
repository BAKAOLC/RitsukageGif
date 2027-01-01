namespace RitsukageGif.Desktop
{
    internal sealed partial class ScreenshotAnnotationSession
    {
        internal (IReadOnlyList<ScreenshotAnnotation> Items, ScreenshotAnnotation? Selected) ImageObjects
            => (_annotations, _selected);

        internal void SelectImageObject(ScreenshotAnnotation annotation)
        {
            if (IsBusy || IsDrawing) return;
            CommitTextEdit();
            if (!_annotations.Contains(annotation)) return;
            Tool = ScreenshotTool.Select;
            AnnotationsVisible = true;
            _selected = annotation;
            LoadObjectStyle(annotation);
            Changed?.Invoke();
        }

        internal void MoveImageObject(bool front)
        {
            if (IsBusy || IsDrawing || _selected is not { } annotation) return;
            var index = _annotations.IndexOf(annotation);
            var target = front ? _annotations.Count - 1 : 0;
            if (index < 0 || index == target) return;
            SaveHistory();
            _annotations.RemoveAt(index);
            _annotations.Insert(target, annotation);
            Changed?.Invoke();
        }
    }
}
