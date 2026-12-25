using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using MonoGame.Extended;

namespace Apos.Shapes {
    /// <summary>
    /// Which points a path's fill covers when its outlines overlap or nest.
    /// </summary>
    public enum FillRule {
        /// <summary>
        /// A point is inside when the outlines around it don't cancel out. Two outlines drawn the
        /// same way round both fill, while one drawn the other way round cuts a hole.
        /// </summary>
        NonZero = 0,
        /// <summary>A point is inside when an odd number of outlines go around it, so every nested outline cuts a hole.</summary>
        EvenOdd = 1
    }

    /// <summary>
    /// An outline made of lines, curves and arcs that a <see cref="ShapeBatch"/> can fill and
    /// stroke. Build it once with <see cref="MoveTo"/>, <see cref="LineTo"/> and the curve
    /// methods, then draw it as often as you want. The fill is solved per pixel the same way
    /// text is, so it stays sharp at any size.
    ///
    /// The fill is prepared the first time the path is drawn after a change, which is the
    /// expensive part. A path you only move, turn, scale or recolor never pays it again. A path
    /// you edit every frame pays it every frame.
    ///
    /// One path can be drawn by any number of batches, from any thread. Don't change it while
    /// another thread draws it.
    /// </summary>
    public sealed class ShapePath {
        /// <summary>Creates an empty path whose curves are held to a thousandth of their own size.</summary>
        public ShapePath() { }
        /// <summary>Creates an empty path whose curves stay within the given distance.</summary>
        /// <param name="tolerance">See <see cref="Tolerance"/>.</param>
        public ShapePath(float tolerance) {
            Tolerance = tolerance;
        }

        /// <summary>
        /// How far, in the path's own units, a curve may stray from the exact one. Cubic curves
        /// and arcs are approximated as they are added, and strokes follow the outline as
        /// straight pieces this close to it. Null holds each curve to a thousandth of its own
        /// size. Set it before adding the curves it should apply to.
        /// </summary>
        public float? Tolerance { get; set; }

        /// <summary>Where the next segment starts.</summary>
        public Vector2 Current => _current;

        /// <summary>
        /// The smallest box around the whole outline, curves included, in the path's own units.
        /// Empty when the path has nothing in it.
        /// </summary>
        public RectangleF Bounds {
            get {
                if (!Box(out Vector2 min, out Vector2 max)) return RectangleF.Empty;
                return new RectangleF(min.X, min.Y, max.X - min.X, max.Y - min.Y);
            }
        }

        /// <summary>Whether the path has no segment in it yet.</summary>
        public bool IsEmpty => _quads.Count == 0;

        /// <summary>Starts a new outline at the given point.</summary>
        public void MoveTo(Vector2 point) {
            EndOutline();
            _current = point;
            _start = point;
            _open = _quads.Count;
            _starts.Add(_open);
            _counts.Add(0);
            _closed.Add(false);
            Changed();
        }

        /// <summary>Adds a straight line from <see cref="Current"/> to the given point.</summary>
        public void LineTo(Vector2 point) {
            if (_open < 0) MoveTo(_current);
            if (point == _current) return;
            Emit(_current, (_current + point) * 0.5f, point);
            _current = point;
        }

        /// <summary>Adds a quadratic curve from <see cref="Current"/> that bends toward the control point.</summary>
        public void QuadTo(Vector2 control, Vector2 point) {
            if (_open < 0) MoveTo(_current);
            if (point == _current && control == _current) return;
            Emit(_current, control, point);
            _current = point;
        }

        /// <summary>Adds a cubic curve from <see cref="Current"/> with two control points.</summary>
        public void CubicTo(Vector2 control1, Vector2 control2, Vector2 point) {
            if (_open < 0) MoveTo(_current);
            if (point == _current && control1 == _current && control2 == _current) return;
            Cubic(_current, control1, control2, point);
            _current = point;
        }

