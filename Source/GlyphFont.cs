// Reads outlines and metrics out of a TrueType file and bakes a glyph the first time it is
// asked for.
// Derived from Forme (MIT, Christopher Whitley), itself derived from the Slug reference
// shaders (Eric Lengyel, MIT/Apache-2.0, patent dedicated to the public domain 2026-03-17).
// See THIRD_PARTY_NOTICES.md.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using StbTrueTypeSharp;

namespace Apos.Shapes {
    // A font file, its metrics, and the glyphs baked out of it so far. Baking is on demand and
    // permanent: any code point the file has an outline for works without being named up
    // front, and a glyph is only ever read out of the file once.
    //
    // Lookups only throw once the font is disposed. A code point with no glyph, a glyph with no
    // outline and an outline this baker cannot express all come back as a baked glyph with no
    // bands, which carries its advance so a line of text still measures right.
    internal sealed class GlyphFont : IDisposable {
        /// <exception cref="ArgumentException">The bytes are not a font this can read.</exception>
        internal GlyphFont(byte[] ttf, int maxCurves = GlyphBake.MaxCurves) {
            if (ttf == null || ttf.Length == 0) {
                throw new ArgumentException("A font needs its file bytes.", nameof(ttf));
            }
            MaxCurves = Math.Clamp(maxCurves, 1, 64);
            if (!FontFile.IsReadable(ttf)) {
                throw new ArgumentException("The bytes could not be read as a TrueType font.", nameof(ttf));
            }
            // stb keeps the pointer it is handed and never checks a bound, so it reads a copy that
            // can't move, with zeros after it for a damaged glyph to run into. An array allocated
            // pinned needs no handle, so a font nobody disposes is still collected.
            _data = GC.AllocateArray<byte>(ttf.Length + FontFile.Slack, pinned: true);
            ttf.CopyTo(_data, 0);
            _info = new StbTrueType.stbtt_fontinfo();
            unsafe {
                if (StbTrueType.stbtt_InitFont(_info, (byte*)Marshal.UnsafeAddrOfPinnedArrayElement(_data, 0), 0) == 0) {
                    _info.Dispose();
                    throw new ArgumentException("The bytes could not be read as a TrueType font.", nameof(ttf));
                }
                int ascent, descent, lineGap;
                StbTrueType.stbtt_GetFontVMetrics(_info, &ascent, &descent, &lineGap);
                Ascent = ascent;
                Descent = descent;
                LineGap = lineGap;
                // stb has no direct reader for the head table's unitsPerEm, but the scale that
                // maps one em to one pixel is its reciprocal.
                float scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(_info, 1f);
                UnitsPerEm = scale > 0f ? (int)MathF.Round(1f / scale) : 1000;
            }
            Quadratic = FontFile.Table(ttf, "glyf"u8) >= 0;
        }

        // What _info points into, so it has to live as long as this does.
        private byte[]? _data;
        private readonly StbTrueType.stbtt_fontinfo _info;
        private readonly Dictionary<int, int> _indices = new();
        private readonly Dictionary<int, BakedGlyph> _glyphs = new();
        private readonly Dictionary<int, BakedGlyph> _byCodePoint = new();
        private readonly Dictionary<long, int> _kerning = new();
        private readonly Dictionary<(int Glyph, int Level), Vector2[][]> _outlines = new();
        private readonly List<GlyphCurve> _scratch = new();
        private readonly List<int> _starts = new();
        // A font outlives any one batch and nothing stops two of them being on different
        // threads, the same way a ramp can be. Everything behind here mutates on first use, and
        // the font file's own reader is not reentrant either, so the whole lookup takes the
        // lock. It is uncontended in the ordinary case and a glyph is only ever read once.
        private readonly object _gate = new();
        private bool _disposed;

        // Design units per em, and the vertical metrics in the same units. A line of text
        // advances by Ascent - Descent + LineGap, with Descent negative.
        internal readonly int UnitsPerEm;
        internal readonly int Ascent;
        internal readonly int Descent;
        internal readonly int LineGap;
        // What every band list in this font is padded out to.
        internal readonly int MaxCurves;
        // Whether this file's outlines are the quadratics the baker takes.
        internal readonly bool Quadratic;

