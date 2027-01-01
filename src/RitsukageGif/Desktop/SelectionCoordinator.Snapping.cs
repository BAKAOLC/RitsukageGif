namespace RitsukageGif.Desktop
{
    internal sealed partial class SelectionCoordinator
    {
        internal (int? X, int? Y) SnapEdges { get; private set; }

        private void RefreshSnapping()
        {
            if (SelectionManipulating)
            {
                if (_manipulationMoved)
                    MoveManipulation((long)_pointer.X - _manipulationAnchor.X,
                        (long)_pointer.Y - _manipulationAnchor.Y);
                return;
            }

            UpdateSnappedPointer();
            if (_state.Dragging) MoveGeometrySelection();
        }

        private void UpdateSnappedPointer()
        {
            if (SelectionManipulating) return;
            var mode = Mode;
            var x = (mode & 2) != 0 ? FindEdge(_pointer, true) : null;
            var y = (mode & 1) != 0 ? FindEdge(_pointer, false) : null;
            _mouse = ConstrainGeometryPoint(new(x ?? _pointer.X, y ?? _pointer.Y));
            SnapEdges = (x == _mouse.X ? x : null, y == _mouse.Y ? y : null);
        }

        private int? FindEdge(PixelPoint point, bool vertical)
        {
            int? best = null;
            var distance = int.MaxValue;
            foreach (var window in _windows)
            {
                // A dragged right/bottom edge is exclusive. At a shared seam it may belong to either
                // monitor, and the physical search radius depends on that monitor's own scaling.
                var region = window.Region;
                if (point.X < region.X || point.X > region.Right || point.Y < region.Y || point.Y > region.Bottom ||
                    window.FindEdge(point, vertical) is not { } hit) continue;
                var delta = Math.Abs(hit - (vertical ? point.X : point.Y));
                if (delta == 0) return hit;
                if (delta > distance || (delta == distance && !region.Contains(point))) continue;
                best = hit;
                distance = delta;
            }

            return best;
        }

        private PixelRect SnapManipulation(PixelRect region, long dx, long dy)
        {
            var mode = RectangularSelection ? Mode : 0;
            var handle = _selectionManipulation;
            var moving = handle == MoveSelection;
            var limits = _manipulationLimits;
            var x = (mode & 2) != 0 && (!moving || dx != 0)
                ? SnapAxis(region.X, region.Right, limits.X, limits.Right,
                    Math.Clamp(_pointer.Y, region.Y, region.Bottom - 1), true)
                : default;
            var y = (mode & 1) != 0 && (!moving || dy != 0)
                ? SnapAxis(region.Y, region.Bottom, limits.Y, limits.Bottom,
                    Math.Clamp(_pointer.X, region.X, region.Right - 1), false)
                : default;
            if (x.Delta != 0 || y.Delta != 0)
                region = TransformSelection(region, limits, x.Delta, y.Delta, handle);
            region = ConstrainGeometryResize(region, limits, handle, dx, dy);
            // The aspect-ratio constraint can move one of the two detected edges.
            SnapEdges = (x.Edge == region.X || x.Edge == region.Right ? x.Edge : null,
                y.Edge == region.Y || y.Edge == region.Bottom ? y.Edge : null);
            _mouse = moving ? _pointer : new(SnapEdges.X ?? _pointer.X, SnapEdges.Y ?? _pointer.Y);
            return region;
        }

        private (int? Edge, int Delta) SnapAxis(int start, int end, int min, int max, int cross, bool vertical)
        {
            var moving = _selectionManipulation == MoveSelection;
            var first = moving || (_selectionManipulation & (vertical ? 1 : 2)) != 0;
            var last = moving || (_selectionManipulation & (vertical ? 4 : 8)) != 0;
            (int? Edge, int Delta) best = default;
            if (first) TryEdge(start);
            if (last && best.Edge != start) TryEdge(end);
            return best;

            void TryEdge(int edge)
            {
                var point = vertical ? new PixelPoint(edge, cross) : new PixelPoint(cross, edge);
                if (FindEdge(point, vertical) is not { } hit) return;
                var delta = hit - edge;
                if (best.Edge.HasValue && Math.Abs(delta) >= Math.Abs(best.Delta)) return;
                var left = first ? start + delta : start;
                var right = last ? end + delta : end;
                if (left >= min && right <= max && left < right) best = (hit, delta);
            }
        }
    }
}