        /// <summary>
        /// Adds part of an ellipse from <see cref="Current"/> to the given point, the way SVG's
        /// arc command describes it. Radii too small to reach the point are scaled up until they
        /// do. A radius of 0 draws a straight line.
        /// </summary>
        /// <param name="radii">The ellipse's two radii, before it's turned.</param>
        /// <param name="rotation">How far the ellipse is turned, in radians.</param>
        /// <param name="largeArc">Takes the longer of the two ways around the ellipse.</param>
        /// <param name="sweep">Goes around clockwise on screen, where y points down.</param>
        /// <param name="point">Where the arc ends.</param>
        public void ArcTo(Vector2 radii, float rotation, bool largeArc, bool sweep, Vector2 point) {
            if (_open < 0) MoveTo(_current);
            Vector2 p0 = _current;
            if (point == p0) return;
            float rx = MathF.Abs(radii.X);
            float ry = MathF.Abs(radii.Y);
            if (rx < 1e-9f || ry < 1e-9f) {
                LineTo(point);
                return;
            }

            float cosPhi = MathF.Cos(rotation);
            float sinPhi = MathF.Sin(rotation);
            Vector2 d = (p0 - point) * 0.5f;
            float x1 = cosPhi * d.X + sinPhi * d.Y;
            float y1 = -sinPhi * d.X + cosPhi * d.Y;

            float lambda = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
            bool grown = lambda > 1f;
            if (grown) {
                float grow = MathF.Sqrt(lambda);
                rx *= grow;
                ry *= grow;
            }

            float rxs = rx * rx;
            float rys = ry * ry;
            float denom = rxs * y1 * y1 + rys * x1 * x1;
            float num = MathF.Max(rxs * rys - denom, 0f);
            // Radii scaled up to reach the endpoints put the center exactly on the chord's
            // midpoint. Reading that out of the difference of two products instead would take the
            // square root of the last few bits of a cancellation and move the whole arc.
            float coef = grown || denom <= 0f ? 0f : MathF.Sqrt(num / denom);
            if (largeArc == sweep) coef = -coef;
            float cx1 = coef * rx * y1 / ry;
            float cy1 = -coef * ry * x1 / rx;
            var center = new Vector2(
                cosPhi * cx1 - sinPhi * cy1 + (p0.X + point.X) * 0.5f,
                sinPhi * cx1 + cosPhi * cy1 + (p0.Y + point.Y) * 0.5f);

            var u = new Vector2((x1 - cx1) / rx, (y1 - cy1) / ry);
            var w = new Vector2((-x1 - cx1) / rx, (-y1 - cy1) / ry);
            float theta = MathF.Atan2(u.Y, u.X);
            float sweepAngle = MathF.Atan2(w.Y, w.X) - theta;
            if (!sweep && sweepAngle > 0f) sweepAngle -= MathF.Tau;
            if (sweep && sweepAngle < 0f) sweepAngle += MathF.Tau;
            if (sweepAngle == 0f) {
                LineTo(point);
                return;
            }

            // A quadratic through a sub arc's ends with its control point where the two tangents
            // meet sits (1 - cos h)^2 / (2 cos h) radii proud of the arc at its midpoint, for a
            // half angle h. The measured worst case on an ellipse runs about 15% over that, hence
            // the room left in the budget.
            float allow = (Tolerance is float tol ? tol / MathF.Max(rx, ry) : RelativeTolerance) * 0.6f;
            int pieces = (int)MathF.Ceiling(MathF.Abs(sweepAngle) / (MathF.PI * 0.5f));
            if (pieces < 1) pieces = 1;
            while (pieces < 256 && ArcError(MathF.Abs(sweepAngle) / pieces * 0.5f) > allow) {
                pieces++;
            }

            float step = sweepAngle / pieces;
            float half = step * 0.5f;
            float scale = 1f / MathF.Cos(half);
            Vector2 from = p0;
            for (int i = 0; i < pieces; i++) {
                float a0 = theta + step * i;
                float a1 = a0 + step;
                float mid = a0 + half;
                Vector2 c = OnEllipse(center, rx, ry, cosPhi, sinPhi, MathF.Cos(mid) * scale, MathF.Sin(mid) * scale);
                Vector2 to = i == pieces - 1
                    ? point
                    : OnEllipse(center, rx, ry, cosPhi, sinPhi, MathF.Cos(a1), MathF.Sin(a1));
                Emit(from, c, to);
                from = to;
            }
            _current = point;
        }

