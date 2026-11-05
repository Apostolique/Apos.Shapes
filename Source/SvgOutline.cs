// One element's geometry, built as a ShapePath in the element's own coordinates and moved into
// the document's by its transform once it's done.

using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Apos.Shapes {
    // The path data parser's view of a path: the path itself plus the control point a smooth
    // segment reflects. Curves are split in the element's own coordinates, before the transform
    // stretches them, so the tolerance is divided by how far the transform can stretch a unit
    // vector and still means what it says at the end.
    internal sealed class SvgOutline {
        internal SvgOutline(in SvgMatrix m, float tol) {
            _m = m;
            Path = new ShapePath(MathF.Max(tol / MathF.Max(m.MaxScale, 1e-9f), 1e-9f));
        }

        private readonly SvgMatrix _m;
        private bool _finished;

        // In document coordinates once Finish has run.
        internal readonly ShapePath Path;

        // The geometry's box in the element's own coordinates, which is what an
        // objectBoundingBox gradient is laid out against.
        internal Vector2 LocalMin;
        internal Vector2 LocalMax;
        internal bool HasBox;

        internal Vector2 Current => Path.Current;
        // The control point the next smooth segment reflects, and which kind it came from.
        internal Vector2 LastCubic;
        internal Vector2 LastQuad;
        internal bool AfterCubic;
        internal bool AfterQuad;

        internal bool IsEmpty => Path.IsEmpty;
        internal bool Finite => Path.IsFinite;
        internal int SubpathCount => Path.OutlineCount;
        internal bool Closed(int subpath) => Path.IsClosed(subpath);

        internal void MoveTo(Vector2 p) {
            AfterCubic = false;
            AfterQuad = false;
            Path.MoveTo(p);
        }

        internal void LineTo(Vector2 p) {
            AfterCubic = false;
            AfterQuad = false;
            Path.LineTo(p);
        }

        internal void QuadTo(Vector2 c, Vector2 p) {
            LastQuad = c;
            AfterQuad = true;
            AfterCubic = false;
            Path.QuadTo(c, p);
        }

        internal void CubicTo(Vector2 c1, Vector2 c2, Vector2 p) {
            LastCubic = c2;
            AfterCubic = true;
            AfterQuad = false;
            Path.CubicTo(c1, c2, p);
        }

        // Elliptical arc in the endpoint parameterization SVG writes it in, with the rotation in
        // degrees.
        internal void ArcTo(float rx, float ry, float rotation, bool largeArc, bool sweep, Vector2 p) {
            AfterCubic = false;
            AfterQuad = false;
            Path.ArcTo(new Vector2(rx, ry), rotation * (MathF.PI / 180f), largeArc, sweep, p);
        }

        internal void Close() {
            AfterCubic = false;
            AfterQuad = false;
            Path.Close();
        }

        // Runs once however often it's called, since the transform must only be applied once.
        internal void Finish() {
            if (_finished) return;
            _finished = true;
            Path.Finish();
            HasBox = Path.Box(out LocalMin, out LocalMax);
            Path.Transform(new Matrix(_m.A, _m.B, 0f, 0f, _m.C, _m.D, 0f, 0f, 0f, 0f, 1f, 0f, _m.E, _m.F, 0f, 1f));
        }

        // The geometry's box in document units.
        internal void DocBox(out Vector2 min, out Vector2 max) => Path.Box(out min, out max);

        internal void Flatten(int subpath, List<Vector2> into, float tol) => Path.Flatten(subpath, into, tol);
    }
}