        // The baked glyph a code point maps to, baking it on first use. A line of text walks
        // over one of these per character, so the code point gets a map of its own rather than
        // paying for the index lookup and the glyph lookup apart.
        internal BakedGlyph Lookup(int codePoint) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposed, typeof(ShapeFont));
                if (_byCodePoint.TryGetValue(codePoint, out BakedGlyph? baked)) return baked;
                if (!_indices.TryGetValue(codePoint, out int index)) {
                    index = Find(codePoint);
                    _indices[codePoint] = index;
                }
                if (!_glyphs.TryGetValue(index, out baked)) {
                    baked = Bake(index);
                    _glyphs[index] = baked;
                }
                _byCodePoint[codePoint] = baked;
                return baked;
            }
        }

        // The font's glyph index for a code point, or 0 for the missing glyph.
        internal int Index(int codePoint) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposed, typeof(ShapeFont));
                if (_indices.TryGetValue(codePoint, out int index)) return index;
                index = Find(codePoint);
                _indices[codePoint] = index;
                return index;
            }
        }

        // A damaged character map can name a glyph the font doesn't have, which stb would go
        // looking for past the end of the file.
        private unsafe int Find(int codePoint) {
            int index = StbTrueType.stbtt_FindGlyphIndex(_info, codePoint);
            return (uint)index < (uint)_info.numGlyphs ? index : 0;
        }

        // The baked glyph for a font glyph index, baking it on first use.
        internal BakedGlyph Glyph(int glyph) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposed, typeof(ShapeFont));
                if (_glyphs.TryGetValue(glyph, out BakedGlyph? baked)) return baked;
                baked = Bake(glyph);
                _glyphs[glyph] = baked;
                return baked;
            }
        }

        // How much closer the second glyph sits to the first than its advance alone would put
        // it, in design units. Usually zero, and always zero for a font with no kerning.
        internal int Kerning(int left, int right) {
            long key = ((long)left << 32) | (uint)right;
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposed, typeof(ShapeFont));
                if (_kerning.TryGetValue(key, out int amount)) return amount;
                unsafe {
                    amount = StbTrueType.stbtt_GetGlyphKernAdvance(_info, left, right);
                }
                _kerning[key] = amount;
                return amount;
            }
        }

        private unsafe BakedGlyph Bake(int glyph) {
            int advance, bearing;
            StbTrueType.stbtt_GetGlyphHMetrics(_info, glyph, &advance, &bearing);
            if (!ReadCurves(glyph)) return Blank(glyph, advance, bearing);
            List<GlyphCurve> curves = _scratch;
            List<int> starts = _starts;

            int x1, y1, x2, y2;
            StbTrueType.stbtt_GetGlyphBox(_info, glyph, &x1, &y1, &x2, &y2);
            BakedGlyph baked = GlyphBake.Bake(curves, glyph, advance, bearing, x1, y1, x2, y2, UnitsPerEm, MaxCurves);
            if (baked.Clamped > 0 && MaxCurves < GlyphBake.DenseCurves) {
                baked = GlyphBake.Bake(curves, glyph, advance, bearing, x1, y1, x2, y2, UnitsPerEm, GlyphBake.DenseCurves);
            }
            if (baked.Clamped > 0) {
                baked.Tiles = GlyphBake.Tile(Contours(curves, starts), glyph, x1, y1, x2, y2, UnitsPerEm, baked.Clamped);
            }
            return baked;
        }

        // Reads a glyph's outline into _scratch in design units, and where each contour starts into
        // _starts. False when there's nothing to draw.
        private unsafe bool ReadCurves(int glyph) {
            StbTrueType.stbtt_vertex* verts;
            int count = StbTrueType.stbtt_GetGlyphShape(_info, glyph, &verts);
            if (count == 0) return false;

            // Cubics come from CFF outlines. The Slug solver is quadratic only, so an OTF glyph
            // bakes blank rather than baking something that is not the glyph.
            for (int v = 0; v < count; v++) {
                if (verts[v].type == StbTrueType.STBTT_vcubic) {
                    StbTrueType.stbtt_FreeShape(_info, verts);
                    return false;
                }
            }

            List<GlyphCurve> curves = _scratch;
            curves.Clear();
            // Where each contour's curves start, kept in case the outline has to be tiled, which
            // cuts it one closed contour at a time.
            List<int> starts = _starts;
            starts.Clear();
            float x = 0f, y = 0f;
            for (int v = 0; v < count; v++) {
                ref StbTrueType.stbtt_vertex vert = ref verts[v];
                float nx = vert.x;
                float ny = vert.y;
                switch ((int)vert.type) {
                    case StbTrueType.STBTT_vmove:
                        starts.Add(curves.Count);
                        break;
                    case StbTrueType.STBTT_vline:
                        curves.Add(new GlyphCurve {
                            P1 = new Vector2(x, y),
                            P2 = new Vector2((x + nx) * 0.5f, (y + ny) * 0.5f),
                            P3 = new Vector2(nx, ny),
                        });
                        break;
                    case StbTrueType.STBTT_vcurve:
                        curves.Add(new GlyphCurve {
                            P1 = new Vector2(x, y),
                            P2 = new Vector2(vert.cx, vert.cy),
                            P3 = new Vector2(nx, ny),
                        });
                        break;
                }
                x = nx;
                y = ny;
            }
            StbTrueType.stbtt_FreeShape(_info, verts);
            return curves.Count > 0;
        }

        // A glyph's contours as polylines in em units, y up, for stroking. They stay within a
        // tenth of a pixel of the curves at the given pixels per em, rounded up to a power of
        // two so a glyph that changes size only flattens again once in a while.
        internal Vector2[][] Outline(int glyph, float pixelsPerEm) {
            int level = Math.Clamp((int)MathF.Ceiling(MathF.Log2(pixelsPerEm / 16f)), 0, 10);
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposed, typeof(ShapeFont));
                if (_outlines.TryGetValue((glyph, level), out Vector2[][]? lines)) return lines;
                lines = ReadCurves(glyph) ? Flatten(0.1f / (16 << level)) : [];
                _outlines[(glyph, level)] = lines;
                return lines;
            }
        }

        private Vector2[][] Flatten(float tolerance) {
            var lines = new List<Vector2[]>();
            var points = new List<Vector2>();
            foreach (List<GlyphCurve> contour in Contours(_scratch, _starts)) {
                points.Clear();
                foreach (GlyphCurve c in contour) {
                    Vector2 p1 = c.P1 / UnitsPerEm, p2 = c.P2 / UnitsPerEm, p3 = c.P3 / UnitsPerEm;
                    // A quadratic cut into n even steps strays from its chords by a quarter of
                    // its second difference over n squared.
                    float bend = (p1 - 2f * p2 + p3).Length() * 0.25f;
                    int steps = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(bend / tolerance)), 1, 64);
                    for (int i = 0; i < steps; i++) {
                        float t = i / (float)steps;
                        float s = 1f - t;
                        points.Add(p1 * (s * s) + p2 * (2f * s * t) + p3 * (t * t));
                    }
                }
                lines.Add(points.ToArray());
            }
            return lines.ToArray();
        }

        // The outline split back into its closed contours.
        private static List<List<GlyphCurve>> Contours(List<GlyphCurve> curves, List<int> starts) {
            var contours = new List<List<GlyphCurve>>(starts.Count);
            for (int i = 0; i < starts.Count; i++) {
                int end = i + 1 < starts.Count ? starts[i + 1] : curves.Count;
                if (end > starts[i]) contours.Add(curves.GetRange(starts[i], end - starts[i]));
            }
            return contours;
        }

        // A glyph with nothing to draw still advances the cursor, so whitespace does not
        // collapse and an unsupported outline leaves a gap the right size.
        private static BakedGlyph Blank(int glyph, int advance, int bearing) {
            return new BakedGlyph(glyph) {
                Advance = advance,
                Bearing = bearing,
                MaxCurves = 0,
            };
        }

        public void Dispose() {
            lock (_gate) {
                if (_disposed) return;
                _disposed = true;
                _info.Dispose();
                _data = null;
            }
        }
    }
}