        /// <summary>
        /// Closes the current outline with a straight line back to where it started. A stroke
        /// joins the two ends instead of capping them. A fill treats every outline as closed
        /// either way.
        /// </summary>
        public void Close() {
            if (_open < 0) return;
            if (_current != _start) {
                Emit(_current, (_current + _start) * 0.5f, _start);
            }
            _counts[_counts.Count - 1] = _quads.Count - _open;
            _closed[_closed.Count - 1] = true;
            _current = _start;
            _open = -1;
        }

        /// <summary>Removes everything, so the path can be built again.</summary>
        public void Clear() {
            _quads.Clear();
            _starts.Clear();
            _counts.Clear();
            _closed.Clear();
            _current = Vector2.Zero;
            _start = Vector2.Zero;
            _open = -1;
            Changed();
        }

        /// <summary>
        /// Moves every point of the path through the matrix. Any affine transform is exact,
        /// skew included, since it maps a curve's control points to the transformed curve's.
        /// Only the X and Y parts of the matrix are read.
        /// </summary>
        public void Transform(Matrix matrix) {
            for (int i = 0; i < _quads.Count; i++) {
                PathQuad q = _quads[i];
                _quads[i] = new PathQuad(Vector2.Transform(q.P1, matrix), Vector2.Transform(q.P2, matrix), Vector2.Transform(q.P3, matrix));
            }
            _current = Vector2.Transform(_current, matrix);
            _start = Vector2.Transform(_start, matrix);
            Changed();
        }

        /// <summary>A copy of the path that can be changed on its own.</summary>
        public ShapePath Clone() {
            var copy = new ShapePath { Tolerance = Tolerance };
            copy._quads.AddRange(_quads);
            copy._starts.AddRange(_starts);
            copy._counts.AddRange(_counts);
            copy._closed.AddRange(_closed);
            copy._current = _current;
            copy._start = _start;
            copy._open = _open;
            return copy;
        }

        /// <summary>
        /// How many outlines the path holds. A <see cref="MoveTo"/> that nothing was added after
        /// doesn't count.
        /// </summary>
        public int OutlineCount => _open >= 0 && _quads.Count == _open ? _starts.Count - 1 : _starts.Count;

        /// <summary>Whether <see cref="Close"/> ended the given outline, which joins its ends when it's stroked.</summary>
        /// <param name="outline">Which outline, from 0 up to <see cref="OutlineCount"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="outline"/> isn't one of the path's outlines.</exception>
        public bool IsClosed(int outline) {
            CheckOutline(outline);
            return _closed[outline];
        }

        /// <summary>
        /// One outline as the points of a polyline that follows it, the same one a stroke follows.
        /// A closed outline doesn't repeat its first point at the end. Handy for collisions, hit
        /// tests and physics shapes.
        /// </summary>
        /// <param name="outline">Which outline, from 0 up to <see cref="OutlineCount"/>.</param>
        /// <param name="into">Cleared, then filled with the points.</param>
        /// <param name="tolerance">How far the polyline may stray from the curves, in the path's own units. Null uses <see cref="Tolerance"/>.</param>
        /// <exception cref="ArgumentNullException"><paramref name="into"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="outline"/> isn't one of the path's outlines.</exception>
        public void Flatten(int outline, List<Vector2> into, float? tolerance = null) {
            ArgumentNullException.ThrowIfNull(into);
            CheckOutline(outline);
            FlattenOutline(outline, into, tolerance ?? Tolerance);
            if (_closed[outline] && into.Count > 1 && into[^1] == into[0]) into.RemoveAt(into.Count - 1);
        }

        /// <summary>
        /// Prepares the fill and the stroke now instead of on the next draw, which is where the
        /// cost of a change is paid otherwise. Call it on a loading screen or another thread so
        /// the first frame that draws the path doesn't stall.
        /// </summary>
        public void Prepare() {
            Fill();
            Lines();
        }

        private void CheckOutline(int outline) {
            if ((uint)outline >= (uint)OutlineCount) throw new ArgumentOutOfRangeException(nameof(outline));
        }

        // Each curve is held to this fraction of its own size when no tolerance was given.
        internal const float RelativeTolerance = 0.001f;

