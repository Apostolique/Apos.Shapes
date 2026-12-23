using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Apos.Shapes {
    public partial class ShapeBatch {
        /// <summary>
        /// Groups upcoming draws into a layer. They draw together as one image, which then goes
        /// into the batch in their place, so the opacity, the blur and the blend state apply to the
        /// group rather than to each shape. <see cref="PopLayer"/> ends the layer. Layers nest.
        /// </summary>
        /// <remarks>
        /// The clips that are active cut the finished layer, so a blur stops at their edge. Clips
        /// pushed inside the layer cut what's drawn in it, before the blur.
        ///
        /// Each layer takes a render target about as large as what's in it, and a few draw calls. A
        /// layer that changes nothing costs nothing. Layers draw during <see cref="End"/>, which
        /// goes back to the render target that was bound and keeps what's in it. One created with
        /// <see cref="RenderTargetUsage.DiscardContents"/> gets copied to do that and loses its
        /// depth buffer, so give it <see cref="RenderTargetUsage.PreserveContents"/> if you can.
        /// </remarks>
        /// <param name="opacity">How opaque the group is, from 0 to 1.</param>
        /// <param name="blur">
        /// Standard deviation of a Gaussian blur over the group, in world units. It's the same
        /// measure <see cref="FillCircleBlurred"/> takes. A perspective view blurs the whole layer
        /// by as much as the middle of the screen.
        /// </param>
        /// <param name="blend">
        /// How the group blends with what's behind it. Defaults to how the batch blends, or to
        /// <see cref="BlendState.AlphaBlend"/> inside another layer. <see cref="BlendState.Additive"/>
        /// makes it glow. Shapes inside the group always blend with each other normally.
        /// </param>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void PushLayer(float opacity = 1f, float blur = 0f, BlendState? blend = null) {
            if (!_beginCalled) {
                throw new InvalidOperationException("Begin must be called before PushLayer.");
            }

            float sigma = BlurPixels(blur);
            BlendState state = blend != null ? Premultiplied(blend) : InheritedBlend;
            OpenLayer(LayerKind.Group, opacity, sigma, state, opacity >= 1f && sigma == 0f && state == BlendState.AlphaBlend);
        }

        private Layer OpenLayer(LayerKind kind, float opacity, float sigma, BlendState blend, bool passThrough) {
            Layer layer = _layerPool.Count > 0 ? _layerPool.Pop() : new Layer();
            layer.Kind = kind;
            layer.Parent = _layer;
            layer.Opacity = opacity > 0f ? MathF.Min(opacity, 1f) : 0f;
            layer.Sigma = sigma;
            layer.Blend = blend;
            layer.PassThrough = passThrough;
            layer.Reach = (_layer?.Reach ?? 0f) + LayerPad(sigma);
            layer.ClipBase = _clips.Count;
            layer.ClipFloor = _clipFloor;
            layer.FirstRun = Math.Max(_runCount - 1, 0);
            _openLayers.Add(layer);

            if (!layer.PassThrough) {
                _layer = layer;
                // A perspective view can't put the clips on the finished layer, since its corners
                // may not have a place in the world. They cut what's in it instead. A mask leaves
                // them to what it cuts.
                if (!_isPerspective || kind == LayerKind.Mask) _clipFloor = _clips.Count;
            }
            _clipsChanged = true;
            return layer;
        }

        // How a layer blends when nothing says otherwise.
        private BlendState InheritedBlend => _layer == null ? _blendState : BlendState.AlphaBlend;
        private float BlurPixels(float blur) {
            float sigma = blur > 0f ? MathF.Min(blur / LayerPixelSize(), _maxLayerBlur) : 0f;
            return sigma >= _minLayerBlur ? sigma : 0f;
        }

        /// <summary>
        /// Ends the layer the last <see cref="PushLayer"/> started and draws it. Clips pushed inside
        /// the layer come off with it.
        /// </summary>
        /// <exception cref="InvalidOperationException">No layer is open, or the last thing opened is a mask.</exception>
        public void PopLayer() {
            Layer layer = LastOpened(LayerKind.Group, "PopLayer was called without a PushLayer to match it.");
            CloseLayer(layer);
            if (layer.PassThrough) {
                Recycle(layer);
                return;
            }
            FinishLayer(layer);
        }

        /// <summary>
        /// Starts a mask, which cuts what you draw to a shape of your own. Draw the mask, call
        /// <see cref="ApplyMask"/>, draw what it cuts, and end with <see cref="PopMask"/>. Any mix
        /// of shapes, text, textures and SVGs works as a mask. Where it's see-through, so is what
        /// it cuts. Its colors don't matter. Masks nest.
        /// </summary>
        /// <remarks>
        /// For a rectangle, a rounded rectangle or a circle, <see cref="PushClip"/> costs less. A
        /// mask takes two layers; see <see cref="PushLayer"/>.
        /// </remarks>
        /// <param name="invert">Keeps what's outside the mask instead of what's inside it, to cut holes.</param>
        /// <param name="blur">
        /// Standard deviation of a Gaussian blur over the mask, in world units, for a soft edge.
        /// </param>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void PushMask(bool invert = false, float blur = 0f) {
            if (!_beginCalled) {
                throw new InvalidOperationException("Begin must be called before PushMask.");
            }
            OpenLayer(LayerKind.Masked, 1f, 0f, InheritedBlend, false);
            OpenLayer(LayerKind.Mask, 1f, BlurPixels(blur), invert ? _cutOutside : _cutInside, false);
        }

        /// <summary>
        /// Ends the shapes of the mask that the last <see cref="PushMask"/> started. What's drawn
        /// from here to <see cref="PopMask"/> gets cut by it. Clips pushed inside the mask come off.
        /// </summary>
        /// <exception cref="InvalidOperationException">No mask is waiting for this.</exception>
        public void ApplyMask() {
            Layer mask = LastOpened(LayerKind.Mask, "ApplyMask was called without a PushMask to match it.");
            CloseLayer(mask);
            Layer masked = mask.Parent!;
            masked.Mask = mask;
            mask.Closed = true;
            mask.EndRun = _runCount;
            // It goes in once everything it cuts is there, but it draws first either way.
            _layers.Add(mask);
            if (mask.Targets.Count == 0) mask.Region = MeasureLayer(mask);
            mask.Visible = mask.Region.Width > 0 && mask.Region.Height > 0;
            // An empty mask lets nothing through.
            if (!mask.Visible && mask.Blend == _cutInside) masked.Opacity = 0f;
        }

        /// <summary>
        /// Draws what came after <see cref="ApplyMask"/>, cut by the mask. Clips pushed since then
        /// come off with it.
        /// </summary>
        /// <exception cref="InvalidOperationException">No mask is open, or it's missing its <see cref="ApplyMask"/>.</exception>
        public void PopMask() {
            Layer masked = LastOpened(LayerKind.Masked, "PopMask was called without a PushMask and an ApplyMask to match it.");
            Layer mask = masked.Mask!;
            masked.EndRun = _runCount;
            if (masked.Opacity > 0f) {
                if (masked.Targets.Count == 0) {
                    masked.Region = MeasureLayer(masked);
                    if (mask.Blend == _cutInside) masked.Region = Rectangle.Intersect(masked.Region, mask.Region);
                }
                if (mask.Visible && masked.Region.Width > 0 && masked.Region.Height > 0) {
                    // Over everything in the layer, and past any clip.
                    _clipFloor = _clips.Count;
                    _clipsChanged = true;
                    mask.Visible = EmitLayer(mask);
                    // A flush since ApplyMask already drew it and took it off the list.
                    if (mask.Done) _layers.Add(mask);
                }
            }
            masked.Measured = true;
            CloseLayer(masked);
            FinishLayer(masked);
        }

        private Layer LastOpened(LayerKind kind, string message) {
            if (_openLayers.Count == 0 || _openLayers[^1].Kind != kind) throw new InvalidOperationException(message);
            return _openLayers[^1];
        }
        // Goes back to the layer around it, with the clips as they were.
        private void CloseLayer(Layer layer) {
            _openLayers.RemoveAt(_openLayers.Count - 1);
            _clips.RemoveRange(layer.ClipBase, _clips.Count - layer.ClipBase);
            _clipFloor = layer.ClipFloor;
            _clipsChanged = true;
            if (!layer.PassThrough) _layer = layer.Parent;
        }
        private void FinishLayer(Layer layer) {
            layer.EndRun = _runCount;
            layer.Closed = true;
            _layers.Add(layer);
            if (layer.Opacity > 0f) {
                // One that started drawing in an earlier flush already has its region.
                if (layer.Targets.Count == 0 && !layer.Measured) layer.Region = MeasureLayer(layer);
                layer.Visible = layer.Region.Width > 0 && layer.Region.Height > 0 && EmitLayer(layer);
            }
        }

        private enum LayerKind {
            Group,
            Masked, // What a mask cuts, with the mask as the last thing drawn in it.
            Mask,
        }

        // A group of draws that goes to a render target of its own and comes back as one quad.
        private sealed class Layer {
            public LayerKind Kind;
            public Layer? Parent; // The closest one around it that isn't a pass through.
            public Layer? Mask;   // The mask that cuts it, once that's closed.
            public bool Done;     // A mask that an earlier flush finished, waiting on what it cuts.
            public bool Measured; // It already knows its region.
            public float Opacity;
            public float Sigma;   // The blur in pixels.
            public BlendState Blend = BlendState.AlphaBlend;
            public bool PassThrough; // It changes nothing, so its draws go straight to the parent.
            public float Reach;   // How far outside the viewport something in it can still show from, in pixels.
            public int ClipBase;  // How many clips there were around it.
            public int ClipFloor; // The first clip that applied to draws around it.
            // The runs with its draws, and the runs of the layers inside it. Only good until the
            // next flush, which starts the runs over.
            public int FirstRun;
            public int EndRun;
            public bool Closed;
            public bool Visible;
            public Rectangle Region; // The part of the screen it covers, in pixels.
            public int Quad = -1;    // Its quad's first vertex, once it has one.
            public bool Started;     // An earlier flush already drew part of it.
            // What it draws into, then each smaller copy on the way to the size it blurs at. The
            // last one ends up holding the finished layer.
            public readonly List<RenderTarget2D> Targets = new();
            public RenderTarget2D? Ping;

            public int Scale => LayerScale(Sigma);
            // Whether it and everything around it shows.
            public bool Drawn {
                get {
                    for (Layer? l = this; l != null; l = l.Parent) {
                        if (l.Closed ? !l.Visible : l.Opacity <= 0f) return false;
                    }
                    return true;
                }
            }
        }

        // A blur this small doesn't show, and one this large already spreads over the screen.
        private const float _minLayerBlur = 0.01f;
        private const float _maxLayerBlur = 512f;
        // The blur runs on a copy shrunk until its standard deviation is at most this many texels,
        // which is what its taps reach out to three deviations.
        private const float _layerSigma = 4f;
        private const int _layerTaps = 7;

        private static float LayerPad(float sigma) => sigma > 0f ? MathF.Ceiling(sigma * 3f) + 1f : 0f;
        private static int LayerScale(float sigma) {
            int scale = 1;
            while (sigma > _layerSigma * scale) scale *= 2;
            return scale;
        }

        // The size of a pixel that turns a layer's blur into pixels, which is the one at the
        // middle of the screen under perspective.
        private float LayerPixelSize() {
            if (!_isPerspective) return _pixelSize;
            Matrix m = _worldToClip;
            float det = m.M11 * m.M22 - m.M21 * m.M12;
            if (MathF.Abs(det) <= 1e-20f) return _pixelSize;
            return PixelSizeAt(new Vector2(m.M21 * m.M42 - m.M22 * m.M41, m.M12 * m.M41 - m.M11 * m.M42) / det);
        }

        // Everything the shader draws comes out premultiplied, so a state that multiplies the source
        // by its alpha, like Additive, would do it a second time.
        private BlendState Premultiplied(BlendState blend) {
            if (blend.ColorSourceBlend != Blend.SourceAlpha && blend.AlphaSourceBlend != Blend.SourceAlpha) return blend;
            if (!_premultiplied.TryGetValue(blend, out BlendState? state)) {
                state = new BlendState {
                    ColorSourceBlend = blend.ColorSourceBlend == Blend.SourceAlpha ? Blend.One : blend.ColorSourceBlend,
                    AlphaSourceBlend = blend.AlphaSourceBlend == Blend.SourceAlpha ? Blend.One : blend.AlphaSourceBlend,
                    ColorDestinationBlend = blend.ColorDestinationBlend,
                    AlphaDestinationBlend = blend.AlphaDestinationBlend,
                    ColorBlendFunction = blend.ColorBlendFunction,
                    AlphaBlendFunction = blend.AlphaBlendFunction,
                    BlendFactor = blend.BlendFactor,
                    ColorWriteChannels = blend.ColorWriteChannels,
                };
                _premultiplied[blend] = state;
            }
            return state;
        }

        // The pixels a layer covers: what's drawn in it and how far that blurs, as far as it can
        // reach the screen.
        private Rectangle MeasureLayer(Layer layer) {
            Vector2 min = new(float.PositiveInfinity);
            Vector2 max = new(float.NegativeInfinity);
            bool everything = false;
            for (int r = layer.FirstRun; r < layer.EndRun && !everything; r++) {
                ref DrawRun run = ref _runs[r];
                if (run.Layer != layer) continue;
                int end = (r + 1 < _runCount ? _runs[r + 1].FirstIndex : _indexCount) / 6 * 4;
                for (int v = run.FirstIndex / 6 * 4; v < end; v++) {
                    Vector2 p = _vertices[v].Position;
                    Vector2 screen;
                    if (run.Composite != null && _isPerspective) {
                        screen = p;
                    } else {
                        float w = p.X * _worldToClip.M14 + p.Y * _worldToClip.M24 + _worldToClip.M44;
                        // Behind the camera, so it could cover anything.
                        if (!(w > 1e-6f)) {
                            everything = true;
                            break;
                        }
                        screen = new Vector2(
                            ((p.X * _worldToClip.M11 + p.Y * _worldToClip.M21 + _worldToClip.M41) / w + 1f) * _halfViewport.X,
                            (1f - (p.X * _worldToClip.M12 + p.Y * _worldToClip.M22 + _worldToClip.M42) / w) * _halfViewport.Y);
                    }
                    min = Vector2.Min(min, screen);
                    max = Vector2.Max(max, screen);
                }
            }
            if (everything) return ScreenRegion(layer, new Vector2(float.NegativeInfinity), new Vector2(float.PositiveInfinity));
            Vector2 pad = new(LayerPad(layer.Sigma));
            min -= pad;
            max += pad;
            // The clips that will cut the finished layer say how much of it can show. What's drawn
            // past that still counts as far as the blur brings it in.
            if (layer.Kind != LayerKind.Mask && !_isPerspective) {
                for (int i = Math.Max(layer.ClipFloor, layer.ClipBase - _clipFrames.Length); i < layer.ClipBase; i++) {
                    Clip c = _clips[i];
                    Vector2 clipMin = new(float.PositiveInfinity);
                    Vector2 clipMax = new(float.NegativeInfinity);
                    for (int k = 0; k < 4; k++) {
                        Vector2 corner = WorldToPixel(c.Corner(k % 2 * 2f - 1f, k / 2 * 2f - 1f));
                        clipMin = Vector2.Min(clipMin, corner);
                        clipMax = Vector2.Max(clipMax, corner);
                    }
                    Vector2 fade = pad + new Vector2(c.AaSize * 1.5f + 1f);
                    min = Vector2.Max(min, clipMin - fade);
                    max = Vector2.Min(max, clipMax + fade);
                }
            }
            return ScreenRegion(layer, min, max);
        }
        // For a view that isn't perspective.
        private Vector2 WorldToPixel(Vector2 p) => new(
            ((p.X * _worldToClip.M11 + p.Y * _worldToClip.M21 + _worldToClip.M41) / _worldToClip.M44 + 1f) * _halfViewport.X,
            (1f - (p.X * _worldToClip.M12 + p.Y * _worldToClip.M22 + _worldToClip.M42) / _worldToClip.M44) * _halfViewport.Y);
        private Rectangle ScreenRegion(Layer layer, Vector2 min, Vector2 max) {
            // An even size keeps pixels where the dither expects them, and a layer that shrinks
            // needs whole texels at every step. Counting from the corner of the screen keeps a
            // blur from shimmering when what's in it moves.
            int step = Math.Max(layer.Scale, 2);
            var (x, width) = Span(min.X, max.X, _halfViewport.X * 2f);
            var (y, height) = Span(min.Y, max.Y, _halfViewport.Y * 2f);
            return new Rectangle(x, y, width, height);

            (int, int) Span(float from, float to, float size) {
                // HiDef only promises textures this large, unless the screen is larger already.
                float margin = Math.Clamp((MathF.Max(_maxLayerSize, size) - size) * 0.5f - step, 0f, layer.Reach);
                from = MathF.Max(from, -margin);
                to = MathF.Min(to, size + margin);
                if (!(to > from)) return (0, 0);
                int first = (int)MathF.Floor(from / step) * step;
                int last = (int)MathF.Ceiling(to / step) * step;
                return (first, last - first);
            }
        }
        private const float _maxLayerSize = 4096f;

        // Puts a finished layer into the one around it as a textured quad over its region. False
        // when the view is flat and nothing shows. The texture coordinates come with the target,
        // when the flush picks one; see PlanLayers.
        private bool EmitLayer(Layer layer) {
            Rectangle region = layer.Region;
            Vector2 topLeft = new(region.Left, region.Top);
            Vector2 topRight = new(region.Right, region.Top);
            Vector2 bottomRight = new(region.Right, region.Bottom);
            Vector2 bottomLeft = new(region.Left, region.Bottom);
            if (!_isPerspective) {
                // Back to the world, where the clips are.
                Matrix m = _worldToClip;
                float det = m.M11 * m.M22 - m.M21 * m.M12;
                if (!(MathF.Abs(det) > 0f)) return false;
                Vector2 World(Vector2 screen) {
                    float x = (screen.X / _halfViewport.X - 1f) * m.M44 - m.M41;
                    float y = (1f - screen.Y / _halfViewport.Y) * m.M44 - m.M42;
                    return new Vector2(x * m.M22 - y * m.M21, y * m.M11 - x * m.M12) / det;
                }
                topLeft = World(topLeft);
                topRight = World(topRight);
                bottomRight = World(bottomRight);
                bottomLeft = World(bottomLeft);
            }

            PrepareQuad();
            _runs[_runCount - 1].Composite = layer;
            Color mask = Color.White * layer.Opacity;
            Gradient g = new(Vector2.Zero, mask, Vector2.Zero, mask, Gradient.Shape.None);
            VertexShape v = new(topLeft, Vector2.Zero, VertexShape.Shape.Texture, g, g, 0f, 1f);
            layer.Quad = _vertexCount;
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, Vector2.Zero);
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, Vector2.Zero);
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, Vector2.Zero);
            _vertexCount += 4;
            _indexCount += 6;
            // Whatever draws next is outside the layer's run.
            _clipsChanged = true;
            return true;
        }

        // Picks the targets for every layer this flush draws, points the layers' quads at them,
        // and adds the quad the blur passes draw with. All of that has to happen before the vertices
        // upload. True when there's a layer to draw.
        private bool PlanLayers() {
            bool any = false;
            foreach (Layer layer in _layers) {
                if (!layer.Drawn) continue;
                any = true;
                Rectangle region = layer.Region;
                if (layer.Targets.Count == 0) layer.Targets.Add(Rent(region.Width, region.Height));
                int scale = 1;
                while (scale < layer.Scale) {
                    scale *= Math.Min(layer.Scale / scale, 4);
                    if (!layer.Done) layer.Targets.Add(Rent(region.Width / scale, region.Height / scale));
                }
                if (layer.Sigma > 0f && !layer.Done) layer.Ping = Rent(region.Width / scale, region.Height / scale);

                RenderTarget2D finished = layer.Targets[^1];
                float u = region.Width / scale / (float)finished.Width;
                float v = region.Height / scale / (float)finished.Height;
                if (layer.Quad >= 0) {
                    SetTexCoord(layer.Quad + 1, u, 0f);
                    SetTexCoord(layer.Quad + 2, u, v);
                    SetTexCoord(layer.Quad + 3, 0f, v);
                }

                // Layers draw in this order, so once this one is done, whatever it used on the
                // way and the layers it took in are free for the ones after it.
                for (int i = 0; i < layer.Targets.Count - 1; i++) Return(layer.Targets[i]);
                if (layer.Ping != null) Return(layer.Ping);
                foreach (Layer inner in _layers) {
                    if (inner == layer) break;
                    if (inner.Parent == layer && inner.Targets.Count > 0) Return(inner.Targets[^1]);
                }
            }
            // One that's still open draws what it has so far and keeps its target for the rest.
            // Nothing says yet how far it will reach, so it takes the whole screen.
            foreach (Layer layer in _openLayers) {
                if (layer.PassThrough || !layer.Drawn || !HasRuns(layer, _runCount)) continue;
                any = true;
                if (layer.Targets.Count == 0) {
                    layer.Region = ScreenRegion(layer, new Vector2(float.NegativeInfinity), new Vector2(float.PositiveInfinity));
                    // The mask has to cover all of what it cuts, or it leaves some of it.
                    if (layer.Mask != null && layer.Mask.Blend == _cutInside) layer.Region = Rectangle.Intersect(layer.Region, layer.Mask.Region);
                    if (layer.Region.Width <= 0 || layer.Region.Height <= 0) {
                        layer.Opacity = 0f;
                        continue;
                    }
                    layer.Targets.Add(Rent(layer.Region.Width, layer.Region.Height));
                }
            }
            if (!any) return false;

            _keptBindings = _graphicsDevice.GetRenderTargets();
            if (_keptBindings.Length == 1 && _keptBindings[0].RenderTarget is RenderTarget2D { RenderTargetUsage: RenderTargetUsage.DiscardContents } bound) {
                _keptCopy = Rent(bound.Width, bound.Height, bound.Format);
            }

            EnsureSizeOrDouble(ref _vertices, _vertexCount + 4);
            _indicesChanged = EnsureSizeOrDouble(ref _indices, _indexCount + 6) || _indicesChanged;
            _vertices[_vertexCount + 0] = PassCorner(-1f, 1f);
            _vertices[_vertexCount + 1] = PassCorner(1f, 1f);
            _vertices[_vertexCount + 2] = PassCorner(1f, -1f);
            _vertices[_vertexCount + 3] = PassCorner(-1f, -1f);
            return true;

            static VertexShape PassCorner(float x, float y) => new() {
                Position = new Vector2(x, y),
                TextureCoordinate = new Vector4((x + 1f) * 0.5f, (1f - y) * 0.5f, 0f, 0f),
            };
        }
        private void SetTexCoord(int vertex, float u, float v) {
            _vertices[vertex].TextureCoordinate.X = u;
            _vertices[vertex].TextureCoordinate.Y = v;
        }
        private bool HasRuns(Layer layer, int endRun) {
            for (int r = layer.FirstRun; r < endRun; r++) {
                if (_runs[r].Layer == layer) return true;
            }
            return false;
        }

        // Draws every layer into its targets, the inner ones first since the outer ones take them
        // in, then goes back to what was bound. One trip away covers all of them, because going
        // back can cost what was already there.
        private void DrawLayers() {
            Viewport viewport = _graphicsDevice.Viewport;
            Rectangle scissor = _graphicsDevice.ScissorRectangle;
            var kept = _keptCopy != null ? (RenderTarget2D)_keptBindings[0].RenderTarget : null;
            if (kept != null) {
                BindLayer(_keptCopy!, kept.Width, kept.Height, true);
                CopyPass(kept, 1f, 1f);
            }

            foreach (Layer layer in _layers) {
                if (!layer.Drawn || layer.Done) continue;
                DrawLayer(layer, layer.EndRun);
                if (layer.Sigma > 0f) BlurLayer(layer);
            }
            foreach (Layer layer in _openLayers) {
                if (layer.PassThrough || !layer.Drawn || !HasRuns(layer, _runCount)) continue;
                DrawLayer(layer, _runCount);
                layer.Started = true;
            }

            _graphicsDevice.Textures[0] = null;
            if (_keptBindings.Length > 0) {
                _graphicsDevice.SetRenderTargets(_keptBindings);
            } else {
                // The device clears the back buffer on the way back to it unless it's told to
                // keep it.
                PresentationParameters parameters = _graphicsDevice.PresentationParameters;
                RenderTargetUsage usage = parameters.RenderTargetUsage;
                parameters.RenderTargetUsage = RenderTargetUsage.PreserveContents;
                try {
                    _graphicsDevice.SetRenderTarget(null);
                } finally {
                    parameters.RenderTargetUsage = usage;
                }
            }
            if (kept != null) CopyPass(_keptCopy!, kept.Width / (float)_keptCopy!.Width, kept.Height / (float)_keptCopy.Height);
            _graphicsDevice.Viewport = viewport;
            _graphicsDevice.ScissorRectangle = scissor;
            _keptBindings = [];
        }

        private void DrawLayer(Layer layer, int endRun) {
            BindLayer(layer.Targets[0], layer.Region.Width, layer.Region.Height, !layer.Started);
            DrawRuns(layer, layer.FirstRun, endRun);
        }

        private void BindLayer(RenderTarget2D target, int width, int height, bool clear) {
            // It may still be bound to read from.
            _graphicsDevice.Textures[0] = null;
            _graphicsDevice.SetRenderTarget(target);
            // All of it, since a blur reads past the edge of the part that's in use.
            if (clear) _graphicsDevice.Clear(Color.Transparent);
            _graphicsDevice.Viewport = new Viewport(0, 0, width, height);
        }

        // Shrinks a layer until the blur's taps can cover it, then blurs across and down.
        private void BlurLayer(Layer layer) {
            int width = layer.Region.Width;
            int height = layer.Region.Height;
            RenderTarget2D from = layer.Targets[0];
            for (int i = 1; i < layer.Targets.Count; i++) {
                RenderTarget2D to = layer.Targets[i];
                int shrink = Math.Min(layer.Scale / (layer.Region.Width / width), 4);
                Array.Clear(_taps);
                if (shrink == 4) {
                    // Four bilinear reads average the sixteen texels under one.
                    var texel = new Vector2(1f / from.Width, 1f / from.Height);
                    _taps[1] = new Vector4(texel.X, texel.Y, 0.25f, 0f);
                    _taps[2] = new Vector4(texel.X, -texel.Y, 0.25f, 0f);
                } else {
                    _taps[0].Z = 1f;
                }
                BindLayer(to, width / shrink, height / shrink, true);
                Pass(from, width / (float)from.Width, height / (float)from.Height, SamplerState.LinearClamp);
                width /= shrink;
                height /= shrink;
                from = to;
            }

            // Shrinking and stretching back both blur a little already. Taking that off is what
            // keeps a blur that grows from jumping when the size it runs at changes.
            float scale = layer.Scale;
            float sigma = MathF.Sqrt(layer.Sigma * layer.Sigma - (scale * scale - 1f) * 0.25f) / scale;
            RenderTarget2D ping = layer.Ping!;
            BindLayer(ping, width, height, true);
            GaussianTaps(sigma, new Vector2(1f / from.Width, 0f));
            Pass(from, width / (float)from.Width, height / (float)from.Height, SamplerState.LinearClamp);
            BindLayer(from, width, height, true);
            GaussianTaps(sigma, new Vector2(0f, 1f / ping.Height));
            Pass(ping, width / (float)ping.Width, height / (float)ping.Height, SamplerState.LinearClamp);
        }

        // Each tap past the first sits between two texels, where a bilinear read weighs both.
        private void GaussianTaps(float sigma, Vector2 texel) {
            float falloff = -0.5f / (sigma * sigma);
            float total = 1f;
            _taps[0] = new Vector4(0f, 0f, 1f, 0f);
            for (int i = 1; i < _layerTaps; i++) {
                int near = i * 2 - 1;
                float a = MathF.Exp(near * near * falloff);
                float b = MathF.Exp((near + 1) * (near + 1) * falloff);
                float weight = a + b;
                _taps[i] = new Vector4(texel * (near + (weight > 0f ? b / weight : 0f)), weight, 0f);
                total += weight * 2f;
            }
            for (int i = 0; i < _layerTaps; i++) _taps[i].Z /= total;
        }

        private void CopyPass(RenderTarget2D from, float u, float v) {
            Array.Clear(_taps);
            _taps[0].Z = 1f;
            Pass(from, u, v, SamplerState.PointClamp);
        }

        // Draws the part of a texture that's in use over the whole viewport, through the taps.
        private void Pass(RenderTarget2D from, float u, float v, SamplerState sampler) {
            if (_layerEffect == null) {
                _layerEffect = new Effect(_graphicsDevice, ShaderArchive.For(EmbeddedArchive(_graphicsDevice).Replace("apos-shapes", "apos-layers")).Read(0));
                _layerTexture = _layerEffect.Parameters["TextureTex"];
                _layerUvScale = _layerEffect.Parameters["uv_scale"];
                _layerTapsParameter = _layerEffect.Parameters["taps"];
            }
            _graphicsDevice.BlendState = BlendState.Opaque;
            _graphicsDevice.DepthStencilState = DepthStencilState.None;
            _graphicsDevice.RasterizerState = RasterizerState.CullNone;
            _graphicsDevice.SamplerStates[0] = sampler;
            _layerTexture?.SetValue(from);
            _layerUvScale.SetValue(new Vector2(u, v));
            _layerTapsParameter.SetValue(_taps);
            foreach (EffectPass pass in _layerEffect.CurrentTechnique.Passes) {
                pass.Apply();
                // DirectX 11 only knows the texture by its unit, like DrawRange's fallback.
                if (_layerTexture == null) _graphicsDevice.Textures[0] = from;
                _graphicsDevice.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, _indexCount, 2);
            }
        }

        // From the world, or from pixels for a layer's quad under perspective, to the target the
        // runs draw into.
        private Matrix TargetTransform(Layer? layer, bool pixels) {
            float width = _halfViewport.X * 2f;
            float height = _halfViewport.Y * 2f;
            Matrix m = pixels ? Matrix.CreateOrthographicOffCenter(0f, width, height, 0f, 0f, 1f) : _worldToClip;
            if (layer == null) return m;
            Rectangle r = layer.Region;
            Matrix crop = Matrix.Identity;
            crop.M11 = width / r.Width;
            crop.M22 = height / r.Height;
            crop.M41 = (width - 2f * r.X) / r.Width - 1f;
            crop.M42 = 1f - (height - 2f * r.Y) / r.Height;
            return m * crop;
        }

        // The layers this flush drew are done. One that's still open keeps its target, and its
        // runs start over with the batch's.
        private void FinishLayers() {
            foreach (Layer layer in _layers) {
                if (layer.Kind == LayerKind.Mask && !layer.Parent!.Closed) {
                    // What it cuts is still drawing, so the finished mask stays around for it.
                    layer.Done = true;
                    if (layer.Targets.Count > 1) layer.Targets.RemoveRange(0, layer.Targets.Count - 1);
                    layer.Ping = null;
                } else {
                    Recycle(layer);
                }
            }
            _layers.Clear();
            foreach (Layer layer in _openLayers) layer.FirstRun = 0;

            _keptCopy = null;
            if (_targets.Count == 0) return;
            _targetClock++;
            for (int i = _targets.Count - 1; i >= 0; i--) {
                Target target = _targets[i];
                target.Rented = false;
                foreach (Layer layer in _openLayers) target.Rented |= layer.Targets.Contains(target.Texture) || (layer.Mask?.Targets.Contains(target.Texture) ?? false);
                if (!target.Rented && _targetClock - target.LastUsed > _targetLifetime) {
                    target.Texture.Dispose();
                    _targets.RemoveAt(i);
                }
            }
        }
        private void Recycle(Layer layer) {
            layer.Parent = null;
            layer.Mask = null;
            layer.Quad = -1;
            layer.Done = layer.Measured = false;
            layer.Targets.Clear();
            layer.Ping = null;
            layer.Closed = layer.Visible = layer.Started = false;
            _layerPool.Push(layer);
        }

        // A free target at least this large. One far larger than asked for stays free, since
        // clearing it would cost more than the layer.
        private RenderTarget2D Rent(int width, int height, SurfaceFormat format = SurfaceFormat.Color) {
            width = Math.Max(width, 1);
            height = Math.Max(height, 1);
            int roomyWidth = Roomy(width);
            int roomyHeight = Roomy(height);
            Target? best = null;
            foreach (Target t in _targets) {
                if (t.Rented || t.Texture.IsDisposed || t.Texture.Format != format || t.Texture.Width < width || t.Texture.Height < height) continue;
                if ((long)t.Texture.Width * t.Texture.Height > 2L * roomyWidth * roomyHeight) continue;
                if (best == null || (long)t.Texture.Width * t.Texture.Height < (long)best.Texture.Width * best.Texture.Height) best = t;
            }
            if (best == null) {
                best = new Target(new RenderTarget2D(_graphicsDevice, roomyWidth, roomyHeight, false, format, DepthFormat.None, 0, RenderTargetUsage.PreserveContents));
                _targets.Add(best);
            }
            best.Rented = true;
            best.LastUsed = _targetClock;
            return best.Texture;
        }
        private void Return(RenderTarget2D texture) {
            foreach (Target t in _targets) {
                if (t.Texture == texture) t.Rented = false;
            }
        }
        // Up to a quarter more, so a layer that grows a little every frame doesn't need a new
        // target every frame.
        private static int Roomy(int size) {
            int step = Math.Max((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)size) / 8, 16);
            return (size + step - 1) / step * step;
        }

        private sealed class Target {
            public Target(RenderTarget2D texture) {
                Texture = texture;
            }
            public readonly RenderTarget2D Texture;
            public bool Rented;
            public int LastUsed;
        }

        private void DisposeLayers() {
            foreach (Target target in _targets) target.Texture.Dispose();
            _targets.Clear();
            _layerEffect?.Dispose();
        }

        // How many flushes a target goes unused before it's let go.
        private const int _targetLifetime = 240;
        private readonly List<Target> _targets = new();
        private int _targetClock;

        // The layers that are still open, outermost first, and the closed ones waiting on a flush
        // in the order they closed.
        private readonly List<Layer> _openLayers = new();
        private readonly List<Layer> _layers = new();
        private readonly Stack<Layer> _layerPool = new();
        // The layer draws land in, or null for the batch itself.
        private Layer? _layer;
        // The first of the clips that applies to draws. The ones before it apply to a layer.
        private int _clipFloor;
        // Keep what's under the mask, or what isn't, going by its alpha.
        private readonly BlendState _cutInside = CutState(Blend.SourceAlpha);
        private readonly BlendState _cutOutside = CutState(Blend.InverseSourceAlpha);
        private static BlendState CutState(Blend keep) => new() {
            ColorSourceBlend = Blend.Zero,
            AlphaSourceBlend = Blend.Zero,
            ColorDestinationBlend = keep,
            AlphaDestinationBlend = keep,
        };
        // Never disposed, since the device can still have one set after the batch is gone.
        private readonly Dictionary<BlendState, BlendState> _premultiplied = new();

        // What was bound before the layers, and a copy of what's in it when it would get lost.
        private RenderTargetBinding[] _keptBindings = [];
        private RenderTarget2D? _keptCopy;

        // Loads with the first blur.
        private Effect? _layerEffect;
        private EffectParameter? _layerTexture;
        private EffectParameter _layerUvScale = null!;
        private EffectParameter _layerTapsParameter = null!;
        private readonly Vector4[] _taps = new Vector4[_layerTaps];
    }
}
