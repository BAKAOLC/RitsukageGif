namespace RitsukageGif.Desktop
{
    internal sealed partial class SelectionCoordinator
    {
        private IReadOnlyList<WindowControlTarget> _controlHierarchy = [];
        private int _controlRevision;

        private bool CanDetectHoverControl => Controls && !UsesLocalSource &&
                                              DetectionMode != CaptureDetectionMode.None &&
                                              ShapeMode == SelectionShapeMode.Rectangle;

        private WindowTarget? CurrentControlTarget => WindowSource
            ? ObserveDetectionTarget((_selectedTarget ?? _hoveredTarget) is { } target
                ? WindowLocator.RefreshCandidate(target)
                : null)
            : CandidateAtPoint(_pointer);

        private async Task<IReadOnlyList<WindowControlTarget>> FindControlHierarchyAsync(WindowTarget target,
            PixelPoint point, CancellationToken token)
        {
            var nativeTask = Task.Run(() => WindowControlLocator.FindHierarchy(target, point, token), token);
            var accessibilityTask = OperatingSystem.IsWindows()
                ? WindowsAccessibilityLocator.FindHierarchyAsync(target, point, token)
                : OperatingSystem.IsLinux()
                    ? LinuxAccessibilityLocator.FindHierarchyAsync(target, point, token)
                    : Task.FromResult<IReadOnlyList<WindowControlTarget>>([]);
            await Task.WhenAll(nativeTask, accessibilityTask);
            token.ThrowIfCancellationRequested();
            return MergeControlHierarchy(nativeTask.Result.Concat(accessibilityTask.Result), point,
                WindowSource ? target.Client : target.Bounds);
        }

        private static List<WindowControlTarget> MergeControlHierarchy(IEnumerable<WindowControlTarget> candidates,
            PixelPoint point, PixelRect limit)
        {
            // Independent providers can report overlapping siblings. Keep the most specific real
            // hit and its enclosing ancestors, without inventing a rectangle by intersecting siblings.
            var hierarchy = new List<WindowControlTarget>();
            foreach (var candidate in candidates.Select(item => item with { Bounds = item.Bounds.Intersect(limit) })
                         .Where(item => item.Bounds.Contains(point))
                         .OrderBy(item => (long)item.Bounds.Width * item.Bounds.Height))
            {
                if (hierarchy.Count > 0)
                {
                    var child = hierarchy[^1].Bounds;
                    if (candidate.Bounds == child || candidate.Bounds.Intersect(child) != child) continue;
                }

                hierarchy.Add(candidate);
            }

            hierarchy.Reverse();
            return hierarchy;
        }

        private async Task EnableMacControlsAsync()
        {
            try
            {
                var granted = await Task.Run(() => MacWindowSystem.CheckControlPermission(true), _cancel.Token);
                if (_finished) return;
                if (!granted)
                {
                    CompletionNotice = UiText.Get("PlatformAccessibilityPermission");
                    Refresh();
                    return;
                }

                Controls = true;
                DetectionMode = CaptureDetectionMode.Controls;
                PreferencesChanged?.Invoke();
                InvalidateControlDetection();
                UpdatePoint();
                Refresh();
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
            }
            catch (IOException error)
            {
                if (!_finished)
                {
                    CompletionNotice = error.Message;
                    Refresh();
                }
            }
        }

        private void InvalidateControlDetection()
        {
            _controlRevision++;
            _controlBounds = default;
            _controlPoint = null;
            _controlHierarchy = [];
            _candidateHierarchy = null;
        }
    }
}