        // The baker's design grid. Any grid works since the baker divides by the same number to
        // get ems back, and 2048 is what a TrueType font uses.
        private const int Grid = 2048;

        private readonly List<PathQuad> _quads = new();
        // One entry per outline: where its quads start, how many, and whether Close ended it.
        private readonly List<int> _starts = new();
        private readonly List<int> _counts = new();
        private readonly List<bool> _closed = new();
        private Vector2 _current;
        private Vector2 _start;
        private int _open = -1;

        private readonly object _gate = new();
        private int _version;
        private int _fillVersion = -1;
        private PathFill? _fill;
        private int _linesVersion = -1;
        private PathLines? _lines;

        internal int QuadCount(int outline) => outline == _starts.Count - 1 && _open >= 0 ? _quads.Count - _open : _counts[outline];
        internal PathQuad Quad(int outline, int i) => _quads[_starts[outline] + i];

        internal bool IsFinite {
            get {
                foreach (PathQuad q in _quads) {
                    if (!Finite(q.P1) || !Finite(q.P2) || !Finite(q.P3)) return false;
                }
                return true;
            }
        }

        private static bool Finite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

        private void Changed() => _version++;

        // Ends the open outline, so one that never got a segment is dropped now rather than
        // counted as empty.
        internal void Finish() => EndOutline();

        private void EndOutline() {
            if (_open < 0) return;
            _counts[_counts.Count - 1] = _quads.Count - _open;
            // An outline that never got a segment draws nothing, so it isn't kept.
            if (_counts[_counts.Count - 1] == 0) {
                _starts.RemoveAt(_starts.Count - 1);
                _counts.RemoveAt(_counts.Count - 1);
                _closed.RemoveAt(_closed.Count - 1);
            }
            _open = -1;
        }

        private void Emit(Vector2 p1, Vector2 p2, Vector2 p3) {
            _quads.Add(new PathQuad(p1, p2, p3));
            Changed();
        }

        private static float ArcError(float half) {
            float c = MathF.Cos(half);
            if (c <= 1e-6f) return float.MaxValue;
            float k = 1f - c;
            return k * k / (2f * c);
        }

        private static Vector2 OnEllipse(Vector2 center, float rx, float ry, float cosPhi, float sinPhi, float cx, float cy) {
            float x = rx * cx;
            float y = ry * cy;
            return new Vector2(center.X + cosPhi * x - sinPhi * y, center.Y + sinPhi * x + cosPhi * y);
        }

        // A cubic as a run of quadratics. Splitting a cubic into k equal pieces divides its third
        // difference by k^3, and a piece's midpoint quadratic sits sqrt(3) / 18 of that third
        // difference off the cubic, so the piece count comes straight out of the tolerance.
        private void Cubic(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3) {
            Vector2 third = p3 - p2 * 3f + p1 * 3f - p0;
            float err = 0.09622504f * third.Length();
            float tol = Tolerance ?? RelativeTolerance * Hull(p0, p1, p2, p3);
            int k = 1;
            if (err > tol && tol > 0f) {
                k = (int)MathF.Ceiling(MathF.Cbrt(err / tol));
                k = Math.Clamp(k, 1, 64);
            }
            float d = 1f / k;
            for (int i = 0; i < k; i++) {
                float t0 = i * d;
                float t1 = i == k - 1 ? 1f : (i + 1) * d;
                Vector2 q0 = i == 0 ? p0 : At(p0, p1, p2, p3, t0);
                Vector2 q3 = i == k - 1 ? p3 : At(p0, p1, p2, p3, t1);
                Vector2 q1 = q0 + Slope(p0, p1, p2, p3, t0) * (d / 3f);
                Vector2 q2 = q3 - Slope(p0, p1, p2, p3, t1) * (d / 3f);
                Emit(q0, (q1 * 3f - q0 + q2 * 3f - q3) * 0.25f, q3);
            }
        }

        private static float Hull(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3) {
            Vector2 min = Vector2.Min(Vector2.Min(p0, p1), Vector2.Min(p2, p3));
            Vector2 max = Vector2.Max(Vector2.Max(p0, p1), Vector2.Max(p2, p3));
            return (max - min).Length();
        }

        private static Vector2 At(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t) {
            float u = 1f - t;
            return p0 * (u * u * u) + p1 * (3f * u * u * t) + p2 * (3f * u * t * t) + p3 * (t * t * t);
        }
        private static Vector2 Slope(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t) {
            float u = 1f - t;
            return (p1 - p0) * (3f * u * u) + (p2 - p1) * (6f * u * t) + (p3 - p2) * (3f * t * t);
        }

        // The curves' own box rather than their control hull: a quadratic turns at most once per
        // axis, and where it turns is one divide.
        internal bool Box(out Vector2 min, out Vector2 max) {
            min = new Vector2(float.MaxValue, float.MaxValue);
            max = new Vector2(float.MinValue, float.MinValue);
            foreach (PathQuad q in _quads) {
                min = Vector2.Min(min, Vector2.Min(q.P1, q.P3));
                max = Vector2.Max(max, Vector2.Max(q.P1, q.P3));
                GrowAxis(q.P1.X, q.P2.X, q.P3.X, ref min.X, ref max.X);
                GrowAxis(q.P1.Y, q.P2.Y, q.P3.Y, ref min.Y, ref max.Y);
            }
            if (min.X > max.X) {
                min = Vector2.Zero;
                max = Vector2.Zero;
                return false;
            }
            return true;
        }

        // A point of the path put into the world the way the draw calls put it: scaled, moved by
        // the origin, turned and moved to the position.
        internal static Vector2 ToWorld(Vector2 p, Vector2 position, Vector2 scale, Vector2 origin, float sin, float cos) {
            float x = p.X * scale.X - origin.X;
            float y = p.Y * scale.Y - origin.Y;
            return new Vector2(position.X + x * cos - y * sin, position.Y + x * sin + y * cos);
        }

        // The box of the curves once they're in the world. An affine map takes a quadratic to a
        // quadratic, so this is as tight as the box in the path's own units.
        internal bool WorldBox(Vector2 position, Vector2 scale, Vector2 origin, float sin, float cos, out Vector2 min, out Vector2 max) {
            min = new Vector2(float.MaxValue, float.MaxValue);
            max = new Vector2(float.MinValue, float.MinValue);
            foreach (PathQuad q in _quads) {
                Vector2 p1 = ToWorld(q.P1, position, scale, origin, sin, cos);
                Vector2 p2 = ToWorld(q.P2, position, scale, origin, sin, cos);
                Vector2 p3 = ToWorld(q.P3, position, scale, origin, sin, cos);
                min = Vector2.Min(min, Vector2.Min(p1, p3));
                max = Vector2.Max(max, Vector2.Max(p1, p3));
                GrowAxis(p1.X, p2.X, p3.X, ref min.X, ref max.X);
                GrowAxis(p1.Y, p2.Y, p3.Y, ref min.Y, ref max.Y);
            }
            return min.X <= max.X;
        }

        private static void GrowAxis(float a, float b, float c, ref float lo, ref float hi) {
            float den = a - 2f * b + c;
            if (den == 0f) return;
            float t = (a - b) / den;
            if (!(t > 0f) || !(t < 1f)) return;
            float u = 1f - t;
            float v = u * u * a + 2f * u * t * b + t * t * c;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
        }

        // One outline as a polyline no further than tol from it. A quadratic split into k pieces
        // divides its second difference by k^2, and half that difference is how far a quadratic
        // strays from its own chord.
        private void FlattenOutline(int outline, List<Vector2> into, float? tol) {
            into.Clear();
            int start = _starts[outline];
            int count = QuadCount(outline);
            if (count == 0) return;
            into.Add(_quads[start].P1);
            for (int i = 0; i < count; i++) {
                PathQuad q = _quads[start + i];
                float bow = ((q.P1 + q.P3) * 0.5f - q.P2).Length() * 0.5f;
                float limit = tol ?? RelativeTolerance * (q.P3 - q.P1).Length();
                int k = 1;
                if (bow > limit) {
                    k = limit > 0f ? (int)MathF.Ceiling(MathF.Sqrt(bow / limit)) : 256;
                    k = Math.Clamp(k, 1, 256);
                }
                for (int j = 1; j <= k; j++) {
                    float t = j / (float)k;
                    float u = 1f - t;
                    into.Add(q.P1 * (u * u) + q.P2 * (2f * u * t) + q.P3 * (t * t));
                }
            }
        }

        // Cuts every outline down to the part inside a turned rectangle, given by its center, half
        // size and angle in the path's own frame. Points inside keep the fill they had. What's
        // left is only good for filling: an outline that left the box comes back along its edge.
        internal void ClipTo(Vector2 center, Vector2 half, float angle) {
            (float sin, float cos) = MathF.SinCos(angle);
            Vector2 Local(Vector2 p) {
                Vector2 d = p - center;
                return new Vector2(d.X * cos + d.Y * sin, d.Y * cos - d.X * sin);
            }
            Vector2 Back(Vector2 p) => new(center.X + p.X * cos - p.Y * sin, center.Y + p.X * sin + p.Y * cos);

            EndOutline();
            var quads = new List<PathQuad>();
            var starts = new List<int>();
            var counts = new List<int>();
            for (int s = 0; s < _starts.Count; s++) {
                int count = _counts[s];
                if (count == 0) continue;
                var loop = new List<GlyphCurve>(count + 1);
                for (int i = 0; i < count; i++) {
                    PathQuad q = _quads[_starts[s] + i];
                    loop.Add(new GlyphCurve { P1 = Local(q.P1), P2 = Local(q.P2), P3 = Local(q.P3) });
                }
                GlyphCurve first = loop[0];
                GlyphCurve last = loop[^1];
                if (last.P3 != first.P1) {
                    loop.Add(new GlyphCurve { P1 = last.P3, P2 = (last.P3 + first.P1) * 0.5f, P3 = first.P1 });
                }
                // One outline at a time, so each stays a loop of its own.
                List<GlyphCurve> kept = SvgTileClip.Clip(new List<List<GlyphCurve>> { loop }, -half.X, half.X, -half.Y, half.Y);
                if (kept.Count == 0) continue;
                starts.Add(quads.Count);
                counts.Add(kept.Count);
                foreach (GlyphCurve c in kept) quads.Add(new PathQuad(Back(c.P1), Back(c.P2), Back(c.P3)));
            }
            _quads.Clear();
            _quads.AddRange(quads);
            _starts.Clear();
            _starts.AddRange(starts);
            _counts.Clear();
            _counts.AddRange(counts);
            _closed.Clear();
            for (int i = 0; i < starts.Count; i++) _closed.Add(true);
            Changed();
        }

        // The fill, baked for the glyph shader, or null when there is nothing to fill.
        internal PathFill? Fill() {
            lock (_gate) {
                if (_fillVersion != _version) {
                    _fill = BakeFill();
                    _fillVersion = _version;
                }
                return _fill;
            }
        }

        // Every outline as a polyline, the way a stroke follows it.
        internal PathLines Lines() {
            lock (_gate) {
                if (_linesVersion != _version || _lines == null) {
                    var lines = new List<Vector2[]>();
                    var closed = new List<bool>();
                    var buffer = new List<Vector2>();
                    for (int i = 0; i < _starts.Count; i++) {
                        FlattenOutline(i, buffer, Tolerance);
                        if (buffer.Count < 2) continue;
                        lines.Add(buffer.ToArray());
                        closed.Add(_closed[i]);
                    }
                    _lines = new PathLines(lines.ToArray(), closed.ToArray());
                    _linesVersion = _version;
                }
                return _lines;
            }
        }

        // The outline is centered on its box and scaled so its farthest point is one em out,
        // which keeps every control point inside the [-2, 2] the KNI targets store them in.
        private PathFill? BakeFill() {
            if (_quads.Count == 0 || !IsFinite || !Box(out Vector2 min, out Vector2 max)) return null;
            // A box with no width or no height has no area to fill.
            if (!(max.X > min.X) || !(max.Y > min.Y)) return null;
            Vector2 center = (min + max) * 0.5f;
            float unit = MathF.Max(max.X - min.X, max.Y - min.Y) * 0.5f;
            if (!(unit > 0f) || !float.IsFinite(unit)) return null;
            float k = Grid / unit;

            List<GlyphCurve> flat = GlyphBake.Scratch.Mine.Curves;
            flat.Clear();
            for (int s = 0; s < _starts.Count; s++) AddContour(s, center, k, flat);
            if (flat.Count == 0) return null;

            float lox = float.MaxValue, hix = float.MinValue, loy = float.MaxValue, hiy = float.MinValue;
            foreach (GlyphCurve c in flat) {
                lox = MathF.Min(lox, MathF.Min(c.P1.X, MathF.Min(c.P2.X, c.P3.X)));
                hix = MathF.Max(hix, MathF.Max(c.P1.X, MathF.Max(c.P2.X, c.P3.X)));
                loy = MathF.Min(loy, MathF.Min(c.P1.Y, MathF.Min(c.P2.Y, c.P3.Y)));
                hiy = MathF.Max(hiy, MathF.Max(c.P1.Y, MathF.Max(c.P2.Y, c.P3.Y)));
            }
            int x1 = (int)MathF.Floor(lox);
            int y1 = (int)MathF.Floor(loy);
            int x2 = (int)MathF.Ceiling(hix);
            int y2 = (int)MathF.Ceiling(hiy);

            // A path can't change while it's being drawn, so nothing reads the last bake's arrays
            // anymore. The glyph itself is always a new one, since that's what the tables know it by.
            BakedGlyph? old = _fill?.Glyph;
            BakedGlyph glyph = GlyphBake.Bake(flat, 0, 0, 0, x1, y1, x2, y2, Grid, GlyphBake.MaxCurves, old);
            if (glyph.Clamped > 0) glyph = GlyphBake.Bake(flat, 0, 0, 0, x1, y1, x2, y2, Grid, GlyphBake.DenseCurves, old);
            if (glyph.Clamped > 0) {
                var contours = new List<List<GlyphCurve>>();
                for (int s = 0; s < _starts.Count; s++) {
                    if (QuadCount(s) == 0) continue;
                    var contour = new List<GlyphCurve>(QuadCount(s) + 1);
                    AddContour(s, center, k, contour);
                    contours.Add(contour);
                }
                glyph.Tiles = GlyphBake.Tile(contours, 0, x1, y1, x2, y2, Grid, glyph.Clamped);
            }
            if (!glyph.HasOutline && glyph.Tiles == null) return null;
            return new PathFill(glyph, center, unit);
        }

        // One outline's curves on the design grid, added to the list. Every outline is closed for
        // filling, whether or not Close said so.
        private void AddContour(int outline, Vector2 center, float k, List<GlyphCurve> into) {
            Vector2 Design(Vector2 p) => new((p.X - center.X) * k, (center.Y - p.Y) * k);

            int count = QuadCount(outline);
            if (count == 0) return;
            int start = into.Count;
            for (int i = 0; i < count; i++) {
                PathQuad q = _quads[_starts[outline] + i];
                into.Add(new GlyphCurve { P1 = Design(q.P1), P2 = Design(q.P2), P3 = Design(q.P3) });
            }
            Vector2 first = into[start].P1;
            Vector2 last = into[^1].P3;
            if (last != first) {
                into.Add(new GlyphCurve { P1 = last, P2 = (last + first) * 0.5f, P3 = first });
            }
        }
    }

    // One quadratic. A straight line has its control point at its midpoint, which is the same
    // line with a parameterization the glyph solver is happy with.
    internal readonly struct PathQuad {
        internal PathQuad(Vector2 p1, Vector2 p2, Vector2 p3) {
            P1 = p1;
            P2 = p2;
            P3 = p3;
        }
        internal readonly Vector2 P1;
        internal readonly Vector2 P2;
        internal readonly Vector2 P3;
    }

    // A baked fill, with where its em frame sits in the path: one em is Unit path units, its
    // origin is Center, and its y points up.
    internal sealed class PathFill {
        internal PathFill(BakedGlyph glyph, Vector2 center, float unit) {
            Glyph = glyph;
            Center = center;
            Unit = unit;
        }
        internal readonly BakedGlyph Glyph;
        internal readonly Vector2 Center;
        internal readonly float Unit;
    }

    internal sealed class PathLines {
        internal PathLines(Vector2[][] lines, bool[] closed) {
            Lines = lines;
            Closed = closed;
        }
        internal readonly Vector2[][] Lines;
        internal readonly bool[] Closed;
    }
}
