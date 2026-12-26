using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;
using MonoGame.Extended;

namespace Apos.Shapes {
    /// <summary>
    /// Draws anti-aliased shapes, text and textures on the GPU. Shapes come from signed distance
    /// fields, so they stay crisp at any zoom and cost one quad each no matter how round they are.
    /// Draw between <see cref="Begin"/> and <see cref="End"/>, the way a SpriteBatch works. Shapes,
    /// text and textures can be interleaved in any order and still render as one batch.
    /// Every shape comes in three flavors: <c>Fill</c> for the inside, <c>Border</c> for the
    /// outline, and <c>Draw</c> for both at once with a color each. Anywhere one takes a Color it
    /// also takes a <see cref="Gradient"/>.
    /// This needs the <c>HiDef</c> profile, or <c>FL10_0</c> on KNI.
    /// </summary>
    public partial class ShapeBatch : IDisposable {
        /// <param name="graphicsDevice">The device to draw with.</param>
        /// <param name="effect">
        /// A replacement for the built-in shader. Leave it null, which loads the one embedded in
        /// this assembly for the running backend. A replacement with only some of the built-in
        /// shader's techniques draws each shape with the smallest one that covers it.
        /// </param>
        /// <param name="warmup">
        /// Runs <see cref="Warmup"/> so the driver compiles the shader as early as possible. You
        /// can pass false if something is already on screen when the batch gets built, since the
        /// warmup can clear it.
        /// </param>
        public ShapeBatch(GraphicsDevice graphicsDevice, Effect? effect = null, bool warmup = true) : this(graphicsDevice, effect, warmup ? ShapeFeatures.None : null) { }

        /// <summary>
        /// Creates a batch and warms up the version of the shader your game draws with, instead of
        /// the smallest one. That's one compile rather than two when most of what you draw needs
        /// the same features.
        /// </summary>
        /// <param name="graphicsDevice">The device to draw with.</param>
        /// <param name="warmup">The features your game draws together. See <see cref="Warmup"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="warmup"/> isn't a mix of <see cref="ShapeFeatures"/> values.</exception>
        public ShapeBatch(GraphicsDevice graphicsDevice, ShapeFeatures warmup) : this(graphicsDevice, null, warmup) { }

        private ShapeBatch(GraphicsDevice graphicsDevice, Effect? effect, ShapeFeatures? warmup) {
            if (warmup is { } asked) CheckFeatures(asked, nameof(warmup));
            _graphicsDevice = graphicsDevice;

            _ownsEffect = effect == null;
            _compiled = effect == null ? _builtInCompiled : new bool[FeatureSets];
            if (effect != null) {
                _effect = new ShaderEffect(effect);
                foreach (EffectTechnique technique in effect.Techniques) {
                    if (TechniqueFeatures(technique.Name) is int features) {
                        _techniques[features] = technique;
                        _effects[features] = _effect;
                        _available[features] = true;
                        _anyAvailable = true;
                    }
                }
            } else {
                _archive = ShaderArchive.For(EmbeddedArchive(graphicsDevice));
                foreach (int name in _archive.Names) {
                    _available[name ^ InvertedFeatures] = true;
                    _anyAvailable = true;
                }
            }

            _vertices = new VertexShape[_initialVertices];
            _indices = new uint[_initialIndices];

            GenerateIndexArray();

            _vertexBuffer = new DynamicVertexBuffer(_graphicsDevice, typeof(VertexShape), _vertices.Length, BufferUsage.WriteOnly);

            _indexBuffer = new IndexBuffer(_graphicsDevice, IndexElementSize.ThirtyTwoBits, _indices.Length, BufferUsage.WriteOnly);
            _indexBuffer.SetData(_indices);

            _blueNoise = BlueNoise.CreateTexture(graphicsDevice);
            _placeholder = new Texture2D(graphicsDevice, 1, 1);

            if (warmup is { } wanted) {
                // A version another batch compiled doesn't need the present, and neither does a
                // replacement shader past the first batch. Both still draw, since each batch has
                // its own Effect that links on its own.
                int ready = Smallest((int)wanted, _compiled);
                if (ready >= 0) {
                    WarmupDraw((ShapeFeatures)ready);
                } else if (_warmed && effect != null) {
                    WarmupDraw(wanted);
                } else {
                    Warmup(wanted);
                }
            }
        }

        // Draws one throwaway frame so the driver compiles the shader here. It takes a real
        // draw call: applying the pass doesn't bring the compile forward.
        private void WarmupDraw(ShapeFeatures features = ShapeFeatures.None) {
            Viewport viewport = _graphicsDevice.Viewport;
            if (viewport.Width <= 0 || viewport.Height <= 0) return;

            // Begin and End leave these set, so put back what the caller had.
            BlendState blendState = _graphicsDevice.BlendState;
            SamplerState samplerState = _graphicsDevice.SamplerStates[0];
            DepthStencilState depthStencilState = _graphicsDevice.DepthStencilState;
            RasterizerState rasterizerState = _graphicsDevice.RasterizerState;

            foreach (int together in Coverable((int)features)) {
                _warmupFeatures = together;
                try {
                    Begin();
                    FillCircle(new Vector2(-8f, -8f), 1f, Color.White); // Outside the viewport, so it writes no pixels.
                    End();
                } finally {
                    _warmupFeatures = 0;
                }
            }

            _graphicsDevice.BlendState = blendState;
            _graphicsDevice.SamplerStates[0] = samplerState;
            _graphicsDevice.DepthStencilState = depthStencilState;
            _graphicsDevice.RasterizerState = rasterizerState;
        }

        /// <summary>
        /// Draws one throwaway frame so the driver compiles the shader as early as possible
        /// instead of during the first frame that draws a shape.
        /// </summary>
        /// <remarks>
        /// The shader comes in smaller versions that are faster to compile, each with some of the
        /// <see cref="ShapeFeatures"/>, and each one compiles the first time something draws with
        /// it. Pass every feature the game draws in the same batch: a batch with dashes and text
        /// in it draws with a version that has both. Once a version has compiled, a batch that
        /// needs less draws with it rather than waiting on a smaller one. When no version has all
        /// of them, this compiles the ones a batch with them in it can draw with.
        ///
        /// The constructor warms up the version with none of them by default. A driver can leave
        /// part of the compile for the next present, so when the draw was slow enough to have
        /// compiled something, this also clears to black and presents. The screen should be blank
        /// for that. Does nothing while a render target is bound, since the present isn't ours.
        /// </remarks>
        /// <param name="features">The features to compile the shader with.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="features"/> isn't a mix of <see cref="ShapeFeatures"/> values.</exception>
        /// <exception cref="InvalidOperationException">Called between <see cref="Begin"/> and <see cref="End"/>, or the shader can't draw one of the features.</exception>
        public void Warmup(ShapeFeatures features = ShapeFeatures.None) {
            CheckFeatures(features, nameof(features));
            if (_graphicsDevice.GetRenderTargets().Length > 0) return;

            long start = Stopwatch.GetTimestamp();
            WarmupDraw(features);
            _warmed = true;

            // A quick draw came out of the driver's cache and left nothing behind, so the present
            // would only wait on vsync.
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < _warmDrawMilliseconds) return;

            // Cleared first so the present shows black instead of an unwritten backbuffer.
            _graphicsDevice.Clear(Color.Black);
            _graphicsDevice.Present();
        }

        private static void CheckFeatures(ShapeFeatures features, string name) {
            if ((features & ~ShapeFeatures.All) != 0) throw new ArgumentOutOfRangeException(name);
        }

        /// <summary>
        /// The shader ships inside the assembly now, so the ContentManager goes unused.
        /// </summary>
        /// <param name="graphicsDevice">The device to draw with.</param>
        /// <param name="content">Ignored.</param>
        /// <param name="effect">A replacement for the built-in shader, or null for the embedded one.</param>
        [Obsolete("ShapeBatch no longer needs a ContentManager. Use ShapeBatch(GraphicsDevice, Effect?) instead.")]
        public ShapeBatch(GraphicsDevice graphicsDevice, ContentManager content, Effect? effect = null) : this(graphicsDevice, effect) { }

        /// <summary>
        /// The embedded resource with the versions of the built-in shader for the running backend.
        /// </summary>
        private static string EmbeddedArchive(GraphicsDevice graphicsDevice) {
#if KNI
            // The knifx versions cover KNI's GL family (desktop GL, GLES, WebGL); the DirectX backends load standard MGFX instead.
            GraphicsBackend backend = graphicsDevice.Adapter.Backend;
            return backend == GraphicsBackend.DirectX11 || backend == GraphicsBackend.DirectX12
                ? "Apos.Shapes.apos-shapes.kni.dx11.pack"
                : "Apos.Shapes.apos-shapes.knifx.pack";
#elif FNA
            return "Apos.Shapes.apos-shapes.fna.pack";
#else
            return GetActiveProfile() switch {
                0 => "Apos.Shapes.apos-shapes.ogl.pack",
                2 => "Apos.Shapes.apos-shapes.dx12.pack",
                80 => "Apos.Shapes.apos-shapes.vk.pack",
                _ => "Apos.Shapes.apos-shapes.dx11.pack",
            };
#endif
        }

        // The effect that draws a version of the shader, by its features. Each version of the
        // built-in shader is an effect of its own that loads the first time it draws, since some
        // backends create every shader in an effect as soon as it loads.
        private ShaderEffect EffectFor(int features) {
            if (features < 0) return _effect!;
            ShaderEffect? effect = _effects[features];
            if (effect == null) {
                int name = features ^ InvertedFeatures;
                var loaded = new Effect(_graphicsDevice, _archive!.Read(name));
                effect = _effects[features] = new ShaderEffect(loaded);
                _techniques[features] = loaded.Techniques["Shapes" + name];
            }
            return effect;
        }

        // The features of a technique named after them, or null for one that isn't. The name
        // carries ellipses and paths, clips and ramps inverted, which keeps a shader from before
        // they were features meaning what it did: its Shapes0 to Shapes15 all have them.
        private static int? TechniqueFeatures(string name) {
            if (!name.StartsWith("Shapes", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) || n >= FeatureSets) return null;
            return n ^ InvertedFeatures;
        }

#if !KNI && !FNA
        [System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicProperties, "Microsoft.Xna.Framework.Graphics.Shader", "MonoGame.Framework")]
        private static int GetActiveProfile() {
            // MonoGame.Framework has the same assembly name for every platform, so ask
            // Shader.Profile (on an internal class) which bytecode the runtime expects.
            // The value doubles as the mgfx header profile byte: 0 = OpenGL, 1 = DirectX 11,
            // 2 = DirectX 12, 80 = Vulkan. Public on the Native platform, so search both. The
            // attribute keeps the trimmer from removing it in a trimmed build, like an Android
            // release.
            var shader = typeof(Effect).Assembly.GetType("Microsoft.Xna.Framework.Graphics.Shader");
            var profile = shader?.GetProperty("Profile", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (profile?.GetValue(null) is int p) {
                return p;
            }
            // Only the DesktopGL assembly bundles the SDL bindings.
            return typeof(Effect).Assembly.GetType("Sdl") != null ? 0 : 1;
        }
#endif

        /// <summary>The device this batch draws with.</summary>
        public GraphicsDevice GraphicsDevice => _graphicsDevice;

        /// <summary>
        /// Color space that gradient and border colors are interpolated in. Defaults to Oklab. Captured per shape
        /// at draw time so it can change mid batch without breaking it. Text blends in it like every other shape;
        /// a texture mask is always a raw RGBA multiply.
        /// </summary>
        public ColorSpace ColorSpace { get; set; } = ColorSpace.Oklab;

        /// <summary>
        /// Strength of the screen-space dither that hides gradient color banding on 8-bit render
        /// targets, in 8-bit color steps of peak-to-peak noise. The default of 1 covers exactly the
        /// quantization interval, which removes banding while staying imperceptible. Set 0 to disable,
        /// or higher when rendering to a target that gets posterized further downstream.
        /// </summary>
        public float DitherStrength { get; set; } = 1f;

        /// <summary>
        /// Noise pattern behind the banding dither. Same GPU cost either way; see the enum for
        /// the quality trade-off.
        /// </summary>
        public DitherNoise DitherNoiseSource { get; set; } = DitherNoise.BlueNoise;

        /// <summary>
        /// Where the anti-aliasing band sits against a shape's edge. Defaults to
        /// <see cref="AAStyle.Outside"/>, which is what every version before this one drew and
        /// which keeps the color asked for. <see cref="AAStyle.Centered"/> keeps the size asked
        /// for instead, making a shape cover exactly the pixels it asks for; pass an aaSize of 1
        /// with it to keep whole pixels whole. Captured per shape at draw time, so it can change
        /// mid batch without breaking it.
        /// </summary>
        public AAStyle AAStyle { get; set; } = AAStyle.Outside;

        /// <summary>
        /// Every feature this batch has drawn with so far, so you don't have to guess what to warm
        /// up. Print it after playing through your game, and pass what it says to the constructor
        /// or to <see cref="Warmup"/>.
        /// </summary>
        /// <remarks>
        /// It only grows, and it updates when shapes reach the screen, so read it after
        /// <see cref="End"/>. A warmup doesn't count. Stays at <see cref="ShapeFeatures.None"/>
        /// with a replacement shader that has no versions to pick from.
        /// </remarks>
        public ShapeFeatures UsedFeatures { get; private set; }

        /// <summary>
        /// Starts a batch. Draw calls only work between this and <see cref="End"/>.
        /// The view matrix is where a camera goes, and shapes stay crisp under it because they are
        /// rasterized at the size they end up on screen rather than scaled up.
        /// </summary>
        /// <param name="view">Camera transform. Defaults to identity.</param>
        /// <param name="projection">Defaults to an orthographic projection over the current viewport, with y pointing down.</param>
        /// <param name="blendState">
        /// Defaults to <see cref="BlendState.AlphaBlend"/>. Colors are not premultiplied, but textures
        /// have to be, whichever state you pass.
        /// </param>
        /// <param name="samplerState">Defaults to <see cref="SamplerState.LinearClamp"/>. Only textures and text read it.</param>
        /// <param name="depthStencilState">Defaults to <see cref="DepthStencilState.None"/>.</param>
        /// <param name="rasterizerState">Defaults to <see cref="RasterizerState.CullCounterClockwise"/>.</param>
        /// <exception cref="InvalidOperationException"><see cref="End"/> hasn't been called since the last Begin.</exception>
        public void Begin(Matrix? view = null, Matrix? projection = null, BlendState? blendState = null, SamplerState? samplerState = null, DepthStencilState? depthStencilState = null, RasterizerState? rasterizerState = null) {
            if (_beginCalled) {
                throw new InvalidOperationException("Begin cannot be called again until End has been successfully called.");
            }
            _beginCalled = true;
            _pathOpen = false; // Recover from a path a failed frame left unfinished.

            if (view != null) {
                _view = view.Value;
            } else {
                _view = Matrix.Identity;
            }

            Viewport viewport = _graphicsDevice.Viewport;
            if (projection != null) {
                _projection = projection.Value;
            } else {
                _projection = Matrix.CreateOrthographicOffCenter(0, viewport.Width, viewport.Height, 0, 0, 1);
            }

            // Shapes live on the z = 0 plane, so the world→screen mapping only keeps a
            // perspective term when x or y feeds into clip w. Affine projections have one
            // pixel size everywhere; perspective ones resample it per draw call.
            _worldToClip = _view * _projection;
            _halfViewport = new Vector2(viewport.Width * 0.5f, viewport.Height * 0.5f);
            _isPerspective = _worldToClip.M14 != 0f || _worldToClip.M24 != 0f;
            _pixelSize = PixelSizeAt(Vector2.Zero);

            _blendState = blendState != null ? Premultiplied(blendState) : BlendState.AlphaBlend;
            _samplerState = samplerState ?? SamplerState.LinearClamp;
            _depthStencilState = depthStencilState ?? DepthStencilState.None;
            _rasterizerState = rasterizerState ?? RasterizerState.CullCounterClockwise;
        }
        /// <summary>Draws a circle with both a fill and a border.</summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="radius">Radius of the circle in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians. A circle only turns its gradient and its dashes.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawCircle(Vector2 center, float radius, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            UpdatePixelSize(center, radius);
            float aaOffset = AaOffset(aaSize);

            if (dash.IsEnabled && thickness > 0f) {
                // A regular polygon rounded all the way to its edges' midpoints, so its pieces
                // are all corner and no edge. Eight of them keep what the miters reach past a
                // large circle small. The pattern starts on the last split, which goes on the
                // +x axis whatever the count, so changing it moves no dash.
                int sides = radius > 64f * _pixelSize ? 8 : 4;
                Span<Vector2> outline = stackalloc Vector2[sides];
                Span<Vector2> splits = stackalloc Vector2[sides];
                Span<float> radii = stackalloc float[sides];
                RegularOutline(radius, MathF.Tau / sides, outline, splits);
                radii.Fill(radius);
                Gradient wf = fill;
                Gradient wb = border;
                GradientToWorld(ref wf, ref wb, center, Vector2.Zero, rotation);
                if (EmitDashedOutline(center, rotation, outline, radii, splits, Vector2.Zero, wf, wb, thickness, aaOffset, aaSize, dash)) return;
            }

            if (Hollows(fill, thickness, out bool interior)) {
                float holeRadius = radius - thickness - aaOffset - _pixelSize;
                if (holeRadius > _hollowMinHolePixels * _pixelSize) {
                    GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);
                    EmitHollowAnnulus(center, rotation, Vector2.Zero, 0f, MathF.PI, new Vector2(holeRadius), new Vector2(radius + aaOffset + _pixelSize), true, VertexShape.Shape.Circle, fill, border, thickness, radius, 1f, aaSize, 0f, 0f, 0f, 0f, 0f, interior: interior);
                    return;
                }
            }

            PrepareQuad(fill, border);

            float radius1 = radius + aaOffset; // Account for AA.

            var topLeft = center + new Vector2(-radius1);
            var topRight = center + new Vector2(radius1, -radius1);
            var bottomRight = center + new Vector2(radius1);
            var bottomLeft = center + new Vector2(-radius1, radius1);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);

            VertexShape v = new(topLeft, new Vector2(-radius1, -radius1), VertexShape.Shape.Circle, fill, border, thickness, radius, aaSize: Aa(aaSize), colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(radius1, -radius1));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(radius1, radius1));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-radius1, radius1));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills a circle, with no border.</summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="radius">Radius of the circle in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rotation">Angle in radians. A circle only turns its gradient.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillCircle(Vector2 center, float radius, Gradient g, float rotation = 0f, float aaSize = 1.5f) {
            DrawCircle(center, radius, g, g, 0f, rotation, aaSize);
        }
        /// <summary>Outlines a circle, with nothing inside it.</summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="radius">Radius of the circle in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians. A circle only turns its gradient and its dashes.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderCircle(Vector2 center, float radius, Gradient g, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawCircle(center, radius, Color.Transparent, g, thickness, rotation, aaSize, dash);
        }

        /// <summary>Draws a rectangle with both a fill and a border.</summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="cornerRadii">
        /// Corner radius per corner, clamped to half the smaller side. A single float converts, so
        /// one number rounds all four.
        /// </param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawRectangle(Vector2 xy, Vector2 size, Gradient fill, Gradient border, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            float maxR = MathF.Min(size.X, size.Y) / 2f;
            float rTL = MathHelper.Clamp(cornerRadii.TopLeft,     0f, maxR);
            float rTR = MathHelper.Clamp(cornerRadii.TopRight,    0f, maxR);
            float rBR = MathHelper.Clamp(cornerRadii.BottomRight, 0f, maxR);
            float rBL = MathHelper.Clamp(cornerRadii.BottomLeft,  0f, maxR);

            UpdatePixelSize(xy + size / 2f, (size / 2f).Length());
            float aaOffset = AaOffset(aaSize);
            Vector2 xy1 = xy - new Vector2(aaOffset); // Account for AA.
            Vector2 size1 = size + new Vector2(aaOffset * 2f); // Account for AA.
            Vector2 half = size / 2f;
            Vector2 half1 = half + new Vector2(aaOffset); // Account for AA.

            var topLeft = xy1;
            var topRight = xy1 + new Vector2(size1.X, 0);
            var bottomRight = xy1 + size1;
            var bottomLeft = xy1 + new Vector2(0, size1.Y);

            Vector2 center = xy1 + half1;
            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, xy + half, -half, rotation);

            if (dash.IsEnabled && thickness > 0f) {
                // Every split runs through the center, which is where the four pieces meet.
                ReadOnlySpan<Vector2> outline = stackalloc Vector2[] { new(half.X, -half.Y), half, new(-half.X, half.Y), -half };
                ReadOnlySpan<float> radii = stackalloc float[] { rTR, rBR, rBL, rTL };
                ReadOnlySpan<Vector2> splits = stackalloc Vector2[] { new(half.X, 0f), new(0f, half.Y), new(-half.X, 0f), new(0f, -half.Y) };
                if (EmitDashedOutline(center, rotation, outline, radii, splits, Vector2.Zero, fill, border, thickness, aaOffset, aaSize, dash)) return;
            }

            float a = rTR;
            float b = rBR;
            float c = rTL;
            float d = rBL;

            if (Hollows(fill, thickness, out bool interior)) {
                // Whether the hole pays for its quads is judged on the box inside every corner,
                // which keeps a small rectangle on its one quad.
                float depth = thickness + aaOffset + _pixelSize;
                float maxCorner = MathF.Max(MathF.Max(rTL, rTR), MathF.Max(rBR, rBL));
                Vector2 hole = new(half.X - depth - maxCorner, half.Y - depth - maxCorner);
                float minHole = _hollowMinHolePixels * _pixelSize;
                if (hole.X > 4f * _pixelSize && hole.Y > 4f * _pixelSize && hole.X * hole.Y > minHole * minHole) {
                    // The hole follows each corner's inner side. Where a corner rounds wider than
                    // the band is deep, that side is an arc, and once the arc is worth a vertex
                    // the hole takes both its ends and its middle, whose chords stay inside it;
                    // otherwise it takes the arc's center. The outer ring repeats its corner to
                    // match, which leaves the quads over the arc as triangles.
                    Span<Vector2> outerCorners = stackalloc Vector2[12];
                    Span<Vector2> innerCorners = stackalloc Vector2[12];
                    ReadOnlySpan<float> radii = stackalloc float[] { rTL, rTR, rBR, rBL };
                    int count = 0;
                    for (int k = 0; k < 4; k++) {
                        // Clockwise on screen from the top left, each corner entered along the
                        // edge before it.
                        Vector2 sgn = k switch { 0 => new(-1f, -1f), 1 => new(1f, -1f), 2 => new(1f, 1f), _ => new(-1f, 1f) };
                        float r = MathF.Max(radii[k], depth);
                        Vector2 arc = half * sgn - sgn * r;
                        float reach = r - depth;
                        if (reach > _hollowArcPixels * _pixelSize) {
                            Vector2 inDir = k % 2 == 0 ? new Vector2(sgn.X, 0f) : new Vector2(0f, sgn.Y);
                            Vector2 outDir = k % 2 == 0 ? new Vector2(0f, sgn.Y) : new Vector2(sgn.X, 0f);
                            innerCorners[count] = arc + inDir * reach;
                            innerCorners[count + 1] = arc + sgn * (reach * 0.70710678f);
                            innerCorners[count + 2] = arc + outDir * reach;
                            outerCorners[count] = outerCorners[count + 1] = outerCorners[count + 2] = half1 * sgn;
                            count += 3;
                        } else {
                            innerCorners[count] = arc;
                            outerCorners[count] = half1 * sgn;
                            count++;
                        }
                    }
                    EmitHollowFrame(center, rotation, outerCorners[..count], innerCorners[..count], VertexShape.Shape.Rectangle, fill, border, thickness, half.X, half.Y, aaSize, 0f, a, b, c, d);
                    if (interior) EmitInterior(center, rotation, innerCorners[..count], fill, aaSize);
                    return;
                }
            }

            VertexShape v = new(topLeft, new Vector2(-half1.X, -half1.Y), VertexShape.Shape.Rectangle, fill, border, thickness, half.X, half.Y, aaSize: Aa(aaSize), rounded: 0f, a: a, b: b, c: c, d: d, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(half1.X, -half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(half1.X, half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-half1.X, half1.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Draws a rectangle with both a fill and a border.</summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="cornerRadii">
        /// Corner radius per corner, clamped to half the smaller side. A single float converts, so
        /// one number rounds all four.
        /// </param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawRectangle(RectangleF rect, Gradient fill, Gradient border, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawRectangle(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), fill, border, thickness, cornerRadii, rotation, aaSize, dash);
        }
        /// <summary>Fills a rectangle, with no border.</summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillRectangle(Vector2 xy, Vector2 size, Gradient g, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f) {
            DrawRectangle(xy, size, g, g, 0f, cornerRadii, rotation, aaSize);
        }
        /// <summary>Fills a rectangle, with no border.</summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillRectangle(RectangleF rect, Gradient g, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f) {
            FillRectangle(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), g, cornerRadii, rotation, aaSize);
        }
        /// <summary>Outlines a rectangle, with nothing inside it.</summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderRectangle(Vector2 xy, Vector2 size, Gradient g, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawRectangle(xy, size, Color.Transparent, g, thickness, cornerRadii, rotation, aaSize, dash);
        }
        /// <summary>Outlines a rectangle, with nothing inside it.</summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderRectangle(RectangleF rect, Gradient g, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            BorderRectangle(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), g, thickness, cornerRadii, rotation, aaSize, dash);
        }

        /// <summary>
        /// Draws a rectangle filled with a texture, with a border. The texture stretches over the
        /// rectangle and turns with it.
        /// </summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="texture">The texture to fill with. A different texture than the last draw costs a draw call.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge, over the texture.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="source">The part of the texture to read, in pixels. Null reads all of it.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA. Null leaves it alone.</param>
        public void DrawRectangle(Vector2 xy, Vector2 size, Texture2D texture, Gradient border, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, RectangleF? source = null, Color? mask = null) {
            Color m = mask ?? Color.White;
            Gradient fill = new(Vector2.Zero, m, Vector2.Zero, m, Gradient.TextureFill);
            // Ramps pin before the texture is seated, so the pin inside DrawRectangle can't flush it away.
            PrepareQuad(fill, border);
            UseTexture(texture);
            int first = _vertexCount;
            DrawRectangle(xy, size, fill, border, thickness, cornerRadii, rotation, aaSize);
            MapTexture(first, texture, size, source, thickness <= 0f);
        }
        /// <summary>
        /// Draws a rectangle filled with a texture, with a border. The texture stretches over the
        /// rectangle and turns with it.
        /// </summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="texture">The texture to fill with. A different texture than the last draw costs a draw call.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge, over the texture.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="source">The part of the texture to read, in pixels. Null reads all of it.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA. Null leaves it alone.</param>
        public void DrawRectangle(RectangleF rect, Texture2D texture, Gradient border, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, RectangleF? source = null, Color? mask = null) {
            DrawRectangle(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), texture, border, thickness, cornerRadii, rotation, aaSize, source, mask);
        }
        /// <summary>
        /// Fills a rectangle with a texture, with no border. The texture stretches over the
        /// rectangle and turns with it.
        /// </summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="texture">The texture to fill with. A different texture than the last draw costs a draw call.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="source">The part of the texture to read, in pixels. Null reads all of it.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA. Null leaves it alone.</param>
        public void FillRectangle(Vector2 xy, Vector2 size, Texture2D texture, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, RectangleF? source = null, Color? mask = null) {
            DrawRectangle(xy, size, texture, Color.Transparent, 0f, cornerRadii, rotation, aaSize, source, mask);
        }
        /// <summary>
        /// Fills a rectangle with a texture, with no border. The texture stretches over the
        /// rectangle and turns with it.
        /// </summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="texture">The texture to fill with. A different texture than the last draw costs a draw call.</param>
        /// <param name="cornerRadii">Corner radius per corner, clamped to half the smaller side. A single float rounds all four.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="source">The part of the texture to read, in pixels. Null reads all of it.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA. Null leaves it alone.</param>
        public void FillRectangle(RectangleF rect, Texture2D texture, CornerRadii cornerRadii = default, float rotation = 0f, float aaSize = 1.5f, RectangleF? source = null, Color? mask = null) {
            FillRectangle(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), texture, cornerRadii, rotation, aaSize, source, mask);
        }

        // Points the texture fill of the quads from first on at the source, through each vertex's
        // centered position in the rectangle. The clamp corners sit half a texel in, so the
        // antialiasing fringe past the edge doesn't read the neighbors in an atlas.
        private void MapTexture(int first, Texture2D texture, Vector2 size, RectangleF? source, bool borderIsFill) {
            RectangleF s = source ?? new RectangleF(0f, 0f, texture.Width, texture.Height);
            var texel = new Vector2(1f / texture.Width, 1f / texture.Height);
            var uv0 = new Vector2(s.X, s.Y) * texel;
            var uvSize = new Vector2(s.Width, s.Height) * texel;
            Vector2 lo = Vector2.Min(uv0, uv0 + uvSize) + texel * 0.5f;
            Vector2 hi = Vector2.Max(uv0, uv0 + uvSize) - texel * 0.5f;
            // A source under a texel across has no inside, so it reads its middle.
            if (lo.X > hi.X) lo.X = hi.X = uv0.X + uvSize.X * 0.5f;
            if (lo.Y > hi.Y) lo.Y = hi.Y = uv0.Y + uvSize.Y * 0.5f;
            var scale = new Vector2(size.X != 0f ? uvSize.X / size.X : 0f, size.Y != 0f ? uvSize.Y / size.Y : 0f);
            Vector2 center = uv0 + uvSize * 0.5f;
            for (int i = first; i < _vertexCount; i++) {
                ref VertexShape v = ref _vertices[i];
                Vector2 uv = center + new Vector2(v.TextureCoordinate.X, v.TextureCoordinate.Y) * scale;
                v.FillCoord = new Vector4(uv.X, uv.Y, hi.X, hi.Y);
                v.Meta3.X = lo.X;
                v.Meta3.Y = lo.Y;
                if (borderIsFill) {
                    // The border is the fill, which the shader only sees when every lane matches.
                    v.BorderCoord = v.FillCoord;
                    v.Meta3.Z = lo.X;
                    v.Meta3.W = lo.Y;
                }
            }
        }

        /// <summary>
        /// Draws a line with both a fill and a border. The end caps are rounded, and a line whose
        /// two points are the same draws as a circle. For a line through more than two points, use
        /// <see cref="DrawPath(ReadOnlySpan{Vector2}, float, Gradient, Gradient, float, PathJoin, PathCap, PathCap?, float, float, bool, DashStyle)"/>.
        /// </summary>
        /// <param name="a">Where the line starts.</param>
        /// <param name="b">Where the line ends.</param>
        /// <param name="radius">Half the line's thickness, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">
        /// Cuts the whole stroke into dashes along its length, so each dash keeps its own fill,
        /// border and caps.
        /// </param>
        public void DrawLine(Vector2 a, Vector2 b, float radius, Gradient fill, Gradient border, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            if (a == b) {
                DrawCircle(a, radius, fill, border, thickness, aaSize: aaSize);
                return;
            }

            UpdatePixelSize(a, b, radius);
            float aaOffset = AaOffset(aaSize);

            // One length for the whole call; Slide, Clockwise and CounterClockwise below each
            // measured or normalized the same vector again.
            float width = Vector2.Distance(a, b);
            Vector2 u = Vector2.Normalize(b - a);

            // The stroke itself is cut into dashes along the spine, so each dash keeps its own
            // fill and border. That also rules out the hollow mesh: dash faces cross the interior.
            ResolvedDash rd = dash.Resolve(width, closed: false);

            if (rd.TypeDigit == 0 && thickness > 0f && IsTransparent(fill)) {
                float holeRadius = radius - thickness - aaOffset - _pixelSize;
                if (holeRadius > _hollowMinHolePixels * _pixelSize) {
                    float length = width;
                    float lineRotation = MathF.Atan2(b.Y - a.Y, b.X - a.X);
                    GradientToWorld(ref fill, ref border, a, Vector2.Zero, lineRotation);

                    float outerRadius = radius + aaOffset + _pixelSize;
                    (float sinL, float cosL) = SinCos(lineRotation);
                    Vector2 dir = new(cosL, sinL);
                    Vector2 perp = new(-sinL, cosL);

                    // The third spare slot is the far end's half width, which only differs in
                    // FillLineBlurred.
                    EmitHollowQuad(a - perp * outerRadius, a + dir * length - perp * outerRadius, a + dir * length - perp * holeRadius, a - perp * holeRadius,
                        new Vector2(0f, -outerRadius), new Vector2(length, -outerRadius), new Vector2(length, -holeRadius), new Vector2(0f, -holeRadius),
                        VertexShape.Shape.Line, fill, border, thickness, radius, length, aaSize, radius, 0f, 0f, radius, 0f);
                    EmitHollowQuad(a + dir * length + perp * outerRadius, a + perp * outerRadius, a + perp * holeRadius, a + dir * length + perp * holeRadius,
                        new Vector2(length, outerRadius), new Vector2(0f, outerRadius), new Vector2(0f, holeRadius), new Vector2(length, holeRadius),
                        VertexShape.Shape.Line, fill, border, thickness, radius, length, aaSize, radius, 0f, 0f, radius, 0f);
                    EmitHollowAnnulus(a, lineRotation, Vector2.Zero, -MathF.PI * 0.5f, MathF.PI * 0.5f, new Vector2(holeRadius), new Vector2(outerRadius), false, VertexShape.Shape.Line, fill, border, thickness, radius, length, aaSize, radius, 0f, 0f, radius, 0f);
                    EmitHollowAnnulus(a, lineRotation, new Vector2(length, 0f), MathF.PI * 0.5f, MathF.PI * 0.5f, new Vector2(holeRadius), new Vector2(outerRadius), false, VertexShape.Shape.Line, fill, border, thickness, radius, length, aaSize, radius, 0f, 0f, radius, 0f);
                    return;
                }
            }

            PrepareQuad(fill, border);

            var radius1 = radius + aaOffset; // Account for AA.

            // The capsule's bounding box, pushed out past both caps and both walls. The two ends
            // and the four corners each take one direction, and the sign flips that used to come
            // out of Clockwise and CounterClockwise are exact, so the corners land bit for bit
            // where the six normalizations put them.
            Vector2 back = a - u * radius1;
            Vector2 front = b + u * radius1;
            Vector2 w = Vector2.Normalize(front - back);
            Vector2 nrm = new(w.Y * radius1, -w.X * radius1);

            var topLeft = back + nrm;
            var topRight = front + nrm;
            var bottomRight = front - nrm;
            var bottomLeft = back - nrm;

            var width1 = width + radius1; // Account for AA.

            if (IsLocal(fill, border)) GradientToWorld(ref fill, ref border, a, Vector2.Zero, MathF.Atan2(b.Y - a.Y, b.X - a.X));

            VertexShape v = new(topLeft, new Vector2(-radius1, -radius1), VertexShape.Shape.Line, fill, border, thickness, radius, width, aaSize: Aa(aaSize), rounded: radius, a: rd.Period, b: rd.Frac, c: radius, d: rd.Start, colorSpace: ColorSpace, ramps: _ramps, dash: rd.TypeDigit);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(width1, -radius1));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(width1, radius1));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-radius1, radius1));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills a line, with no border. See <see cref="DrawLine"/>.</summary>
        /// <param name="a">Where the line starts.</param>
        /// <param name="b">Where the line ends.</param>
        /// <param name="radius">Half the line's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its length.</param>
        public void FillLine(Vector2 a, Vector2 b, float radius, Gradient g, float aaSize = 1.5f, DashStyle dash = default) {
            DrawLine(a, b, radius, g, g, 0f, aaSize, dash);
        }
        /// <summary>Outlines a line, with nothing inside it. See <see cref="DrawLine"/>.</summary>
        /// <param name="a">Where the line starts.</param>
        /// <param name="b">Where the line ends.</param>
        /// <param name="radius">Half the line's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its length, each one outlined on its own.</param>
        public void BorderLine(Vector2 a, Vector2 b, float radius, Gradient g, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawLine(a, b, radius, Color.Transparent, g, thickness, aaSize, dash);
        }

        /// <summary>
        /// Draws a polyline through the given points as one continuous shape. Translucent strokes blend
        /// once instead of stacking where segments meet, and gradients span the whole stroke. Joins can
        /// be round, miter, or bevel and caps can be round, butt, or square; capEnd styles the end of the
        /// path separately. A miter join that reaches past the miter limit is cut flat there, like SVG's
        /// miter-clip. A path that crosses over itself still overlaps like separate shapes would.
        /// Setting closed joins the last point back to the first, which makes the wrap an ordinary joint
        /// and leaves the cap styles unused.
        /// </summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="fill">Color or gradient inside the border, spanning the whole stroke.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, corners and joints included.</param>
        public void DrawPath(ReadOnlySpan<Vector2> points, float radius, Gradient fill, Gradient border, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            DrawPathUniform(points, radius, fill, border, thickness, join, cap, capEnd ?? cap, miterLimit, aaSize, closed, dash, false);
        }
        // miterBevel turns a miter past the limit into a bevel, the way SVG's miter join does.
        private void DrawPathUniform(ReadOnlySpan<Vector2> points, float radius, Gradient fill, Gradient border, float thickness, PathJoin join, PathCap cap, PathCap capEnd, float miterLimit, float aaSize, bool closed, DashStyle dash, bool miterBevel) {
            // Every segment needs a direction, so drop consecutive duplicates.
            Span<Vector2> pts = points.Length <= _pathStackPoints ? stackalloc Vector2[points.Length] : Scratch(ref _scratchPoints, points.Length);
            int n = 0;
            foreach (Vector2 p in points) {
                if (n == 0 || Vector2.DistanceSquared(p, pts[n - 1]) > 1e-12f) pts[n++] = p;
            }
            // A closed path already returns to its first point, so a repeat of it is a duplicate too.
            if (closed && n > 1 && Vector2.DistanceSquared(pts[n - 1], pts[0]) <= 1e-12f) n--;
            DrawPathCore(pts[..n], default, radius, default, fill, border, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash, miterBevel);
        }
        /// <summary>
        /// Draws a path whose width varies, with a radius per point: the stroke runs between the two
        /// end circles of every segment, so it swells and tapers smoothly instead of stepping. Feed
        /// one radius per point; the shorter of the two lists decides how far the path goes. Every
        /// other DrawPath rule applies, dashes included: the pattern walks the spine and takes the
        /// stroke's width wherever it stands.
        /// </summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="fill">Color or gradient inside the border, spanning the whole stroke.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, corners and joints included.</param>
        public void DrawPath(ReadOnlySpan<Vector2> points, ReadOnlySpan<float> radii, Gradient fill, Gradient border, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            int take = Math.Min(points.Length, radii.Length);
            Span<Vector2> pts = take <= _pathStackPoints ? stackalloc Vector2[take] : Scratch(ref _scratchPoints, take);
            Span<float> rs = take <= _pathStackPoints ? stackalloc float[take] : Scratch(ref _scratchRadii, take);
            int n = 0;
            for (int i = 0; i < take; i++) {
                // A dropped duplicate hands its radius to the point that absorbed it, so the widest
                // reading at a spot is the one that survives.
                if (n == 0 || Vector2.DistanceSquared(points[i], pts[n - 1]) > 1e-12f) {
                    pts[n] = points[i];
                    rs[n] = radii[i];
                    n++;
                } else {
                    rs[n - 1] = MathF.Max(rs[n - 1], radii[i]);
                }
            }
            if (closed && n > 1 && Vector2.DistanceSquared(pts[n - 1], pts[0]) <= 1e-12f) {
                n--;
                rs[0] = MathF.Max(rs[0], rs[n]);
            }
            DrawPathCore(pts[..n], default, 0f, rs[..n], fill, border, thickness, join, cap, capEnd ?? cap, miterLimit, aaSize, closed, dash);
        }
        /// <summary>
        /// Starts building a path point by point, an alternative to DrawPath that needs no point array.
        /// Feed points with PathTo, then call EndPath to draw it. All the DrawPath rules apply: joins can
        /// change along the way through PathTo, and the whole path draws as one continuous shape.
        /// </summary>
        /// <param name="radius">Half the stroke's thickness, in world units. <see cref="PathTo(Vector2, float, PathJoin?)"/> can override it per point.</param>
        /// <param name="fill">Color or gradient inside the border, spanning the whole stroke.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint, until a point sets a different one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        /// <exception cref="InvalidOperationException">A path is already open.</exception>
        public void BeginPath(float radius, Gradient fill, Gradient border, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, DashStyle dash = default) {
            if (_pathOpen) {
                throw new InvalidOperationException("BeginPath cannot be called again until EndPath has been called.");
            }
            _pathOpen = true;
            _pathPointCount = 0;
            _pathTapered = false;
            _pathRadius = radius;
            _pathFill = fill;
            _pathBorder = border;
            _pathThickness = thickness;
            _pathJoin = join;
            _pathCap = cap;
            _pathCapEnd = capEnd;
            _pathMiterLimit = miterLimit;
            _pathAaSize = aaSize;
            _pathDash = dash;
        }
        /// <summary>Starts building a path that fills with no border. See <see cref="BeginPath"/>.</summary>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with, spanning the whole stroke.</param>
        /// <param name="join">How segments connect at a joint, until a point sets a different one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        /// <exception cref="InvalidOperationException">A path is already open.</exception>
        public void BeginFillPath(float radius, Gradient g, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, DashStyle dash = default) {
            BeginPath(radius, g, g, 0f, join, cap, capEnd, miterLimit, aaSize, dash);
        }
        /// <summary>Starts building a path that outlines with nothing inside it. See <see cref="BeginPath"/>.</summary>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint, until a point sets a different one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        /// <exception cref="InvalidOperationException">A path is already open.</exception>
        public void BeginBorderPath(float radius, Gradient g, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, DashStyle dash = default) {
            BeginPath(radius, Color.Transparent, g, thickness, join, cap, capEnd, miterLimit, aaSize, dash);
        }
        /// <summary>
        /// Adds the next point to the path started by BeginPath. Passing a join switches the style for
        /// the joint at this point and every following joint until another point switches it again.
        /// </summary>
        /// <param name="point">Where the point sits.</param>
        /// <param name="join">Join style from this joint on, or null to keep the one already in effect.</param>
        /// <exception cref="InvalidOperationException">No path is open.</exception>
        public void PathTo(Vector2 point, PathJoin? join = null) {
            AddPathPoint(point, _pathRadius, join);
        }
        /// <summary>
        /// Adds the next point with its own radius, which makes the stroke taper. One point carrying a
        /// radius is enough to switch the whole path over; the rest keep the one BeginPath was given.
        /// </summary>
        /// <param name="point">Where the point sits.</param>
        /// <param name="radius">Half the stroke's thickness at this point, in world units.</param>
        /// <param name="join">Join style from this joint on, or null to keep the one already in effect.</param>
        /// <exception cref="InvalidOperationException">No path is open.</exception>
        public void PathTo(Vector2 point, float radius, PathJoin? join = null) {
            _pathTapered = true;
            AddPathPoint(point, radius, join);
        }
        private void AddPathPoint(Vector2 point, float radius, PathJoin? join) {
            if (!_pathOpen) {
                throw new InvalidOperationException("BeginPath must be called before PathTo.");
            }
            EnsureSizeOrDouble(ref _pathPoints, _pathPointCount + 1);
            EnsureSizeOrDouble(ref _pathRadii, _pathPointCount + 1);
            _pathRadii[_pathPointCount] = radius;
            _pathPoints[_pathPointCount++] = new PathPoint(point, join);
        }
        /// <summary>Draws the path built since BeginPath, capped at both ends.</summary>
        /// <exception cref="InvalidOperationException">No path is open.</exception>
        public void EndPath() {
            EndPathCore(false);
        }
        /// <summary>
        /// Draws the path built since BeginPath as a closed loop, joining the last point back to the
        /// first. The wrap gets a joint like every other point instead of two caps, so the cap styles
        /// go unused and a dash pattern runs around the loop without a seam.
        /// </summary>
        /// <exception cref="InvalidOperationException">No path is open.</exception>
        public void ClosePath() {
            EndPathCore(true);
        }
        private void EndPathCore(bool closed) {
            if (!_pathOpen) {
                throw new InvalidOperationException("BeginPath must be called before EndPath or ClosePath.");
            }
            _pathOpen = false;
            ReadOnlySpan<float> radii = _pathTapered
                ? new ReadOnlySpan<float>(_pathRadii, 0, _pathPointCount)
                : default;
            DrawPathPoints(new ReadOnlySpan<PathPoint>(_pathPoints, 0, _pathPointCount), _pathRadius, _pathFill, _pathBorder, _pathThickness, _pathJoin, _pathCap, _pathCapEnd, _pathMiterLimit, _pathAaSize, closed, _pathDash, radii);
        }

        // The styled entry point behind the ShapeBatchPathExtensions overloads. Kept internal so plain
        // Vector2 point lists keep binding the overload above without ambiguity on any C# version.
        internal void DrawPathPoints(ReadOnlySpan<PathPoint> points, float radius, Gradient fill, Gradient border, float thickness, PathJoin join, PathCap cap, PathCap? capEnd, float miterLimit, float aaSize, bool closed = false, DashStyle dash = default, ReadOnlySpan<float> radii = default) {
            bool tapered = !radii.IsEmpty;
            // The shorter of the two lists decides how far the path goes, the same rule the plain
            // Vector2 overload states.
            int take = tapered ? Math.Min(points.Length, radii.Length) : points.Length;
            Span<Vector2> pts = take <= _pathStackPoints ? stackalloc Vector2[take] : Scratch(ref _scratchPoints, take);
            Span<PathJoin> joins = take <= _pathStackPoints ? stackalloc PathJoin[take] : Scratch(ref _scratchJoins, take);
            Span<float> rs = !tapered ? default
                : take <= _pathStackPoints ? stackalloc float[take] : Scratch(ref _scratchRadii, take);
            int n = 0;
            PathJoin running = join;
            for (int i = 0; i < take; i++) {
                PathPoint p = points[i];
                if (p.Join.HasValue) running = p.Join.Value;
                if (n == 0 || Vector2.DistanceSquared(p.Position, pts[n - 1]) > 1e-12f) {
                    pts[n] = p.Position;
                    joins[n] = running;
                    if (tapered) rs[n] = radii[i];
                    n++;
                } else {
                    // A dropped duplicate still carries its style forward, and the widest reading at
                    // a spot is the one that survives.
                    joins[n - 1] = running;
                    if (tapered) rs[n - 1] = MathF.Max(rs[n - 1], radii[i]);
                }
            }
            // A closed path already returns to its first point, so a repeat of it is a duplicate too.
            if (closed && n > 1 && Vector2.DistanceSquared(pts[n - 1], pts[0]) <= 1e-12f) {
                n--;
                joins[0] = joins[n];
                if (tapered) rs[0] = MathF.Max(rs[0], rs[n]);
            }
            DrawPathCore(pts[..n], joins[..n], radius, tapered ? rs[..n] : default, fill, border, thickness, join, cap, capEnd ?? cap, miterLimit, aaSize, closed, dash);
        }
        // joins holds the effective join per point (empty for a uniform path); the joint at the end of
        // segment j reads entry j + 1, wrapping with the segments when the path is closed.
        private void DrawPathCore(ReadOnlySpan<Vector2> pts, ReadOnlySpan<PathJoin> joins, float radius, ReadOnlySpan<float> radii, Gradient fill, Gradient border, float thickness, PathJoin join, PathCap capStart, PathCap capEnd, float miterLimit, float aaSize, bool closed = false, DashStyle dash = default, bool miterBevel = false) {
            int n = pts.Length;
            if (n == 0) return;
            bool dashed = dash.IsEnabled;
            // A caller feeding radii per point may well be feeding the same one every time, as a
            // pen does when it is not pressure sensitive. Spotting that is worth an O(n) scan: it
            // puts the path back on the uniform geometry, which is cheaper and tiles at a joint
            // without having to square anything off.
            if (!radii.IsEmpty) {
                bool same = true;
                for (int i = 1; i < radii.Length; i++) {
                    if (radii[i] != radii[0]) { same = false; break; }
                }
                if (same) {
                    radius = radii.IsEmpty ? radius : radii[0];
                    radii = default;
                }
            }
            // Half the stroke's width at a point. A uniform path answers with the one radius it was
            // given. Static because a span can't be captured, so the span rides along instead.
            static float R(ReadOnlySpan<float> radii, float radius, int i) => radii.IsEmpty ? radius : radii[i];
            // How far a tapered segment's quad has to reach from the spine. Its wall is the two end
            // circles' common tangent, which leans, so it stands 1 / Cos further out than the
            // perpendicular offset; and once the radii differ by more than the segment is long, one
            // circle swallows the other and the hull is that circle alone. Both cross sections take
            // the widest of it, since a quad that only reached its own end would cut the other
            // end's circle short wherever the steps are shorter than the stroke is wide. The SDF
            // clips the surplus back, so this only ever costs fill. Uniform segments are unchanged.

            // An upper bound on what a cut through the joint can throw away. Both segments' outlines
            // pass through the joint circle, and a tapered one stands off it by its wall's lean, which
            // is asin of how fast it changes width. The cut runs somewhere in the fan between the two
            // segments' normals, so half the turn adds to that lean, and neither outline can reach
            // past the joint's half width over the cosine of the two together. The difference between
            // them is at most that stand-off, so this bounds the loss rather than measuring it: the
            // exact figure would have to follow the cut's own corner around the fan, while an
            // overestimate only costs a joint the slower path. Three equal radii lean neither way
            // and bound to zero, uniform paths included.
            static float TaperBite(float rPrev, float rJoint, float rNext, float lenPrev, float len, float theta) {
                if (rPrev == rJoint && rJoint == rNext) return 0f;
                static float Lean(float dr, float segLen) {
                    if (dr <= 0f || segLen <= 0f) return 0f;
                    return dr >= segLen ? MathF.PI / 2f : MathF.Asin(dr / segLen);
                }
                float lean = MathF.Max(Lean(MathF.Abs(rPrev - rJoint), lenPrev),
                                       Lean(MathF.Abs(rNext - rJoint), len));
                float cos = MathF.Cos(MathF.Min(lean + MathF.Abs(theta) * 0.5f, 1.5533f));   // ~89 degrees
                return rJoint * (1f / cos - 1f);
            }

            static float SegH(float rA, float rB, float len, float aaOffset) {
                float b = (rA - rB) / len;
                float h = MathF.Max(rA, rB) + aaOffset;
                if (b == 0f) return h;
                float cos = MathF.Sqrt(MathF.Max(1f - b * b, 0f));
                return cos <= 0f ? h : h / cos;
            }

            // A loop needs a triangle at least; anything shorter has no interior to go around and
            // draws as the open stroke it already is.
            if (closed && n < 3) closed = false;
            if (n == 1) {
                float r0 = R(radii, radius, 0);
                if (capStart == PathCap.Round) {
                    DrawCircle(pts[0], r0, fill, border, thickness, aaSize: aaSize);
                } else if (capStart == PathCap.Square) {
                    DrawRectangle(pts[0] - new Vector2(r0), new Vector2(r0 * 2f), fill, border, thickness, default, aaSize: aaSize);
                }
                return;
            }
            if (n == 2 && capStart == PathCap.Round && capEnd == PathCap.Round && (radii.IsEmpty || radii[0] == radii[1])) {
                DrawLine(pts[0], pts[1], R(radii, radius, 0), fill, border, thickness, aaSize, dash);
                return;
            }

            // A closed path has one segment per point and a joint at every point, including the wrap
            // back to the start; an open one is a segment and a joint short, and takes caps instead.
            int segs = closed ? n : n - 1;
            int jointCount = closed ? n : n - 2;

            if (_isPerspective) {
                float worst = 0f;
                for (int i = 0; i < n; i++) {
                    worst = MathF.Max(worst, SamplePixelSize(pts[i], R(radii, radius, i)));
                }
                _pixelSize = worst;
            }
            float aaOffset = AaOffset(aaSize); // Quads reach the outer AA edge.
            // The shader reads the miter limit back in quarter steps past 1, up to 16.75, so the
            // clip switches on at the same limit it cuts at. NaN lands on the top step.
            float clipCode = miterLimit < 17f ? Math.Clamp(MathF.Round((miterLimit - 1f) * 4f), 0f, 63f) : 63f;
            float limitQ = 1f + clipCode * 0.25f;

            // One anchor for the whole path so gradients run seamlessly across segments.
            if (IsLocal(fill, border)) GradientToWorld(ref fill, ref border, pts[0], Vector2.Zero, MathF.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X));

            // The capsule SDFs of two segments agree along the bisector of their joint, so cutting both
            // quads there splits the stroke into regions that each blend exactly once and meet invisibly.
            Span<PathJoint> joints = jointCount <= _pathStackPoints ? stackalloc PathJoint[jointCount] : Scratch(ref _scratchJoints, jointCount);
            // The loop below only writes the fields its branches reach, so a slot keeps whatever
            // it already held for the rest. A stackalloc arrives zeroed while the kept buffer does
            // not, which is the difference between a round joint and one still flagged FlatCut
            // with another path's miter tip in it.
            joints.Clear();
            // A uniform stroke is one half width the whole way, so the chord angle the sagitta
            // rule allows is the same at every joint and the arc cosine is worth taking once. A
            // taper changes width from joint to joint and has to ask each time.
            float uniformPhi = radii.IsEmpty
                ? MathF.Acos(MathF.Max(1f - _hollowMaxSagPixels * _pixelSize / (radius + aaOffset), 0f))
                : 0f;
            float lenPrev = Vector2.Distance(pts[0], pts[1]);
            Vector2 uPrev = (pts[1] - pts[0]) / lenPrev;
            if (!dashed) {
                // How far along each segment a joint's inner miter runs, which is how much of its
                // segments a partition needs. A segment lends a joint whatever its other end leaves
                // free, so a segment that ends in a cap lends all of it, while two joints that
                // both want more than half split it.
                for (int j = 0; j < jointCount; j++) {
                    Vector2 a = pts[j];
                    Vector2 joint = pts[(j + 1) % n];
                    Vector2 c = pts[(j + 2) % n];
                    Vector2 inc = joint - a;
                    Vector2 outg = c - joint;
                    float li = inc.Length();
                    float lo = outg.Length();
                    float c2 = Vector2.Dot(inc, outg) / (li * lo);
                    float cHalf = MathF.Sqrt(MathF.Max((1f + c2) * 0.5f, 0f));
                    float sHalf = MathF.Sqrt(MathF.Max((1f - c2) * 0.5f, 0f));
                    float rJoint = R(radii, radius, (j + 1) % n);
                    float h = radii.IsEmpty ? radius + aaOffset : MathF.Max(
                        SegH(R(radii, radius, j), rJoint, li, aaOffset),
                        SegH(rJoint, R(radii, radius, (j + 2) % n), lo, aaOffset));
                    joints[j].Demand = h * sHalf / cHalf;
                }
            }
            // What a segment of length len lends the joint at one end, with the other end's joint
            // wanting other (0 for a cap).
            static float Lend(float len, float other) => len - MathF.Min(other, len * 0.5f);
            for (int j = 0; j < jointCount; j++) {
                // Joint j sits at the end of segment j. On a closed path the last one lands back on
                // the first point and turns into the first segment.
                Vector2 joint = pts[(j + 1) % n];
                Vector2 d = pts[(j + 2) % n] - joint;
                float len = d.Length();
                Vector2 u = d / len;
                ref PathJoint jd = ref joints[j];
                // Both segments meeting here are built from the joint point's half width, taken wide
                // enough for whichever of them reaches further so the shared corner covers both.
                float rPrev = R(radii, radius, j);
                float rJoint = R(radii, radius, (j + 1) % n);
                float rNext = R(radii, radius, (j + 2) % n);
                float h = radii.IsEmpty ? radius + aaOffset : MathF.Max(
                    SegH(rPrev, rJoint, lenPrev, aaOffset),
                    SegH(rJoint, rNext, len, aaOffset));
                // The same reach without the AA margin, which is measured in pixels. Anything the
                // dash pattern is built from uses this one, so the dashes stay put under zoom.
                float h0 = radii.IsEmpty ? radius : MathF.Max(
                    SegH(rPrev, rJoint, lenPrev, 0f),
                    SegH(rJoint, rNext, len, 0f));

                float c2 = Vector2.Dot(uPrev, u);
                float s2 = uPrev.X * u.Y - uPrev.Y * u.X;
                float cHalf = MathF.Sqrt(MathF.Max((1f + c2) * 0.5f, 0f));
                PathJoin requested = joins.IsEmpty ? join : joins[(j + 1) % n];
                // A solid miter or bevel keeps its shape all the way to a full reversal, where it
                // ends square or flat, so only round and dashed joints need the round caps.
                bool sharp = requested != PathJoin.Round && !dashed;
                float sHalf = MathF.Sqrt(MathF.Max((1f - c2) * 0.5f, 0f));
                float sign = s2 >= 0f ? 1f : -1f;
                // A reversal keeps its half turn too. The bisector is still a line there, running
                // along the spine at a full turn back, and the border's union mirrors through it.
                jd.Sign = sign;
                jd.CHalf = cHalf;
                jd.SHalf = sHalf;
                jd.Theta = 2f * MathF.Atan2(sHalf, cHalf);
                if (cHalf < 0.05f && !sharp) {
                    // Near reversal the inner miter runs off to infinity. Both sides fall back to
                    // overlapping round caps.
                    jd.Mode = PathJointMode.Reversal;
                } else {
                    float run = h * sHalf / cHalf; // How far along each segment the inner miter reaches.
                    PathJoin effective = requested;
                    bool clip = false;
                    if (effective == PathJoin.Miter) {
                        // An SVG miter turns into a bevel past the limit, measured as 1 / cos of the
                        // half turn. Any other miter is clipped flat at the limit instead, a cut that
                        // only starts to bite once the tip passes it, so the corner never jumps.
                        if (!miterBevel) clip = true;
                        else if (1f > cHalf * miterLimit) effective = PathJoin.Bevel;
                    }
                    // Where the bevel or clip line's AA edge crosses the bisector, past the joint.
                    float cutReach = effective == PathJoin.Bevel ? rJoint * cHalf + aaOffset + _pixelSize
                        : clip ? limitQ * rJoint + aaOffset + _pixelSize
                        : float.PositiveInfinity;
                    // The bisector, pointing at the inner miter. Also names the outer miter tip,
                    // which a round joint may borrow instead of fanning; see below.
                    Vector2 m = (new Vector2(-uPrev.Y, uPrev.X) + new Vector2(-u.Y, u.X)) / (2f * cHalf);
                    // A joint the taper would bite goes to overlapping slabs instead, which square
                    // their ends off over their own cones and lose nothing. Uniform joints measure
                    // zero and keep the partition, which is where the fill and the single blend are.
                    //
                    // Dashed paths keep the partition whatever the taper does to the edge:
                    // overlapping slabs each walk the pattern from their own end, so the joint
                    // comes out with the dashes drawn twice over at two different phases, which
                    // is a worse thing to look at than the wedge.
                    //
                    // A dashed path walks a different pattern in each mode, so it picks the mode
                    // without the AA margin, or zooming would flip it. Where the margin alone
                    // overruns half a segment, the inner point stops at the half instead and
                    // only that corner's inner AA fringe is clipped.
                    float room = MathF.Min(lenPrev, len) * 0.5f;
                    if (!dashed) {
                        bool prevJoint = closed || j > 0;
                        bool nextJoint = closed || j + 1 < jointCount;
                        room = MathF.Min(
                            Lend(lenPrev, prevJoint ? joints[(j + jointCount - 1) % jointCount].Demand : 0f),
                            Lend(len, nextJoint ? joints[(j + 1) % jointCount].Demand : 0f));
                    }
                    if ((dashed ? h0 * sHalf / cHalf : run) <= room
                        && (dashed || TaperBite(rPrev, rJoint, rNext, lenPrev, len, jd.Theta)
                            <= _pathTaperBitePixels * _pixelSize)) {
                        jd.Mode = PathJointMode.Partition;
                        jd.BIn = joint + m * (sign * MathF.Min(h, room * cHalf / MathF.Max(sHalf, 1e-6f)) / cHalf);
                        if (requested != PathJoin.Round && jd.Theta > 1e-4f) {
                            // A nearly straight bevel is a miter; its cut plane would run parallel
                            // to the stroke.
                            if (effective == PathJoin.Bevel && sHalf < 0.01f) {
                                effective = PathJoin.Miter;
                                cutReach = float.PositiveInfinity;
                            }
                            jd.Join = effective;
                            jd.Clip = clip;
                            // Miter: the h-offset lines' outer intersection, unless the clip cuts
                            // short of it. Bevel: just past the cut plane's AA, which stands off by
                            // the joint point's own half width.
                            if (effective == PathJoin.Miter && !(cutReach * cHalf < h)) {
                                jd.MOut = joint - m * (sign * h / cHalf);
                            } else {
                                jd.Cut = true;
                                jd.Reach = cutReach;
                                jd.MOut = joint - m * (sign * cutReach);
                            }
                        }
                    } else {
                        // Either the inner miter outruns a short segment, or the taper would lose a
                        // visible wedge to the cut. Overlapping slabs stay hole-free and only double
                        // blend inside the joint, where the stroke genuinely covers itself.
                        jd.Mode = PathJointMode.Overlap;
                        if (sharp && jd.Theta > 1e-4f) {
                            jd.Join = effective;
                            jd.Clip = clip;
                        }
                    }
                    if (dashed && jd.Mode == PathJointMode.Partition && dash.Cap != DashCap.Round) {
                        // A butt dash's cut through the corner is a ray out of the center of the
                        // circle the pattern turns on, so the pattern rounds the spine's corner with
                        // a circle tangent to both segments. At the stroke's radius that center
                        // lands on the inner edge, where every cut in the corner would meet, so it
                        // widens to twice that, as far as half of each neighboring segment allows.
                        // Overlap joints run the pattern straight through, which is this walk with
                        // no circle at all, so the circle shrinks to nothing on the way to that
                        // switch, where the inner miter reaches half a segment. Otherwise every
                        // dash on the path would jump there. A round dash follows the spine's own
                        // corner, since its ends are discs around the spine rather than cuts
                        // across it. The shader decodes the turn from an 11 bit code and the
                        // radius from a 7 bit one over [0, 2r], so both are quantized here and the
                        // pattern's walk agrees with it exactly.
                        jd.TauCode = MathF.Round(jd.Theta / MathF.PI * 2047f);
                        float tauQ = jd.TauCode / 2047f * MathF.PI;
                        float tanQ = MathF.Tan(tauQ * 0.5f);
                        float fit = tanQ > 1e-6f ? MathF.Min(lenPrev, len) * 0.5f / tanQ : float.MaxValue;
                        float rCorner = MathF.Max(rJoint, 1e-6f);
                        float want = MathF.Max(MathF.Min(MathF.Min(fit, 2f * rCorner), 2f * (fit - h0)), 0f);
                        jd.DashRadiusCode = Math.Clamp(MathF.Floor(want / rCorner * 63.5f), 0f, 127f);
                        float fr = rCorner * jd.DashRadiusCode / 63.5f;
                        jd.DashTangent = fr * tanQ;
                        jd.DashFan = tauQ * fr;
                    } else if (dashed && jd.Mode == PathJointMode.Partition) {
                        jd.TauCode = MathF.Round(jd.Theta / MathF.PI * 2047f);
                    }
                    // A miter tip already contains the whole join arc: both of its faces lie on the
                    // segments' own offset lines, which never come nearer the joint than h. In
                    // Partition mode the inner point, the joint and that tip are all on the
                    // bisector, so meeting there cuts the corner the same way the fan does — the
                    // quads still tile, they just reach the tip instead of arcing to it, and the
                    // round end mode carves the same pixels back out. Freehand strokes are mostly
                    // shallow joints, so this is the difference between one quad per segment and
                    // two. Overlap mode keeps the fan: its cross sections leave the bisector, so a
                    // shared tip would put the corner in both quads and blend it twice. So do
                    // dashed paths, where the pattern walks a fillet the fan geometry carries.
                    // (See also PieceEdge in the shader.)
                    if (jd.Theta > 1e-4f && !dashed && jd.Join == PathJoin.Round
                        && jd.Mode == PathJointMode.Partition
                        && h * (1f / cHalf - 1f) <= _pathMiterForFanPixels * _pixelSize) {
                        jd.FlatCut = true;
                        jd.Chords = 0;
                        jd.MOut = joint - m * (sign * h / cHalf);
                    } else if (jd.Mode == PathJointMode.Overlap && jd.Join != PathJoin.Round) {
                        jd.Chords = 0;
                        SharpCorner(joint, uPrev, u, sign, cHalf, sHalf, rPrev, rJoint, rNext, lenPrev, len, h, aaOffset, cutReach,
                            out jd.E1Prev, out jd.E1Next, out jd.MOut, out jd.WPrev, out jd.WNext, out jd.WedgePrev, out jd.WedgeNext);
                    } else if (jd.Theta > 1e-4f) {
                        // Same sagitta rule as EmitHollowAnnulus: chords circumscribe the join arc.
                        float phi = radii.IsEmpty ? uniformPhi : MathF.Acos(MathF.Max(1f - _hollowMaxSagPixels * _pixelSize / h, 0f));
                        jd.Chords = Math.Clamp((int)MathF.Ceiling(jd.Theta / MathF.Max(phi, 1e-4f)), 1, _hollowMaxSectors);
                        float overshoot = 1f / MathF.Cos(jd.Theta / (2f * jd.Chords));
                        jd.Overshoot = overshoot;
                        jd.E1Prev = joint - new Vector2(-uPrev.Y, uPrev.X) * (sign * h * overshoot);
                        jd.E1Next = joint - new Vector2(-u.Y, u.X) * (sign * h * overshoot);
                    } else {
                        // Straight through: one shared wall point keeps the seam watertight.
                        jd.Chords = 0;
                        jd.E1Prev = jd.E1Next = joint - new Vector2(-uPrev.Y, uPrev.X) * (sign * h);
                    }
                }
                uPrev = u;
                lenPrev = len;
            }

            // The dash pattern runs along the spine, around each joint's circle where it has one,
            // and each joint records where the pattern reaches its corner. Closed contours snap
            // the period to a whole number of repeats, so the pattern meets itself at the wrap
            // with no seam. Like the old straight walk, a closed one counts from the first point
            // as if the wrap joint ran straight through it.
            ResolvedDash rd = default;
            float dashEnd = 0f;
            float dashLoop = 0f;
            if (dashed) {
                float dashStart = closed ? joints[jointCount - 1].DashTangent : 0f;
                dashEnd = dashStart;
                for (int i = 0; i < segs; i++) {
                    bool hasStart = closed || i > 0;
                    bool hasEnd = closed || i < segs - 1;
                    int js = closed ? (i + jointCount - 1) % jointCount : i - 1;
                    dashEnd += Vector2.Distance(pts[i], pts[(i + 1) % n]) - (hasStart ? joints[js].DashTangent : 0f) - (hasEnd ? joints[i].DashTangent : 0f);
                    if (hasEnd) {
                        joints[i].DashStart = dashEnd;
                        dashEnd += joints[i].DashFan;
                    }
                }
                dashLoop = dashEnd - dashStart;
                rd = dash.Resolve(dashLoop, closed);
            }

            // Cross sections at each end: two corners at a cap, up to three points at a joint.
            // Every polygon is convex, so a fan from the first vertex triangulates it.
            bool tapered = !radii.IsEmpty;
            // A fill alone has no border to keep off a neighbor, and a dashed path gives every dash
            // a border of its own.
            bool unite = rd.TypeDigit == 0 && thickness > 0f;
            Span<Vector2> poly = stackalloc Vector2[6];
            Span<Vector2> half = stackalloc Vector2[5];
            for (int i = 0; i < segs; i++) {
                Vector2 a = pts[i];
                Vector2 b = pts[(i + 1) % n];
                Vector2 d = b - a;
                float len = d.Length();
                Vector2 u = d / len;
                Vector2 nrm = new(-u.Y, u.X);
                // The quad is a trapezoid when the two ends differ: each cross section is built at
                // its own end's half width, which is also the half width the joint there used, so
                // neighbouring segments still meet on the same points.
                float radiusA = R(radii, radius, i);
                float radiusB = R(radii, radius, (i + 1) % n);
                float hA = radii.IsEmpty ? radiusA + aaOffset : SegH(radiusA, radiusB, len, aaOffset);
                float hB = radii.IsEmpty ? radiusB + aaOffset : hA;

                // A closed path joints at both ends of every segment, the first one included; an open
                // one caps where it runs out of joints.
                bool hasStart = closed || i > 0;
                bool hasEnd = closed || i < segs - 1;
                int js = closed ? (i + jointCount - 1) % jointCount : i - 1;
                int je = i;

                // Beside a joint whose slabs overlap, the segment measures its border against the
                // neighbor's body as well as its own, or its border would run on across the
                // neighbor's fill. codeStart and codeEnd each carry one end's neighbor, see
                // JointCodes.
                bool uniteStart = unite && hasStart && joints[js].Mode != PathJointMode.Partition;
                bool uniteEnd = unite && hasEnd && joints[je].Mode != PathJointMode.Partition;
                float rMax = MathF.Max(radiusA, radiusB);
                float codeStart = 0f;
                float codeEnd = 0f;
                if (uniteStart) {
                    int k = (i + n - 1) % n;
                    float lenM = Vector2.Distance(pts[k], a);
                    codeStart = tapered
                        ? TaperJointCode(len, rMax, lenM, (radiusA - R(radii, radius, k)) / lenM, false)
                        : JointCodes(len, rMax, lenM, 0f);
                }
                if (uniteEnd) {
                    int k = (i + 2) % n;
                    float lenN = Vector2.Distance(b, pts[k]);
                    codeEnd = tapered
                        ? TaperJointCode(len, rMax, lenN, (radiusB - R(radii, radius, k)) / lenN, true)
                        : JointCodes(len, rMax, 0f, lenN);
                }

                int count = 0;
                float modeStart = 0f;
                float modeEnd = 0f;
                float angStart = 0f;
                float angEnd = 0f;
                // An overlap joint's cross section pinches in to the joint itself and leans on the
                // neighbour to cover the rest of the corner. Two segments the same width do cover
                // for each other; two that taper differently do not, and the shortfall shows up as
                // a bitten edge. So those ends get squared off over the segment's own cone instead.
                // They are the joints that already overlap, so nothing is lost by it — but only the
                // joints that actually change width pay for it, since squaring costs the fill rate
                // the partition was there to save. A miter or bevel keeps its own corner instead,
                // since a squared end would round it.
                bool squareStart = tapered && hasStart && joints[js].Mode == PathJointMode.Overlap
                    && joints[js].Join == PathJoin.Round
                    && !(radiusA == radiusB && radiusA == R(radii, radius, (i - 1 + n) % n));
                bool squareEnd = tapered && hasEnd && joints[je].Mode == PathJointMode.Overlap
                    && joints[je].Join == PathJoin.Round
                    && !(radiusA == radiusB && radiusB == R(radii, radius, (i + 2) % n));

                // Start end, walked from +nrm to -nrm so the polygon winds clockwise on screen.
                if (!hasStart || squareStart || joints[js].Mode == PathJointMode.Reversal) {
                    // Reversal fallbacks keep round caps; only true path ends take the cap style.
                    float ext = !hasStart && capStart == PathCap.Butt ? aaOffset : hA;
                    if (!hasStart) modeStart = (float)capStart;
                    Vector2 back = a - u * ext;
                    poly[count++] = back + nrm * hA;
                    poly[count++] = back - nrm * hA;
                } else {
                    ref PathJoint jd = ref joints[js];
                    if (jd.FlatCut) {
                        // Two points, not three: a middle vertex on a straight cut makes a
                        // degenerate triangle, which can drop a pixel at the seam. The end mode
                        // stays round so the SDF still carves the arc out of the miter tip.
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                        } else {
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Miter && jd.Cut) {
                        modeStart = 5f;
                        angStart = MathF.Atan2(-jd.Sign * jd.CHalf, -jd.SHalf);
                        // Where the clip line's AA edge leaves the outer offset line, held to the tip.
                        Vector2 x0 = a - u * ClipRun(jd, hA) - nrm * (jd.Sign * hA);
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                            poly[count++] = x0;
                        } else {
                            poly[count++] = x0;
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Miter) {
                        // A clip short of the tip still rides along, so its AA fades in as the tip
                        // closes on the limit.
                        modeStart = jd.Clip ? 5f : 3f;
                        angStart = jd.Clip ? MathF.Atan2(-jd.Sign * jd.CHalf, -jd.SHalf) : 0f;
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                        } else {
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Bevel) {
                        modeStart = 4f;
                        angStart = MathF.Atan2(-jd.Sign * jd.CHalf, -jd.SHalf);
                        // Where the cut plane's AA edge leaves the outer offset line.
                        Vector2 x0 = a - u * ((aaOffset * (1f - jd.CHalf) + _pixelSize) / jd.SHalf) - nrm * (jd.Sign * hA);
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                            poly[count++] = x0;
                        } else {
                            poly[count++] = x0;
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        }
                    } else {
                        Vector2 inner = jd.Mode == PathJointMode.Partition ? jd.BIn : a + nrm * (jd.Sign * hA);
                        if (jd.Join != PathJoin.Round) {
                            // An overlap joint's cut, which spares the segment's own body, so the
                            // slab and its wedge agree on every pixel either side of the seam.
                            modeStart = JoinEndMode(jd);
                            if (modeStart > 3.5f) angStart = MathF.Atan2(-jd.Sign * jd.CHalf, -jd.SHalf);
                        }
                        if (jd.Sign > 0f) {
                            poly[count++] = inner;
                            poly[count++] = a;
                            poly[count++] = jd.E1Next;
                        } else {
                            poly[count++] = jd.E1Next;
                            poly[count++] = a;
                            poly[count++] = inner;
                        }
                    }
                }
                int startCount = count;
                // End end, walked from -nrm back to +nrm.
                if (!hasEnd || squareEnd || joints[je].Mode == PathJointMode.Reversal) {
                    float ext = !hasEnd && capEnd == PathCap.Butt ? aaOffset : hB;
                    if (!hasEnd) modeEnd = (float)capEnd;
                    Vector2 fwd = b + u * ext;
                    poly[count++] = fwd - nrm * hB;
                    poly[count++] = fwd + nrm * hB;
                } else {
                    ref PathJoint jd = ref joints[je];
                    if (jd.FlatCut) {
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        } else {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Miter && jd.Cut) {
                        modeEnd = 5f;
                        angEnd = MathF.Atan2(-jd.Sign * jd.CHalf, jd.SHalf);
                        Vector2 x1 = b + u * ClipRun(jd, hB) - nrm * (jd.Sign * hB);
                        if (jd.Sign > 0f) {
                            poly[count++] = x1;
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        } else {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                            poly[count++] = x1;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Miter) {
                        modeEnd = jd.Clip ? 5f : 3f;
                        angEnd = jd.Clip ? MathF.Atan2(-jd.Sign * jd.CHalf, jd.SHalf) : 0f;
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        } else {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                        }
                    } else if (jd.Mode == PathJointMode.Partition && jd.Join == PathJoin.Bevel) {
                        modeEnd = 4f;
                        angEnd = MathF.Atan2(-jd.Sign * jd.CHalf, jd.SHalf);
                        Vector2 x1 = b + u * ((aaOffset * (1f - jd.CHalf) + _pixelSize) / jd.SHalf) - nrm * (jd.Sign * hB);
                        if (jd.Sign > 0f) {
                            poly[count++] = x1;
                            poly[count++] = jd.MOut;
                            poly[count++] = jd.BIn;
                        } else {
                            poly[count++] = jd.BIn;
                            poly[count++] = jd.MOut;
                            poly[count++] = x1;
                        }
                    } else {
                        Vector2 inner = jd.Mode == PathJointMode.Partition ? jd.BIn : b + nrm * (jd.Sign * hB);
                        if (jd.Join != PathJoin.Round) {
                            modeEnd = JoinEndMode(jd);
                            if (modeEnd > 3.5f) angEnd = MathF.Atan2(-jd.Sign * jd.CHalf, jd.SHalf);
                        }
                        if (jd.Sign > 0f) {
                            poly[count++] = jd.E1Prev;
                            poly[count++] = b;
                            poly[count++] = inner;
                        } else {
                            poly[count++] = inner;
                            poly[count++] = b;
                            poly[count++] = jd.E1Prev;
                        }
                    }
                }
                // The union mirrors through the joint's bisector, which a bevel or a clip already
                // carries as its plane. A round or open end has no plane, so it lends the slot.
                if (uniteStart) angStart = MathF.Atan2(-joints[js].Sign * joints[js].CHalf, -joints[js].SHalf);
                if (uniteEnd) angEnd = MathF.Atan2(-joints[je].Sign * joints[je].CHalf, joints[je].SHalf);

                PathPiece second = default;
                if (rd.TypeDigit > 0) {
                    // A dashed segment goes out as two halves split square across its middle, so
                    // each half only has the joint or cap at its own end to dash around.
                    PathEnd start = PathEndOf(hasStart ? joints[js] : default, hasStart, squareStart, capStart, 0f);
                    PathEnd end = PathEndOf(hasEnd ? joints[je] : default, hasEnd, squareEnd, capEnd, dashEnd);
                    // The first segment counts the wrap joint from before the walk began, so an
                    // unsnapped pattern's seam lands on that joint, not halfway along.
                    if (closed && i == 0) start.Start -= dashLoop;
                    PathPiece first = PathHalf(start, end, a, u, nrm, true, radiusA, radiusB, len, rd, clipCode);
                    second = PathHalf(end, start, b, -u, nrm, false, radiusB, radiusA, len, rd, clipCode);
                    Vector2 mid = a + d * 0.5f;
                    int m = 0;
                    for (int k = 0; k < startCount; k++) half[m++] = poly[k];
                    half[m++] = mid - nrm * hA;
                    half[m++] = mid + nrm * hA;
                    EmitPathPiece(first, half[..m], fill, border, thickness, aaSize, rd);
                    m = 0;
                    half[m++] = mid - nrm * hA;
                    for (int k = startCount; k < count; k++) half[m++] = poly[k];
                    half[m++] = mid + nrm * hA;
                    EmitPathPiece(second, half[..m], fill, border, thickness, aaSize, rd);
                } else if (codeStart < 0f && codeEnd < 0f) {
                    // Two neighbors that change width don't fit one quad, so the segment splits
                    // square across its middle and each half takes the neighbor at its own end.
                    float modes = modeStart + 8f * modeEnd + 64f * clipCode;
                    Vector2 mid = a + d * 0.5f;
                    int m = 0;
                    for (int k = 0; k < startCount; k++) half[m++] = poly[k];
                    half[m++] = mid - nrm * hA;
                    half[m++] = mid + nrm * hA;
                    EmitPathFan(a, u, nrm, len, half[..m], fill, border, thickness, radiusA, radiusB, aaSize, modes, angStart, angEnd, codeStart);
                    m = 0;
                    half[m++] = mid - nrm * hA;
                    for (int k = startCount; k < count; k++) half[m++] = poly[k];
                    half[m++] = mid + nrm * hA;
                    EmitPathFan(a, u, nrm, len, half[..m], fill, border, thickness, radiusA, radiusB, aaSize, modes, angStart, angEnd, codeEnd);
                } else {
                    float modes = modeStart + 8f * modeEnd + 64f * clipCode;
                    EmitPathFan(a, u, nrm, len, poly[..count], fill, border, thickness, radiusA, radiusB, aaSize, modes, angStart, angEnd, BothJoints(codeStart, codeEnd));
                }

                // Round join: a fan around the joint covers the outer wedge between the two walls. Any
                // point there is nearest the shared joint, so this segment's SDF is exact for the arc.
                // A dashed path's fan belongs to the half that arrives at the joint.
                if (hasEnd && joints[je].Mode != PathJointMode.Reversal && joints[je].Join == PathJoin.Round && joints[je].Chords > 0) {
                    ref PathJoint jd = ref joints[je];
                    float baseAngle = MathF.Atan2(-jd.Sign * nrm.Y, -jd.Sign * nrm.X);
                    float step = jd.Sign * jd.Theta / jd.Chords;
                    float reach = hB * jd.Overshoot;
                    for (int t = 0; t < jd.Chords; t += 2) {
                        Vector2 v0 = PathFanVertex(jd, b, baseAngle, step, reach, t);
                        Vector2 v1 = PathFanVertex(jd, b, baseAngle, step, reach, t + 1);
                        Vector2 v2 = PathFanVertex(jd, b, baseAngle, step, reach, Math.Min(t + 2, jd.Chords));
                        Vector2 fanStart = jd.Sign > 0f ? v0 : v2;
                        Vector2 fanEnd = jd.Sign > 0f ? v2 : v0;
                        if (rd.TypeDigit > 0) {
                            half[0] = b;
                            half[1] = fanStart;
                            half[2] = v1;
                            half[3] = fanEnd;
                            EmitPathPiece(second, half[..4], fill, border, thickness, aaSize, rd);
                        } else {
                            EmitPathQuad(a, u, nrm, len, b, fanStart, v1, fanEnd, fill, border, thickness, radiusA, radiusB, aaSize, 0f, 0f, uniteEnd ? angEnd : 0f, codeEnd);
                        }
                    }
                }

                // A miter or bevel whose slabs overlap: each segment runs on past the joint over its
                // own half of the outer corner, up to the bisector, open at the far end.
                if (hasStart && !squareStart && joints[js].Mode == PathJointMode.Overlap && joints[js].WedgeNext > 0) {
                    ref PathJoint jd = ref joints[js];
                    int m = 0;
                    half[m++] = a;
                    half[m++] = jd.MOut;
                    if (jd.WedgeNext > 2) half[m++] = jd.WNext;
                    half[m++] = jd.E1Next;
                    float mode = JoinEndMode(jd);
                    float ang = mode > 3.5f || uniteStart ? MathF.Atan2(-jd.Sign * jd.CHalf, -jd.SHalf) : 0f;
                    EmitPathWedge(a, u, nrm, len, half[..m], fill, border, thickness, radiusA, radiusB, aaSize, mode + 24f + 64f * clipCode, ang, 0f, codeStart);
                }
                if (hasEnd && !squareEnd && joints[je].Mode == PathJointMode.Overlap && joints[je].WedgePrev > 0) {
                    ref PathJoint jd = ref joints[je];
                    int m = 0;
                    half[m++] = b;
                    half[m++] = jd.E1Prev;
                    if (jd.WedgePrev > 2) half[m++] = jd.WPrev;
                    half[m++] = jd.MOut;
                    float mode = JoinEndMode(jd);
                    float ang = mode > 3.5f || uniteEnd ? MathF.Atan2(-jd.Sign * jd.CHalf, jd.SHalf) : 0f;
                    EmitPathWedge(a, u, nrm, len, half[..m], fill, border, thickness, radiusA, radiusB, aaSize, 3f + 8f * mode + 64f * clipCode, 0f, ang, codeEnd);
                }
            }
        }

        // The shader's end mode for a sharp joint: open for a miter that reaches its tip, 4 for a
        // bevel, 5 for a miter with its clip line along.
        private static float JoinEndMode(in PathJoint jd) {
            return jd.Join == PathJoin.Bevel ? 4f : jd.Clip ? 5f : 3f;
        }

        // The outer corner of a miter or bevel whose slabs overlap, which each segment covers half
        // of by running its slab on past the joint. The halves meet where the two outer walls stand
        // equally far, on the line from the joint to where the walls cross: both walls touch the
        // joint's circle, so that line halves the angle between them, and each half's own wall is
        // the one that bounds it. Without a taper it is the spine's bisector, measured here from
        // the walls' directions so that it still holds at a full reversal.
        //
        // h is how far the segments' own quads reach, margin the AA fringe past each wall, and
        // cutReach where the bevel or clip line's fringe crosses the spine's bisector, which is that
        // line's normal (infinite for a miter that reaches its tip). The incoming segment's half
        // runs from its wall corner e1Prev, through wPrev where the cut leaves its wall when
        // prevCount is 3, to corner, on the seam; the outgoing half from corner, through wNext
        // when nextCount is 3, to e1Next. A taper can lean one wall so far out that the other
        // bounds the whole corner, and then that half has nothing to cover and its count is 0.
        internal static void SharpCorner(Vector2 joint, Vector2 uPrev, Vector2 u, float sign, float cHalf, float sHalf, float rPrev, float rJoint, float rNext, float lenPrev, float len, float h, float margin, float cutReach,
            out Vector2 e1Prev, out Vector2 e1Next, out Vector2 corner, out Vector2 wPrev, out Vector2 wNext, out int prevCount, out int nextCount) {
            static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
            Vector2 outPrev = new Vector2(uPrev.Y, -uPrev.X) * sign;
            Vector2 outNext = new Vector2(u.Y, -u.X) * sign;
            e1Prev = joint + outPrev * h;
            e1Next = joint + outNext * h;
            Vector2 bisector = (uPrev - u) / (2f * sHalf);
            // Each wall leans off its spine by the slope of its segment's width: an outward normal
            // and a direction along it, running into the corner for the incoming wall and out of
            // it for the outgoing one.
            float bPrev = Math.Clamp((rPrev - rJoint) / lenPrev, -1f, 1f);
            float bNext = Math.Clamp((rJoint - rNext) / len, -1f, 1f);
            float aPrev = MathF.Sqrt(1f - bPrev * bPrev);
            float aNext = MathF.Sqrt(1f - bNext * bNext);
            Vector2 nPrev = uPrev * bPrev + outPrev * aPrev;
            Vector2 tPrev = uPrev * aPrev - outPrev * bPrev;
            Vector2 nNext = u * bNext + outNext * aNext;
            Vector2 tNext = u * aNext - outNext * bNext;
            Vector2 seam = tPrev - tNext;
            float seamLength = seam.Length();
            seam = seamLength > 1e-6f ? seam / seamLength : bisector;

            float hw = rJoint + margin;
            float wallCos = Vector2.Dot(nPrev, seam);
            float tip = wallCos > 1e-6f ? hw / wallCos : float.PositiveInfinity;
            // Held off the perpendicular so a seam that lies along the cut stays finite.
            float cut = cutReach / MathF.Max(Vector2.Dot(seam, bisector), 0.05f);
            corner = joint + seam * MathF.Min(tip, cut);
            prevCount = 2;
            nextCount = 2;
            // Past one wall corner, the seam is on the other segment's side the whole way.
            float half = MathF.Atan2(sHalf, cHalf);
            float side = Cross(bisector, outPrev) >= 0f ? 1f : -1f;
            float lean = side * MathF.Atan2(Cross(bisector, seam), Vector2.Dot(bisector, seam));
            if (lean > half) {
                prevCount = 0;
                corner = e1Prev;
            } else if (lean < -half) {
                nextCount = 0;
                corner = e1Next;
            }

            // Where the cut crosses each wall's fringe, kept only where it lies between that
            // half's wall corner and the seam, which is where it is a corner of the shape.
            wPrev = corner;
            wNext = corner;
            if (prevCount > 0 && WallCut(joint, nPrev * hw, tPrev, bisector, cutReach, e1Prev, corner, out wPrev)) prevCount = 3;
            if (nextCount > 0 && WallCut(joint, nNext * hw, -tNext, bisector, cutReach, corner, e1Next, out wNext)) nextCount = 3;

            static bool WallCut(Vector2 joint, Vector2 foot, Vector2 along, Vector2 normal, float reach, Vector2 from, Vector2 to, out Vector2 w) {
                float slope = Vector2.Dot(along, normal);
                w = to;
                if (MathF.Abs(slope) < 1e-6f || float.IsInfinity(reach)) return false;
                w = joint + foot + along * ((reach - Vector2.Dot(foot, normal)) / slope);
                Vector2 f = from - joint;
                Vector2 t = to - joint;
                Vector2 c = w - joint;
                float turn = Cross(f, t);
                return Cross(f, c) * turn > 0f && Cross(c, t) * turn > 0f;
            }
        }

        // How far past the joint a clipped miter's cut leaves an outer wall that stands h off the
        // spine, held to the tip.
        private static float ClipRun(in PathJoint jd, float h) {
            return Math.Clamp((jd.Reach - h * jd.CHalf) / jd.SHalf, 0f, h * jd.SHalf / jd.CHalf);
        }

        // One half of an overlap joint's outer corner, in its segment's frame. The corners come
        // in either winding, depending on the side the joint turns to, and go out clockwise on
        // screen.
        private void EmitPathWedge(Vector2 a, Vector2 u, Vector2 nrm, float len, Span<Vector2> poly, in Gradient fill, in Gradient border, float thickness, float radiusA, float radiusB, float aaSize, float modes, float angStart, float angEnd, float joints) {
            if (PolygonArea(poly) < 0f) poly.Reverse();
            EmitPathFan(a, u, nrm, len, poly, fill, border, thickness, radiusA, radiusB, aaSize, modes, angStart, angEnd, joints);
        }
        // A convex polygon of a path segment, wound clockwise on screen, as a fan of quads from
        // its first vertex.
        private void EmitPathFan(Vector2 a, Vector2 u, Vector2 nrm, float len, ReadOnlySpan<Vector2> poly, in Gradient fill, in Gradient border, float thickness, float radiusA, float radiusB, float aaSize, float modes, float angStart, float angEnd, float joints) {
            for (int k = 1; k + 1 < poly.Length; k += 2) {
                EmitPathQuad(a, u, nrm, len, poly[0], poly[k], poly[k + 1], poly[Math.Min(k + 2, poly.Length - 1)], fill, border, thickness, radiusA, radiusB, aaSize, modes, angStart, angEnd, joints);
            }
        }

        // The neighbors a solid segment joins its distance with across joints whose slabs
        // overlap, packed for the rounding slot. See JointUnion in the shader. A length counts in
        // 2047 steps of the segment's own length plus 32 radii, which is further than any of its
        // quads reach from a joint, and rounds down so the neighbor never comes out longer than
        // it is. A code of 0 leaves that end alone, so a length of 0 asks for nothing. The
        // start's code sits below the end's (see PackedPair), with a flag above the end's that
        // says the start has one, since a low code that should be 0 can come back a little
        // over. 0 is no neighbor at either end, and BothJoints puts two together.
        private static float JointCodes(float len, float rMax, float lenStart, float lenEnd) {
            float unit = (len + 32f * rMax) / 2047f;
            static float Code(float l, float unit) => l > 0f ? Math.Clamp(MathF.Floor(l / unit), 1f, 2047f) : 0f;
            float start = Code(lenStart, unit);
            float end = Code(lenEnd, unit);
            return start == 0f && end == 0f ? 0f : PackedPair.Pack(end + (start > 0f ? 2048f : 0f), start);
        }
        // Both ends' codes in one slot. JointCodes packs each end on its own, so each brings
        // PackedPair's offset, and the two add once that's taken back off one of them. A
        // tapered segment never gets here with two: it splits instead.
        private static float BothJoints(float codeStart, float codeEnd) {
            return codeStart != 0f && codeEnd != 0f ? codeStart + codeEnd - 1024f : codeStart + codeEnd;
        }
        // A neighbor that changes width needs its slope too, how fast it narrows away from the
        // joint as the shader's cone measures it. That takes the room the second end had, so the
        // length drops to 10 bits, low in the pair, and which end it is and the slope, rounded
        // the way that narrows the neighbor, go high, where they come back exact. The code goes
        // negative to say so.
        private static float TaperJointCode(float len, float rMax, float lenNeighbor, float slope, bool atEnd) {
            float unit = (len + 32f * rMax) / 1023f;
            float code = Math.Clamp(MathF.Floor(lenNeighbor / unit), 1f, 1023f);
            float slopeCode = Math.Clamp(MathF.Ceiling(Math.Clamp(slope, -0.999f, 0.999f) * 1023f + 1024f), 1f, 2047f);
            return -PackedPair.Pack((atEnd ? 1f : 0f) + 2f * slopeCode, code);
        }
        /// <summary>Fills a path, with no border. See the DrawPath overload.</summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with, spanning the whole stroke.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public void FillPath(ReadOnlySpan<Vector2> points, float radius, Gradient g, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            DrawPath(points, radius, g, g, 0f, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }
        /// <summary>Outlines a path, with nothing inside it. See the DrawPath overload.</summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, each one outlined on its own.</param>
        public void BorderPath(ReadOnlySpan<Vector2> points, float radius, Gradient g, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            DrawPath(points, radius, Color.Transparent, g, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }
        /// <summary>Fills a path whose width varies, with a radius per point. See the DrawPath overload.</summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="g">Color or gradient to fill with, spanning the whole stroke.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public void FillPath(ReadOnlySpan<Vector2> points, ReadOnlySpan<float> radii, Gradient g, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            DrawPath(points, radii, g, g, 0f, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }
        /// <summary>Outlines a path whose width varies, with a radius per point. See the DrawPath overload.</summary>
        /// <param name="points">The points the path runs through. Consecutive duplicates are dropped.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, each one outlined on its own.</param>
        public void BorderPath(ReadOnlySpan<Vector2> points, ReadOnlySpan<float> radii, Gradient g, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            DrawPath(points, radii, Color.Transparent, g, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }

        /// <summary>
        /// Draws a hexagon with both a fill and a border. The top and bottom edges are flat.
        /// </summary>
        /// <param name="center">Center of the hexagon.</param>
        /// <param name="radius">Distance from the center to the flat edges, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the six corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the hexagon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawHexagon(Vector2 center, float radius, Gradient fill, Gradient border, float thickness = 1f, float rounded = 0, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            rounded = MathF.Min(rounded, radius);

            UpdatePixelSize(center, 2f * radius / MathF.Sqrt(3f));
            float aaOffset = AaOffset(aaSize);
            float radius1 = radius + aaOffset; // Account for AA.
            float width1 = 2f * radius / MathF.Sqrt(3f) + aaOffset; // Account for AA.

            radius -= rounded;

            Vector2 size = new(width1, radius1);

            var topLeft = center - size;
            var topRight = center + new Vector2(size.X, -size.Y);
            var bottomRight = center + size;
            var bottomLeft = center + new Vector2(-size.X, size.Y);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);

            if (dash.IsEnabled && thickness > 0f) {
                Span<Vector2> outline = stackalloc Vector2[6];
                Span<Vector2> splits = stackalloc Vector2[6];
                Span<float> radii = stackalloc float[6];
                RegularOutline(radius + rounded, MathF.PI / 6f, outline, splits);
                radii.Fill(rounded);
                if (EmitDashedOutline(center, rotation, outline, radii, splits, Vector2.Zero, fill, border, thickness, aaOffset, aaSize, dash)) return;
            }

            if (Hollows(fill, thickness, out bool interior)) {
                float holeOffset = rounded - thickness - aaOffset - _pixelSize;
                // Offsetting outward the hole corners must stay on the rounded band, offsetting inward the erosion is an exact hexagon.
                float holeApothem = radius + (holeOffset <= 0f ? holeOffset : holeOffset * 0.8660254f);
                if (holeApothem > _hollowMinHolePixels * _pixelSize) {
                    Span<Vector2> outerCorners = stackalloc Vector2[6];
                    Span<Vector2> innerCorners = stackalloc Vector2[6];
                    HexagonCorners(radius + rounded + aaOffset + _pixelSize, outerCorners);
                    HexagonCorners(holeApothem, innerCorners);
                    EmitHollowFrame(center, rotation, outerCorners, innerCorners, VertexShape.Shape.Hexagon, fill, border, thickness, radius, 1f, aaSize, rounded, 0f, 0f, 0f, 0f);
                    if (interior) EmitInterior(center, rotation, innerCorners, fill, aaSize);
                    return;
                }
            }

            VertexShape v = new(topLeft, new Vector2(-size.X, -size.Y), VertexShape.Shape.Hexagon, fill, border, thickness, radius, aaSize: Aa(aaSize), rounded: rounded, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(size.X, -size.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(size.X, size.Y));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-size.X, size.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills a hexagon, with no border. See <see cref="DrawHexagon"/>.</summary>
        /// <param name="center">Center of the hexagon.</param>
        /// <param name="radius">Distance from the center to the flat edges, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rounded">Rounds the six corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the hexagon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillHexagon(Vector2 center, float radius, Gradient g, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            DrawHexagon(center, radius, g, g, 0f, rounded, rotation, aaSize);
        }
        /// <summary>Outlines a hexagon, with nothing inside it. See <see cref="DrawHexagon"/>.</summary>
        /// <param name="center">Center of the hexagon.</param>
        /// <param name="radius">Distance from the center to the flat edges, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the six corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the hexagon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderHexagon(Vector2 center, float radius, Gradient g, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawHexagon(center, radius, Color.Transparent, g, thickness, rounded, rotation, aaSize, dash);
        }

        /// <summary>
        /// Draws an equilateral triangle with both a fill and a border. It points down, so pass a
        /// rotation of pi to point it up.
        /// </summary>
        /// <param name="center">Center of the triangle.</param>
        /// <param name="radius">Radius of the circle that fits inside the triangle, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the triangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawEquilateralTriangle(Vector2 center, float radius, Gradient fill, Gradient border, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            rounded = MathF.Min(rounded, radius);

            UpdatePixelSize(center, radius * 2f);
            float aaOffset = AaOffset(aaSize);
            float height = radius * 3f;

            float halfWidth = height / MathF.Sqrt(3f);
            float incircle = height / 3f;
            float circumcircle = 2f * height / 3f;

            float halfWidth1 = halfWidth + aaOffset; // Account for AA.
            float incircle1 = incircle + aaOffset; // Account for AA.
            float circumcircle1 = circumcircle + aaOffset; // Account for AA.

            halfWidth -= rounded * MathF.Sqrt(3f);

            var topLeft = center - new Vector2(halfWidth1, incircle1);
            var topRight = center + new Vector2(halfWidth1, -incircle1);
            var bottomRight = center + new Vector2(halfWidth1, circumcircle1);
            var bottomLeft = center + new Vector2(-halfWidth1, circumcircle1);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);

            if (dash.IsEnabled && thickness > 0f) {
                Span<Vector2> outline = stackalloc Vector2[3];
                Span<Vector2> splits = stackalloc Vector2[3];
                Span<float> radii = stackalloc float[3];
                RegularOutline(radius, -MathF.PI / 2f, outline, splits);
                radii.Fill(rounded);
                if (EmitDashedOutline(center, rotation, outline, radii, splits, Vector2.Zero, fill, border, thickness, aaOffset, aaSize, dash)) return;
            }

            if (Hollows(fill, thickness, out bool interior)) {
                float inradius = halfWidth / MathF.Sqrt(3f);
                float holeOffset = rounded - thickness - aaOffset - _pixelSize;
                if (inradius + MathF.Min(holeOffset, 0f) > _hollowMinHolePixels * _pixelSize) {
                    Span<Vector2> corners = stackalloc Vector2[] { new(-halfWidth, -inradius), new(halfWidth, -inradius), new(0f, 2f * inradius) };
                    Span<Vector2> outerCorners = stackalloc Vector2[3];
                    Span<Vector2> innerCorners = stackalloc Vector2[3];
                    float scaleOut = (inradius + rounded + aaOffset + _pixelSize) / inradius;
                    float scaleIn = (inradius + holeOffset) / inradius;
                    for (int i = 0; i < 3; i++) {
                        outerCorners[i] = corners[i] * scaleOut;
                        // Offsetting outward the hole corners must stay on the rounded band, offsetting inward the erosion is an exact scale.
                        innerCorners[i] = holeOffset <= 0f ? corners[i] * scaleIn : corners[i] + Vector2.Normalize(corners[i]) * holeOffset;
                    }
                    EmitHollowFrame(center, rotation, outerCorners, innerCorners, VertexShape.Shape.Triangle, fill, border, thickness, corners[0].X, corners[0].Y, aaSize, rounded, corners[1].X, corners[1].Y, corners[2].X, corners[2].Y);
                    if (interior) EmitInterior(center, rotation, innerCorners, fill, aaSize);
                    return;
                }
            }

            // It draws as a plain triangle, through its corners in its own frame.
            float tri = halfWidth / MathF.Sqrt(3f);
            VertexShape v = new(topLeft, new Vector2(-halfWidth1, -incircle1), VertexShape.Shape.Triangle, fill, border, thickness, -halfWidth, -tri, aaSize: Aa(aaSize), rounded: rounded, a: halfWidth, b: -tri, c: 0f, d: 2f * tri, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(halfWidth1, -incircle1));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(halfWidth1, circumcircle1));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-halfWidth1, circumcircle1));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills an equilateral triangle, with no border. See <see cref="DrawEquilateralTriangle"/>.</summary>
        /// <param name="center">Center of the triangle.</param>
        /// <param name="radius">Radius of the circle that fits inside the triangle, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the triangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillEquilateralTriangle(Vector2 center, float radius, Gradient g, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            DrawEquilateralTriangle(center, radius, g, g, 0f, rounded, rotation, aaSize);
        }
        /// <summary>Outlines an equilateral triangle, with nothing inside it. See <see cref="DrawEquilateralTriangle"/>.</summary>
        /// <param name="center">Center of the triangle.</param>
        /// <param name="radius">Radius of the circle that fits inside the triangle, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the triangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderEquilateralTriangle(Vector2 center, float radius, Gradient g, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawEquilateralTriangle(center, radius, Color.Transparent, g, thickness, rounded, rotation, aaSize, dash);
        }

        /// <summary>
        /// Draws a regular star with both a fill and a border. With no rotation, a point faces up.
        /// </summary>
        /// <param name="center">Center of the star.</param>
        /// <param name="points">How many points the star has, at least 2. Two points make a rhombus.</param>
        /// <param name="radius">Distance from the center to the points, in world units.</param>
        /// <param name="innerRadius">
        /// Distance from the center to the dents between the points, in world units, from 0 up to
        /// <paramref name="radius"/>. At <paramref name="radius"/> times the cosine of pi over
        /// <paramref name="points"/>, the dents sit on the lines between the points, which is
        /// <see cref="DrawPolygon"/>'s shape.
        /// </param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the corners that point outward by this many world units. Corners that point inward stay sharp.</param>
        /// <param name="rotation">Angle in radians, around the star's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        public void DrawStar(Vector2 center, int points, float radius, float innerRadius, Gradient fill, Gradient border, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            if (points < 2) throw new ArgumentOutOfRangeException(nameof(points), "A star needs at least 2 points.");
            DrawStarShape(center, points, radius, Math.Clamp(innerRadius, 0f, radius), false, fill, border, thickness, rounded, rotation, aaSize, default);
        }
        /// <summary>Fills a regular star, with no border. See <see cref="DrawStar"/>.</summary>
        /// <param name="center">Center of the star.</param>
        /// <param name="points">How many points the star has, at least 2.</param>
        /// <param name="radius">Distance from the center to the points, in world units.</param>
        /// <param name="innerRadius">Distance from the center to the dents between the points, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rounded">Rounds the corners that point outward by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the star's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillStar(Vector2 center, int points, float radius, float innerRadius, Gradient g, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            DrawStar(center, points, radius, innerRadius, g, g, 0f, rounded, rotation, aaSize);
        }
        /// <summary>Outlines a regular star, with nothing inside it. See <see cref="DrawStar"/>.</summary>
        /// <param name="center">Center of the star.</param>
        /// <param name="points">How many points the star has, at least 2.</param>
        /// <param name="radius">Distance from the center to the points, in world units.</param>
        /// <param name="innerRadius">Distance from the center to the dents between the points, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the corners that point outward by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the star's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void BorderStar(Vector2 center, int points, float radius, float innerRadius, Gradient g, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            DrawStar(center, points, radius, innerRadius, Color.Transparent, g, thickness, rounded, rotation, aaSize);
        }

        /// <summary>
        /// Draws a regular polygon with both a fill and a border. With no rotation, a corner faces up.
        /// </summary>
        /// <param name="center">Center of the polygon.</param>
        /// <param name="sides">How many sides the polygon has, at least 3.</param>
        /// <param name="radius">Distance from the center to the corners, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the polygon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawPolygon(Vector2 center, int sides, float radius, Gradient fill, Gradient border, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            if (sides < 3) throw new ArgumentOutOfRangeException(nameof(sides), "A polygon needs at least 3 sides.");
            DrawStarShape(center, sides, radius, radius * MathF.Cos(MathF.PI / sides), true, fill, border, thickness, rounded, rotation, aaSize, dash);
        }
        /// <summary>Fills a regular polygon, with no border. See <see cref="DrawPolygon"/>.</summary>
        /// <param name="center">Center of the polygon.</param>
        /// <param name="sides">How many sides the polygon has, at least 3.</param>
        /// <param name="radius">Distance from the center to the corners, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rounded">Rounds the corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the polygon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillPolygon(Vector2 center, int sides, float radius, Gradient g, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f) {
            DrawPolygon(center, sides, radius, g, g, 0f, rounded, rotation, aaSize);
        }
        /// <summary>Outlines a regular polygon, with nothing inside it. See <see cref="DrawPolygon"/>.</summary>
        /// <param name="center">Center of the polygon.</param>
        /// <param name="sides">How many sides the polygon has, at least 3.</param>
        /// <param name="radius">Distance from the center to the corners, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the corners by this many world units.</param>
        /// <param name="rotation">Angle in radians, around the polygon's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderPolygon(Vector2 center, int sides, float radius, Gradient g, float thickness = 1f, float rounded = 0f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawPolygon(center, sides, radius, Color.Transparent, g, thickness, rounded, rotation, aaSize, dash);
        }

        // A star and a polygon are one distance field: a polygon is the star whose dents sit on
        // the lines between its points. Every edge line stands the same apothem from the center,
        // so sliding them all in by the rounding is a scale about the center, and the field's
        // rounding dilates it back out.
        private void DrawStarShape(Vector2 center, int points, float radius, float inner, bool polygon, Gradient fill, Gradient border, float thickness, float rounded, float rotation, float aaSize, DashStyle dash) {
            PrepareQuad(fill, border);

            float scale = StarScale(points, radius, inner, polygon, ref rounded, out float apothem);
            float shrunk = apothem - rounded;

            UpdatePixelSize(center, radius);
            float aaOffset = AaOffset(aaSize);

            int count = polygon ? points : 2 * points;
            Span<Vector2> corners = count <= 64 ? stackalloc Vector2[count] : new Vector2[count];
            StarCorners(radius, inner, polygon, corners);

            Vector2 min = new(float.MaxValue);
            Vector2 max = new(float.MinValue);
            foreach (Vector2 c in corners) {
                min = Vector2.Min(min, c);
                max = Vector2.Max(max, c);
            }
            min -= new Vector2(aaOffset);
            max += new Vector2(aaOffset);

            var topLeft = center + min;
            var topRight = center + new Vector2(max.X, min.Y);
            var bottomRight = center + max;
            var bottomLeft = center + new Vector2(min.X, max.Y);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);

            if (polygon && dash.IsEnabled && thickness > 0f) {
                Span<Vector2> outline = count <= 64 ? stackalloc Vector2[count] : new Vector2[count];
                Span<Vector2> splits = count <= 64 ? stackalloc Vector2[count] : new Vector2[count];
                Span<float> radii = count <= 64 ? stackalloc float[count] : new float[count];
                RegularOutline(apothem, MathF.PI / points - MathF.PI * 0.5f, outline, splits);
                radii.Fill(rounded);
                if (EmitDashedOutline(center, rotation, outline, radii, splits, Vector2.Zero, fill, border, thickness, aaOffset, aaSize, dash)) return;
            }

            // The field's own constants: the half sector's cosine and sine, and which way the edge
            // runs from a dent to its point.
            (float sinA, float cosA) = SinCos(MathF.PI / points);
            Vector2 edge = new(radius * cosA - inner, radius * sinA);
            edge = polygon || edge.LengthSquared() == 0f ? Vector2.UnitY : Vector2.Normalize(edge);
            float sector = MathF.Tau / points;
            float r = radius * scale;

            if (shrunk > 0f && Hollows(fill, thickness, out bool interior)) {
                float holeOffset = rounded - thickness - aaOffset - _pixelSize;
                float holeApothem = shrunk + MathF.Min(holeOffset, 0f);
                if (holeApothem > _hollowMinHolePixels * _pixelSize) {
                    Span<Vector2> outerCorners = count <= 64 ? stackalloc Vector2[count] : new Vector2[count];
                    Span<Vector2> innerCorners = count <= 64 ? stackalloc Vector2[count] : new Vector2[count];
                    // Offset in or out, the shrunk star's edges slide along their normals, which
                    // is a scale again.
                    float scaleOut = scale * (shrunk + rounded + aaOffset + _pixelSize) / shrunk;
                    float scaleIn = scale * holeApothem / shrunk;
                    for (int i = 0; i < count; i++) {
                        outerCorners[i] = corners[i] * scaleOut;
                        innerCorners[i] = corners[i] * scaleIn;
                    }
                    EmitHollowFrame(center, rotation, outerCorners, innerCorners, VertexShape.Shape.Star, fill, border, thickness, r, sector, aaSize, rounded, cosA, sinA, edge.X, edge.Y);
                    if (interior) {
                        if (polygon) {
                            EmitInterior(center, rotation, innerCorners, fill, aaSize);
                        } else {
                            // A star's hole isn't convex, but the kite from the center through
                            // each point and the dents either side of it is.
                            Span<Vector2> kite = stackalloc Vector2[4];
                            for (int k = 0; k < count; k += 2) {
                                kite[0] = Vector2.Zero;
                                kite[1] = innerCorners[k == 0 ? count - 1 : k - 1];
                                kite[2] = innerCorners[k];
                                kite[3] = innerCorners[k + 1];
                                EmitInterior(center, rotation, kite, fill, aaSize);
                            }
                        }
                    }
                    return;
                }
            }

            VertexShape v = new(topLeft, min, VertexShape.Shape.Star, fill, border, thickness, r, sector, aaSize: Aa(aaSize), rounded: rounded, a: cosA, b: sinA, c: edge.X, d: edge.Y, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(max.X, min.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, max);
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(min.X, max.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }

        // What a regular star scales by to slide its edges in by the rounding, which can't pass
        // the apothem, how far the edge lines stand from the center. A star with no apothem is
        // all spokes, which any rounding at all shrinks to a point, the same as a sliver of one.
        internal static float StarScale(int points, float radius, float inner, bool polygon, ref float rounded, out float apothem) {
            (float sinA, float cosA) = SinCos(MathF.PI / points);
            if (polygon) {
                apothem = radius * cosA;
            } else {
                float edge = MathF.Sqrt(MathF.Max(radius * radius + inner * inner - 2f * radius * inner * cosA, 0f));
                apothem = edge > 0f ? radius * inner * sinA / edge : 0f;
            }
            if (!(apothem > 0f)) {
                float scale = rounded > 0f ? 0f : 1f;
                apothem = 0f;
                rounded = 0f;
                return scale;
            }
            rounded = Math.Clamp(rounded, 0f, apothem);
            return (apothem - rounded) / apothem;
        }

        // A regular star's corners, clockwise on screen from the point straight up: points and
        // dents in turn, or only the points for a polygon.
        internal static void StarCorners(float radius, float inner, bool polygon, Span<Vector2> corners) {
            int count = corners.Length;
            float step = MathF.Tau / count;
            for (int k = 0; k < count; k++) {
                (float sin, float cos) = SinCos(k * step);
                float reach = polygon || (k & 1) == 0 ? radius : inner;
                corners[k] = new Vector2(sin * reach, -cos * reach);
            }
        }

        /// <summary>Draws a triangle with both a fill and a border. The points can be given in any order.</summary>
        /// <param name="a">First corner.</param>
        /// <param name="b">Second corner.</param>
        /// <param name="c">Third corner.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawTriangle(Vector2 a, Vector2 b, Vector2 c, Gradient fill, Gradient border, float thickness = 1f, float rounded = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            if (IsLocal(fill, border)) GradientToWorld(ref fill, ref border, a, Vector2.Zero, MathF.Atan2(b.Y - a.Y, b.X - a.X));

            UpdatePixelSize(a, b, c, 0f);
            float aaOffset = AaOffset(aaSize);
            // Everything from here on is measured from the triangle's middle, which keeps the
            // shader's coordinates small and exact however far out in the world it sits.
            Vector2 origin = a + ((b - a) + (c - a)) / 3f;
            a -= origin;
            b -= origin;
            c -= origin;
            float winding = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (winding > 0) {
                (b, c) = (c, b);
            }

            float sideA = Vector2.Distance(a, b);
            float sideB = Vector2.Distance(b, c);
            float sideC = Vector2.Distance(c, a);

            float longestSide;

            Vector2 A;
            Vector2 B;
            Vector2 C;

            if (sideA > sideB && sideA > sideC) {
                longestSide = sideA;
                A = a;
                B = b;
            } else if (sideB > sideC) {
                longestSide = sideB;
                A = b;
                B = c;
            } else {
                longestSide = sideC;
                A = c;
                B = a;
            }

            winding = MathF.Abs(winding);
            float height = longestSide > 0f ? winding / longestSide : 0f;

            float offset = aaOffset;

            // The quad stands on the longest side, offset out for AA and reaching back over the
            // opposite vertex. Two directions serve all six corners, where normalizing per corner
            // the way the helpers did took six; the sign flips between them are exact, so the
            // corners land bit for bit where they always did.
            Vector2 uAB = longestSide > 0f ? Vector2.Normalize(B - A) : Vector2.UnitX;
            var D = A - uAB * offset;
            var E = B + uAB * offset;
            Vector2 uDE = Vector2.Normalize(E - D);
            Vector2 nDE = new(-uDE.Y, uDE.X);

            var topLeft = E + nDE * offset;
            var topRight = D + nDE * offset;
            var bottomRight = D - nDE * (height + offset);
            var bottomLeft = E - nDE * (height + offset);

            // Three corners on one line have no incircle, so there is nothing to round.
            float perimeter = sideA + sideB + sideC;
            bool flat = !(winding > 0f);
            float inCenterX = flat ? 0f : (sideB * a.X + sideC * b.X + sideA * c.X) / perimeter;
            float inCenterY = flat ? 0f : (sideB * a.Y + sideC * b.Y + sideA * c.Y) / perimeter;
            float inRadius = flat ? 0f : winding / perimeter;
            if (flat) rounded = 0f;
            float ratioDistance = flat ? 1f : (inRadius - rounded) / inRadius;

            if (ratioDistance < 0.001f) {
                ratioDistance = 0.001f;
                rounded = inRadius - inRadius * ratioDistance;
            }

            if (dash.IsEnabled && thickness > 0f && !flat) {
                // Every triangle's medial axis is the three bisectors meeting at the incenter, so
                // the splits are where the incircle touches each edge. The pieces are laid out
                // around the incenter, which keeps their coordinates small. a, b, c run counter
                // clockwise on screen.
                Vector2 hub = new(inCenterX, inCenterY);
                ReadOnlySpan<Vector2> outline = stackalloc Vector2[] { a - hub, c - hub, b - hub };
                Span<Vector2> splits = stackalloc Vector2[3];
                Span<float> radii = stackalloc float[3];
                for (int k = 0; k < 3; k++) {
                    Vector2 from = outline[k];
                    Vector2 edge = outline[k == 2 ? 0 : k + 1] - from;
                    splits[k] = from - edge * (Vector2.Dot(from, edge) / edge.LengthSquared());
                }
                radii.Fill(rounded);
                if (EmitDashedOutline(origin + hub, 0f, outline, radii, splits, Vector2.Zero, fill, border, thickness, aaOffset, aaSize, dash)) return;
            }

            A = new Vector2(inCenterX + (ratioDistance * (a.X - inCenterX)), inCenterY + (ratioDistance * (a.Y - inCenterY)));
            B = new Vector2(inCenterX + (ratioDistance * (b.X - inCenterX)), inCenterY + (ratioDistance * (b.Y - inCenterY)));
            C = new Vector2(inCenterX + (ratioDistance * (c.X - inCenterX)), inCenterY + (ratioDistance * (c.Y - inCenterY)));

            if (Hollows(fill, thickness, out bool interior)) {
                float inradius = inRadius * ratioDistance;
                float holeOffset = rounded - thickness - aaOffset - _pixelSize;
                if (inradius + MathF.Min(holeOffset, 0f) > _hollowMinHolePixels * _pixelSize) {
                    Vector2 inCenter = new(inCenterX, inCenterY);
                    float scaleOut = (inradius + rounded + aaOffset + _pixelSize) / inradius;
                    float scaleIn = (inradius + holeOffset) / inradius;
                    Span<Vector2> corners = stackalloc Vector2[] { A, C, B }; // Reversed: a, b, c are stored counter clockwise on screen.
                    Span<Vector2> outerCorners = stackalloc Vector2[3];
                    Span<Vector2> innerCorners = stackalloc Vector2[3];
                    for (int i = 0; i < 3; i++) {
                        outerCorners[i] = inCenter + (corners[i] - inCenter) * scaleOut;
                        // Offsetting outward the hole corners must stay on the rounded band, offsetting inward the erosion is an exact scale.
                        innerCorners[i] = holeOffset <= 0f ? inCenter + (corners[i] - inCenter) * scaleIn : corners[i] + Vector2.Normalize(corners[i] - inCenter) * holeOffset;
                    }
                    EmitHollowFrame(origin, 0f, outerCorners, innerCorners, VertexShape.Shape.Triangle, fill, border, thickness, A.X, A.Y, aaSize, rounded, B.X, B.Y, C.X, C.Y);
                    if (interior) EmitInterior(origin, 0f, innerCorners, fill, aaSize);
                    return;
                }
            }

            VertexShape v = new(origin + topLeft, topLeft, VertexShape.Shape.Triangle, fill, border, thickness, A.X, height: A.Y, aaSize: Aa(aaSize), rounded: rounded, a: B.X, b: B.Y, c: C.X, d: C.Y, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], origin + topRight, topRight);
            v.CopyTo(ref _vertices[_vertexCount + 2], origin + bottomRight, bottomRight);
            v.CopyTo(ref _vertices[_vertexCount + 3], origin + bottomLeft, bottomLeft);

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills a triangle, with no border. The points can be given in any order.</summary>
        /// <param name="a">First corner.</param>
        /// <param name="b">Second corner.</param>
        /// <param name="c">Third corner.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillTriangle(Vector2 a, Vector2 b, Vector2 c, Gradient g, float rounded = 0f, float aaSize = 1.5f) {
            DrawTriangle(a, b, c, g, g, 0f, rounded, aaSize);
        }
        /// <summary>Outlines a triangle, with nothing inside it. The points can be given in any order.</summary>
        /// <param name="a">First corner.</param>
        /// <param name="b">Second corner.</param>
        /// <param name="c">Third corner.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rounded">Rounds the three corners by this many world units.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderTriangle(Vector2 a, Vector2 b, Vector2 c, Gradient g, float thickness = 1f, float rounded = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawTriangle(a, b, c, Color.Transparent, g, thickness, rounded, aaSize, dash);
        }

        /// <summary>Draws an ellipse with both a fill and a border.</summary>
        /// <param name="center">Center of the ellipse.</param>
        /// <param name="radius1">Horizontal radius in world units, so half the width.</param>
        /// <param name="radius2">Vertical radius in world units, so half the height.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the ellipse's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawEllipse(Vector2 center, float radius1, float radius2, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            UpdatePixelSize(center, MathF.Max(radius1, radius2));
            float aaOffset = AaOffset(aaSize);

            if (dash.IsEnabled && thickness > 0f) {
                Gradient wf = fill;
                Gradient wb = border;
                GradientToWorld(ref wf, ref wb, center, Vector2.Zero, rotation);
                if (EmitDashedEllipse(center, rotation, radius1, radius2, wf, wb, thickness, aaOffset, aaSize, dash)) return;
            }

            if (Hollows(fill, thickness, out bool interior)) {
                float minAxis = MathF.Min(radius1, radius2);
                float holeMin = minAxis - thickness - aaOffset - _pixelSize;
                if (holeMin > _hollowMinHolePixels * _pixelSize) {
                    GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);
                    Vector2 axes = new(radius1, radius2);
                    // Scaling instead of a fixed offset: the ellipse offset outward by s fits inside the
                    // ellipse scaled by 1 + s / minAxis, and the mirrored bound holds for the hole.
                    EmitHollowAnnulus(center, rotation, Vector2.Zero, 0f, MathF.PI, axes * (holeMin / minAxis), axes * (1f + (aaOffset + _pixelSize) / minAxis), true, VertexShape.Shape.Ellipse, fill, border, thickness, radius1, radius2, aaSize, 0f, 0f, 0f, 0f, 0f, interior: interior);
                    return;
                }
            }

            PrepareQuad(fill, border);

            float radius3 = radius1 + aaOffset; // Account for AA.
            float radius4 = radius2 + aaOffset; // Account for AA.

            var topLeft = center + new Vector2(-radius3, -radius4);
            var topRight = center + new Vector2(radius3, -radius4);
            var bottomRight = center + new Vector2(radius3, radius4);
            var bottomLeft = center + new Vector2(-radius3, radius4);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, rotation);

            VertexShape v = new(topLeft, new Vector2(-radius3, -radius4), VertexShape.Shape.Ellipse, fill, border, thickness, radius1, radius2, aaSize: Aa(aaSize), colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(radius3, -radius4));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(radius3, radius4));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-radius3, radius4));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills an ellipse, with no border.</summary>
        /// <param name="center">Center of the ellipse.</param>
        /// <param name="radius1">Horizontal radius in world units, so half the width.</param>
        /// <param name="radius2">Vertical radius in world units, so half the height.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rotation">Angle in radians, around the ellipse's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillEllipse(Vector2 center, float radius1, float radius2, Gradient g, float rotation = 0f, float aaSize = 1.5f) {
            DrawEllipse(center, radius1, radius2, g, g, 0f, rotation, aaSize);
        }
        /// <summary>Outlines an ellipse, with nothing inside it.</summary>
        /// <param name="center">Center of the ellipse.</param>
        /// <param name="radius1">Horizontal radius in world units, so half the width.</param>
        /// <param name="radius2">Vertical radius in world units, so half the height.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the ellipse's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderEllipse(Vector2 center, float radius1, float radius2, Gradient g, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawEllipse(center, radius1, radius2, Color.Transparent, g, thickness, rotation, aaSize, dash);
        }

        /// <summary>
        /// Draws a rectangle whose corners are cut straight across instead of rounded. Each
        /// chamfer is how far the cut reaches back along both of its edges, so a chamfer of 0
        /// leaves a square corner and the largest one turns a square into a diamond. They are
        /// clamped to half the rectangle's smaller side, the same bound corner radii get.
        /// </summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float converts, so one number cuts all four.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawChamfer(Vector2 xy, Vector2 size, CornerChamfers chamfers, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            float maxC = MathF.Min(size.X, size.Y) / 2f;
            float cTL = MathHelper.Clamp(chamfers.TopLeft,     0f, maxC);
            float cTR = MathHelper.Clamp(chamfers.TopRight,    0f, maxC);
            float cBR = MathHelper.Clamp(chamfers.BottomRight, 0f, maxC);
            float cBL = MathHelper.Clamp(chamfers.BottomLeft,  0f, maxC);

            UpdatePixelSize(xy + size / 2f, (size / 2f).Length());
            float aaOffset = AaOffset(aaSize);
            Vector2 xy1 = xy - new Vector2(aaOffset); // Account for AA.
            Vector2 size1 = size + new Vector2(aaOffset * 2f); // Account for AA.
            Vector2 half = size / 2f;
            Vector2 half1 = half + new Vector2(aaOffset); // Account for AA.

            var topLeft = xy1;
            var topRight = xy1 + new Vector2(size1.X, 0);
            var bottomRight = xy1 + size1;
            var bottomLeft = xy1 + new Vector2(0, size1.Y);

            Vector2 center = xy1 + half1;
            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, xy + half, -half, rotation);

            if (dash.IsEnabled && thickness > 0f && EmitDashedChamfer(center, rotation, half, cTL, cTR, cBR, cBL, fill, border, thickness, aaOffset, aaSize, dash)) return;

            float a = cTR;
            float b = cBR;
            float c = cTL;
            float d = cBL;

            if (Hollows(fill, thickness, out bool interior)) {
                float maxCorner = MathF.Max(MathF.Max(cTL, cTR), MathF.Max(cBR, cBL));
                float inset = thickness + aaOffset + _pixelSize + maxCorner;
                Vector2 hole = new(half.X - inset, half.Y - inset);
                float minHole = _hollowMinHolePixels * _pixelSize;
                if (hole.X > 4f * _pixelSize && hole.Y > 4f * _pixelSize && hole.X * hole.Y > minHole * minHole) {
                    // Offsetting the outline outward by delta keeps its eight edge directions and
                    // slides each cut out by (2 - sqrt(2)) * delta, so the frame's outer ring is
                    // another chamfer box and its corners are the miter points outright. The hole
                    // stays the plain inset box the rounded rectangle uses, which sits inside the
                    // cut outline whatever the four cuts are; the repeated corners leave the four
                    // quads over the cuts as triangles.
                    float delta = aaOffset + _pixelSize;
                    float grow = (2f - MathF.Sqrt(2f)) * delta;
                    Span<Vector2> outerCorners = stackalloc Vector2[8];
                    ChamferCorners(half + new Vector2(delta), cTL + grow, cTR + grow, cBR + grow, cBL + grow, outerCorners);
                    Span<Vector2> innerCorners = stackalloc Vector2[] {
                        new(-hole.X, -hole.Y), new(hole.X, -hole.Y), new(hole.X, -hole.Y), new(hole.X, hole.Y),
                        new(hole.X, hole.Y), new(-hole.X, hole.Y), new(-hole.X, hole.Y), new(-hole.X, -hole.Y),
                    };
                    EmitHollowFrame(center, rotation, outerCorners, innerCorners, VertexShape.Shape.Chamfer, fill, border, thickness, half.X, half.Y, aaSize, 0f, a, b, c, d);
                    if (interior) EmitInterior(center, rotation, innerCorners, fill, aaSize);
                    return;
                }
            }

            VertexShape v = new(topLeft, new Vector2(-half1.X, -half1.Y), VertexShape.Shape.Chamfer, fill, border, thickness, half.X, half.Y, aaSize: Aa(aaSize), rounded: 0f, a: a, b: b, c: c, d: d, colorSpace: ColorSpace, ramps: _ramps);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(half1.X, -half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(half1.X, half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-half1.X, half1.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>
        /// Draws a rectangle whose corners are cut straight across instead of rounded. Each
        /// chamfer is how far the cut reaches back along both of its edges, so a chamfer of 0
        /// leaves a square corner and the largest one turns a square into a diamond. They are
        /// clamped to half the rectangle's smaller side, the same bound corner radii get.
        /// </summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float converts, so one number cuts all four.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">Cuts the border into dashes around the perimeter. The fill is untouched.</param>
        public void DrawChamfer(RectangleF rect, CornerChamfers chamfers, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawChamfer(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), chamfers, fill, border, thickness, rotation, aaSize, dash);
        }
        /// <summary>Fills a chamfered rectangle, with no border. See <see cref="DrawChamfer(Vector2, Vector2, CornerChamfers, Gradient, Gradient, float, float, float, DashStyle)"/>.</summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float cuts all four.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillChamfer(Vector2 xy, Vector2 size, CornerChamfers chamfers, Gradient g, float rotation = 0f, float aaSize = 1.5f) {
            DrawChamfer(xy, size, chamfers, g, g, 0f, rotation, aaSize);
        }
        /// <summary>Fills a chamfered rectangle, with no border. See <see cref="DrawChamfer(Vector2, Vector2, CornerChamfers, Gradient, Gradient, float, float, float, DashStyle)"/>.</summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float cuts all four.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillChamfer(RectangleF rect, CornerChamfers chamfers, Gradient g, float rotation = 0f, float aaSize = 1.5f) {
            FillChamfer(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), chamfers, g, rotation, aaSize);
        }
        /// <summary>Outlines a chamfered rectangle, with nothing inside it. See <see cref="DrawChamfer(Vector2, Vector2, CornerChamfers, Gradient, Gradient, float, float, float, DashStyle)"/>.</summary>
        /// <param name="xy">Top left corner of the rectangle.</param>
        /// <param name="size">Width and height in world units.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float cuts all four.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderChamfer(Vector2 xy, Vector2 size, CornerChamfers chamfers, Gradient g, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawChamfer(xy, size, chamfers, Color.Transparent, g, thickness, rotation, aaSize, dash);
        }
        /// <summary>Outlines a chamfered rectangle, with nothing inside it. See <see cref="DrawChamfer(Vector2, Vector2, CornerChamfers, Gradient, Gradient, float, float, float, DashStyle)"/>.</summary>
        /// <param name="rect">Where the rectangle sits and how large it is, in world units. A <see cref="Rectangle"/> converts.</param>
        /// <param name="chamfers">How far each corner is cut back. A single float cuts all four.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the rectangle's center.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the outline into dashes around the perimeter.</param>
        public void BorderChamfer(RectangleF rect, CornerChamfers chamfers, Gradient g, float thickness = 1f, float rotation = 0f, float aaSize = 1.5f, DashStyle dash = default) {
            BorderChamfer(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), chamfers, g, thickness, rotation, aaSize, dash);
        }

        // The blurred shapes are their own family rather than a parameter on the ones above,
        // because a blur only factors out of the convolution while the color is constant: the
        // moment a gradient, a border or a dash varies the color along the contour, blurring the
        // silhouette stops being the same thing as blurring the shape. Taking a flat Color is what
        // states that, and it is what frees the gradient channels the flag reads over.
        // They ride the same vertex buffer, technique and draw call as everything else, so the
        // batch never breaks on a shadow.

        // Three sigma is where the Gaussian tail drops under half of an 8 bit alpha step, which is
        // also where the shader stops shading, so the quad is built to exactly that reach.
        private const float _blurReach = 3f;

        // A blur under half a pixel cannot be resolved, and the shader clamps it there. Flooring
        // the same way on this side is what keeps the quad from being built smaller than the
        // profile that ends up drawn, which would clip the falloff at the quad edge.
        private float BlurSigma(float blur) {
            return MathF.Max(blur, 0.5f * _pixelSize);
        }

        /// <summary>
        /// Fills a circle whose edge falls off as a Gaussian of standard deviation
        /// <paramref name="blur"/>, measured in world units. The falloff is symmetric about the
        /// contour, so the circle softens without growing, and it scales with the view the way the
        /// shape does rather than staying a fixed number of pixels wide.
        /// </summary>
        public void FillCircleBlurred(Vector2 center, float radius, Color color, float blur) {
            DrawCircleBlurred(center, radius, color, blur, 0f);
        }
        /// <summary>
        /// Draws a blurred circular outline of the given thickness, measured inward from the edge,
        /// with nothing inside it. See <see cref="FillCircleBlurred"/>. A band thinner than the
        /// blur dims as it smears into itself, the way a real blur of a thin ring does. It only
        /// becomes a fill once the thickness clears the radius by a few blur widths: at exactly
        /// the radius the band's inner edge has collapsed to a point at the center, and that
        /// point's own blur is still taken out of it.
        /// </summary>
        public void BorderCircleBlurred(Vector2 center, float radius, Color color, float blur, float thickness = 1f) {
            DrawCircleBlurred(center, radius, color, blur, MathF.Max(thickness, 0f));
        }
        private void DrawCircleBlurred(Vector2 center, float radius, Color color, float blur, float thickness) {
            UpdatePixelSize(center, radius);
            PrepareQuad();

            float sigma = BlurSigma(blur);
            float reach = radius + _blurReach * sigma;

            var topLeft = center + new Vector2(-reach);
            var topRight = center + new Vector2(reach, -reach);
            var bottomRight = center + new Vector2(reach);
            var bottomLeft = center + new Vector2(-reach, reach);

            VertexShape v = new(topLeft, new Vector2(-reach, -reach), VertexShape.Shape.Circle, color, color, thickness, radius, colorSpace: ColorSpace, ramps: _ramps, blur: sigma);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(reach, -reach));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(reach, reach));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-reach, reach));

            _vertexCount += 4;
            _indexCount += 6;
        }

        /// <summary>
        /// Fills an ellipse whose edge falls off as a Gaussian of standard deviation
        /// <paramref name="blur"/>, measured in world units. See <see cref="FillCircleBlurred"/>.
        /// </summary>
        /// <param name="center">Center of the ellipse.</param>
        /// <param name="radius1">Horizontal radius in world units, so half the width.</param>
        /// <param name="radius2">Vertical radius in world units, so half the height.</param>
        /// <param name="color">Flat color to fill with. A blur only factors out while the color is constant.</param>
        /// <param name="blur">Standard deviation of the edge's Gaussian falloff, in world units.</param>
        /// <param name="rotation">Angle in radians, around the ellipse's center.</param>
        public void FillEllipseBlurred(Vector2 center, float radius1, float radius2, Color color, float blur, float rotation = 0f) {
            DrawEllipseBlurred(center, radius1, radius2, color, blur, 0f, rotation);
        }
        /// <summary>
        /// Draws a blurred elliptical outline of the given thickness with nothing inside it. See
        /// <see cref="BorderCircleBlurred"/>. The band is measured by offsetting the ellipse's
        /// distance field inward, which is the same approximation the unblurred border makes.
        /// </summary>
        /// <param name="center">Center of the ellipse.</param>
        /// <param name="radius1">Horizontal radius in world units, so half the width.</param>
        /// <param name="radius2">Vertical radius in world units, so half the height.</param>
        /// <param name="color">Flat color of the outline. A blur only factors out while the color is constant.</param>
        /// <param name="blur">Standard deviation of the edge's Gaussian falloff, in world units.</param>
        /// <param name="thickness">Size of the outline in world units, measured inward from the edge.</param>
        /// <param name="rotation">Angle in radians, around the ellipse's center.</param>
        public void BorderEllipseBlurred(Vector2 center, float radius1, float radius2, Color color, float blur, float thickness = 1f, float rotation = 0f) {
            DrawEllipseBlurred(center, radius1, radius2, color, blur, MathF.Max(thickness, 0f), rotation);
        }
        private void DrawEllipseBlurred(Vector2 center, float radius1, float radius2, Color color, float blur, float thickness, float rotation) {
            UpdatePixelSize(center, MathF.Max(radius1, radius2));
            PrepareQuad();

            float sigma = BlurSigma(blur);
            float reachX = radius1 + _blurReach * sigma;
            float reachY = radius2 + _blurReach * sigma;

            var topLeft = center + new Vector2(-reachX, -reachY);
            var topRight = center + new Vector2(reachX, -reachY);
            var bottomRight = center + new Vector2(reachX, reachY);
            var bottomLeft = center + new Vector2(-reachX, reachY);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            VertexShape v = new(topLeft, new Vector2(-reachX, -reachY), VertexShape.Shape.Ellipse, color, color, thickness, radius1, radius2, colorSpace: ColorSpace, ramps: _ramps, blur: sigma);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(reachX, -reachY));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(reachX, reachY));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-reachX, reachY));

            _vertexCount += 4;
            _indexCount += 6;
        }

        /// <summary>
        /// Fills a rectangle whose edge falls off as a Gaussian of standard deviation
        /// <paramref name="blur"/>, measured in world units. See <see cref="FillCircleBlurred"/>.
        /// A corner tighter than the blur reads slightly too solid, since the profile is the exact
        /// blur of a straight edge and a corner loses more of itself than a straight edge does.
        /// </summary>
        public void FillRectangleBlurred(Vector2 xy, Vector2 size, Color color, float blur, CornerRadii cornerRadii = default, float rotation = 0f) {
            DrawRectangleBlurred(xy, size, color, blur, 0f, cornerRadii, rotation);
        }
        /// <inheritdoc cref="FillRectangleBlurred(Vector2, Vector2, Color, float, CornerRadii, float)"/>
        public void FillRectangleBlurred(RectangleF rect, Color color, float blur, CornerRadii cornerRadii = default, float rotation = 0f) {
            FillRectangleBlurred(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), color, blur, cornerRadii, rotation);
        }
        /// <summary>
        /// Draws a blurred rectangular outline of the given thickness with nothing inside it. See
        /// <see cref="BorderCircleBlurred"/>.
        /// </summary>
        public void BorderRectangleBlurred(Vector2 xy, Vector2 size, Color color, float blur, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f) {
            DrawRectangleBlurred(xy, size, color, blur, MathF.Max(thickness, 0f), cornerRadii, rotation);
        }
        /// <inheritdoc cref="BorderRectangleBlurred(Vector2, Vector2, Color, float, float, CornerRadii, float)"/>
        public void BorderRectangleBlurred(RectangleF rect, Color color, float blur, float thickness = 1f, CornerRadii cornerRadii = default, float rotation = 0f) {
            BorderRectangleBlurred(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), color, blur, thickness, cornerRadii, rotation);
        }
        private void DrawRectangleBlurred(Vector2 xy, Vector2 size, Color color, float blur, float thickness, CornerRadii cornerRadii, float rotation) {
            UpdatePixelSize(xy + size / 2f, (size / 2f).Length());
            PrepareQuad();

            float maxR = MathF.Min(size.X, size.Y) / 2f;
            float rTL = MathHelper.Clamp(cornerRadii.TopLeft,     0f, maxR);
            float rTR = MathHelper.Clamp(cornerRadii.TopRight,    0f, maxR);
            float rBR = MathHelper.Clamp(cornerRadii.BottomRight, 0f, maxR);
            float rBL = MathHelper.Clamp(cornerRadii.BottomLeft,  0f, maxR);

            float sigma = BlurSigma(blur);
            float reach = _blurReach * sigma;
            Vector2 half = size / 2f;
            Vector2 half1 = half + new Vector2(reach);
            Vector2 xy1 = xy - new Vector2(reach);
            Vector2 size1 = size + new Vector2(reach * 2f);

            var topLeft = xy1;
            var topRight = xy1 + new Vector2(size1.X, 0);
            var bottomRight = xy1 + size1;
            var bottomLeft = xy1 + new Vector2(0, size1.Y);

            Vector2 center = xy1 + half1;
            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            VertexShape v = new(topLeft, new Vector2(-half1.X, -half1.Y), VertexShape.Shape.Rectangle, color, color, thickness, half.X, half.Y, rounded: 0f, a: rTR, b: rBR, c: rTL, d: rBL, colorSpace: ColorSpace, ramps: _ramps, blur: sigma);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(half1.X, -half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(half1.X, half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-half1.X, half1.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }

        /// <summary>
        /// Fills a chamfered rectangle whose edge falls off as a Gaussian of standard deviation
        /// <paramref name="blur"/>, measured in world units. See <see cref="FillCircleBlurred"/>.
        /// A corner tighter than the blur reads slightly too solid, the same way a rectangle's does.
        /// </summary>
        public void FillChamferBlurred(Vector2 xy, Vector2 size, CornerChamfers chamfers, Color color, float blur, float rotation = 0f) {
            DrawChamferBlurred(xy, size, chamfers, color, blur, 0f, rotation);
        }
        /// <inheritdoc cref="FillChamferBlurred(Vector2, Vector2, CornerChamfers, Color, float, float)"/>
        public void FillChamferBlurred(RectangleF rect, CornerChamfers chamfers, Color color, float blur, float rotation = 0f) {
            FillChamferBlurred(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), chamfers, color, blur, rotation);
        }
        /// <summary>
        /// Draws a blurred chamfered outline of the given thickness with nothing inside it. See
        /// <see cref="BorderCircleBlurred"/>.
        /// </summary>
        public void BorderChamferBlurred(Vector2 xy, Vector2 size, CornerChamfers chamfers, Color color, float blur, float thickness = 1f, float rotation = 0f) {
            DrawChamferBlurred(xy, size, chamfers, color, blur, MathF.Max(thickness, 0f), rotation);
        }
        /// <inheritdoc cref="BorderChamferBlurred(Vector2, Vector2, CornerChamfers, Color, float, float, float)"/>
        public void BorderChamferBlurred(RectangleF rect, CornerChamfers chamfers, Color color, float blur, float thickness = 1f, float rotation = 0f) {
            BorderChamferBlurred(new Vector2(rect.X, rect.Y), new Vector2(rect.Width, rect.Height), chamfers, color, blur, thickness, rotation);
        }
        private void DrawChamferBlurred(Vector2 xy, Vector2 size, CornerChamfers chamfers, Color color, float blur, float thickness, float rotation) {
            UpdatePixelSize(xy + size / 2f, (size / 2f).Length());
            PrepareQuad();

            float maxC = MathF.Min(size.X, size.Y) / 2f;
            float cTL = MathHelper.Clamp(chamfers.TopLeft,     0f, maxC);
            float cTR = MathHelper.Clamp(chamfers.TopRight,    0f, maxC);
            float cBR = MathHelper.Clamp(chamfers.BottomRight, 0f, maxC);
            float cBL = MathHelper.Clamp(chamfers.BottomLeft,  0f, maxC);

            float sigma = BlurSigma(blur);
            float reach = _blurReach * sigma;
            Vector2 half = size / 2f;
            Vector2 half1 = half + new Vector2(reach);
            Vector2 xy1 = xy - new Vector2(reach);
            Vector2 size1 = size + new Vector2(reach * 2f);

            var topLeft = xy1;
            var topRight = xy1 + new Vector2(size1.X, 0);
            var bottomRight = xy1 + size1;
            var bottomLeft = xy1 + new Vector2(0, size1.Y);

            Vector2 center = xy1 + half1;
            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            VertexShape v = new(topLeft, new Vector2(-half1.X, -half1.Y), VertexShape.Shape.Chamfer, color, color, thickness, half.X, half.Y, rounded: 0f, a: cTR, b: cBR, c: cTL, d: cBL, colorSpace: ColorSpace, ramps: _ramps, blur: sigma);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(half1.X, -half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(half1.X, half1.Y));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-half1.X, half1.Y));

            _vertexCount += 4;
            _indexCount += 6;
        }

        /// <summary>
        /// Fills a line whose edge falls off as a Gaussian of standard deviation
        /// <paramref name="blur"/>, measured in world units. See <see cref="FillCircleBlurred"/>.
        /// The ends are round, so this is the blur of a capsule.
        /// </summary>
        public void FillLineBlurred(Vector2 a, Vector2 b, float radius, Color color, float blur) {
            DrawLineBlurred(a, b, radius, radius, color, blur, 0f);
        }
        /// <summary>
        /// Fills a line whose half width runs from <paramref name="radiusA"/> at one end to
        /// <paramref name="radiusB"/> at the other, so a soft stroke can swell and taper. The
        /// shape is the hull of the two end circles, the same one a path segment draws between
        /// two points of different radius. See <see cref="FillCircleBlurred"/>.
        /// </summary>
        public void FillLineBlurred(Vector2 a, Vector2 b, float radiusA, float radiusB, Color color, float blur) {
            DrawLineBlurred(a, b, radiusA, radiusB, color, blur, 0f);
        }
        /// <summary>
        /// Draws a blurred line's outline, of the given thickness measured inward from the edge,
        /// with nothing inside it. See <see cref="BorderCircleBlurred"/>.
        /// </summary>
        public void BorderLineBlurred(Vector2 a, Vector2 b, float radius, Color color, float blur, float thickness = 1f) {
            DrawLineBlurred(a, b, radius, radius, color, blur, MathF.Max(thickness, 0f));
        }
        /// <summary>
        /// Draws a tapering blurred line's outline, of the given thickness measured inward from the
        /// edge, with nothing inside it. See <see cref="BorderCircleBlurred"/>.
        /// </summary>
        public void BorderLineBlurred(Vector2 a, Vector2 b, float radiusA, float radiusB, Color color, float blur, float thickness = 1f) {
            DrawLineBlurred(a, b, radiusA, radiusB, color, blur, MathF.Max(thickness, 0f));
        }
        private void DrawLineBlurred(Vector2 a, Vector2 b, float radiusA, float radiusB, Color color, float blur, float thickness) {
            float wide = MathF.Max(radiusA, radiusB);
            if (a == b) {
                DrawCircleBlurred(a, wide, color, blur, thickness);
                return;
            }

            UpdatePixelSize(a, b, wide);
            PrepareQuad();

            float sigma = BlurSigma(blur);
            float reach = _blurReach * sigma;
            float length = Vector2.Distance(a, b);
            (float sinL, float cosL) = SinCos(MathF.Atan2(b.Y - a.Y, b.X - a.X));
            Vector2 dir = new(cosL, sinL);
            Vector2 perp = new(-sinL, cosL);

            // Both end circles, however far one reaches past the other: with a taper steeper than
            // the line is long the hull is the bigger circle alone, and it can swallow the far end.
            float back = MathF.Min(-radiusA, length - radiusB) - reach;
            float front = MathF.Max(radiusA, length + radiusB) + reach;
            float half = wide + reach;

            Vector2 topLeft = a + dir * back - perp * half;
            Vector2 topRight = a + dir * front - perp * half;
            Vector2 bottomRight = a + dir * front + perp * half;
            Vector2 bottomLeft = a + dir * back + perp * half;

            // Same channels a plain line uses, with the far end's half width in the third spare
            // slot. Matching radii there is what asks for the capsule, and the shader answers a
            // taper with the two circles' hull instead, dropping the rounding it has folded in.
            VertexShape v = new(topLeft, new Vector2(back, -half), VertexShape.Shape.Line, color, color, thickness, radiusA, length, rounded: radiusA, c: radiusB, colorSpace: ColorSpace, ramps: _ramps, blur: sigma);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(front, -half));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(front, half));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(back, half));

            _vertexCount += 4;
            _indexCount += 6;
        }

        /// <summary>
        /// Draws an arc with both a fill and a border. An arc is a stroke that follows a circle,
        /// with rounded end caps. For flat caps, use <see cref="DrawRing"/>.
        /// </summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the arc starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the arc ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">
        /// Cuts the whole stroke into dashes along its centerline, so each dash keeps its own fill,
        /// border and caps.
        /// </param>
        public void DrawArc(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient fill, Gradient border, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            float angleSize = MathF.Abs(Mod((angle2 - angle1) * 0.5f + MathF.PI, MathF.PI * 2f) - MathF.PI);
            float sin = MathF.Sin(angleSize);
            float cos = MathF.Cos(angleSize);

            // The arc is dashed along its centerline like a curved line, caps included.
            ResolvedDash rd = dash.Resolve(2f * angleSize * radius1, closed: false);
            float dashHeight = rd.TypeDigit > 0 ? rd.Period : 1f;

            UpdatePixelSize(center, radius1 + radius2);
            float aaOffset = AaOffset(aaSize);
            float rotation = (angle1 + angle2 - MathF.PI) * 0.5f;

            float holeRadius = radius1 - radius2 - aaOffset - _pixelSize;
            if (holeRadius > _hollowMinHolePixels * _pixelSize) {
                GradientToWorld(ref fill, ref border, center, Vector2.Zero, angle1);
                // Round caps and their AA fringe swing at most this far past the end angles.
                float capMargin = MathF.Asin(MathF.Min((radius2 + aaOffset + _pixelSize) / holeRadius, 1f));
                float halfSpan = angleSize + capMargin;
                bool wrap = halfSpan >= MathF.PI;
                EmitHollowAnnulus(center, rotation, Vector2.Zero, 0f, wrap ? MathF.PI : halfSpan, new Vector2(holeRadius), new Vector2(radius1 + radius2 + aaOffset + _pixelSize), wrap, VertexShape.Shape.Arc, fill, border, thickness, radius1, dashHeight, aaSize, rd.Start, sin, cos, radius2, rd.Frac, rd.TypeDigit);
                return;
            }

            float radius3 = radius1 + radius2 + aaOffset; // Account for AA.

            var topLeft = center + new Vector2(-radius3);
            var topRight = center + new Vector2(radius3, -radius3);
            var bottomRight = center + new Vector2(radius3);
            var bottomLeft = center + new Vector2(-radius3, radius3);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, angle1);

            VertexShape v = new(topLeft, new Vector2(-radius3, -radius3), VertexShape.Shape.Arc, fill, border, thickness, radius1, height: dashHeight, aaSize: Aa(aaSize), rounded: rd.Start, a: sin, b: cos, c: radius2, d: rd.Frac, colorSpace: ColorSpace, ramps: _ramps, dash: rd.TypeDigit);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(radius3, -radius3));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(radius3, radius3));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-radius3, radius3));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills an arc, with no border. See <see cref="DrawArc"/>.</summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the arc starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the arc ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its centerline.</param>
        public void FillArc(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient g, float aaSize = 1.5f, DashStyle dash = default) {
            DrawArc(center, angle1, angle2, radius1, radius2, g, g, 0f, aaSize, dash);
        }
        /// <summary>Outlines an arc, with nothing inside it. See <see cref="DrawArc"/>.</summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the arc starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the arc ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its centerline, each one outlined on its own.</param>
        public void BorderArc(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient g, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawArc(center, angle1, angle2, radius1, radius2, Color.Transparent, g, thickness, aaSize, dash);
        }

        /// <summary>
        /// Draws a ring with both a fill and a border. A ring is the same as an arc except that the
        /// end caps are flat. A full turn has no caps at all.
        /// </summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the ring starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the ring ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        /// <param name="dash">
        /// Cuts the whole stroke into dashes along its centerline, so each dash keeps its own fill
        /// and border. The dashes end flat like the ring itself.
        /// </param>
        public void DrawRing(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient fill, Gradient border, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            PrepareQuad(fill, border);

            float angleSize = MathF.Abs(Mod((angle2 - angle1) * 0.5f + MathF.PI, MathF.PI * 2f) - MathF.PI);

            float cos = MathF.Cos(angleSize);
            // A full turn has no caps, and the shader reads a sine of zero as saying so. Pinning
            // it here rather than trusting MathF.Sin of a float pi, which lands a hair either
            // side of zero depending on the runtime. See RingSDF.
            float sin = angleSize >= MathF.PI ? 0f : MathF.Sin(angleSize);

            // The ring band is dashed along its centerline; the dashes end flat like the ring itself.
            ResolvedDash rd = dash.Resolve(2f * angleSize * radius1, closed: false);
            float dashHeight = rd.TypeDigit > 0 ? rd.Period : 1f;

            UpdatePixelSize(center, radius1 + radius2);
            float aaOffset = AaOffset(aaSize);
            float rotation = (angle1 + angle2 - MathF.PI) * 0.5f;

            // radius2 is the band's half thickness, the same as an arc's, see RingSDF.
            float holeRadius = radius1 - radius2 - aaOffset - _pixelSize;
            if (holeRadius > _hollowMinHolePixels * _pixelSize) {
                GradientToWorld(ref fill, ref border, center, Vector2.Zero, angle1);
                // Flat caps only swing past the end angles by their AA fringe.
                float capMargin = MathF.Asin(MathF.Min((aaOffset + _pixelSize) / holeRadius, 1f));
                float halfSpan = angleSize + capMargin;
                bool wrap = halfSpan >= MathF.PI;
                EmitHollowAnnulus(center, rotation, Vector2.Zero, 0f, wrap ? MathF.PI : halfSpan, new Vector2(holeRadius), new Vector2(radius1 + radius2 + aaOffset + _pixelSize), wrap, VertexShape.Shape.Ring, fill, border, thickness, radius1, dashHeight, aaSize, rd.Start, cos, sin, radius2, rd.Frac, rd.TypeDigit);
                return;
            }

            float radius3 = radius1 + radius2 + aaOffset; // Account for AA.

            var topLeft = center + new Vector2(-radius3);
            var topRight = center + new Vector2(radius3, -radius3);
            var bottomRight = center + new Vector2(radius3);
            var bottomLeft = center + new Vector2(-radius3, radius3);

            if (rotation != 0f) {
                RotateQuad(ref topLeft, ref topRight, ref bottomRight, ref bottomLeft, center, rotation);
            }

            GradientToWorld(ref fill, ref border, center, Vector2.Zero, angle1);

            VertexShape v = new(topLeft, new Vector2(-radius3, -radius3), VertexShape.Shape.Ring, fill, border, thickness, radius1, height: dashHeight, aaSize: Aa(aaSize), rounded: rd.Start, a: cos, b: sin, c: radius2, d: rd.Frac, colorSpace: ColorSpace, ramps: _ramps, dash: rd.TypeDigit);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, new Vector2(radius3, -radius3));
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, new Vector2(radius3, radius3));
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, new Vector2(-radius3, radius3));

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Fills a ring, with no border. See <see cref="DrawRing"/>.</summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the ring starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the ring ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its centerline.</param>
        public void FillRing(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient g, float aaSize = 1.5f, DashStyle dash = default) {
            DrawRing(center, angle1, angle2, radius1, radius2, g, g, 0f, aaSize, dash);
        }
        /// <summary>Outlines a ring, with nothing inside it. See <see cref="DrawRing"/>.</summary>
        /// <param name="center">Center of the circle the stroke follows.</param>
        /// <param name="angle1">Where the ring starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the ring ends, in radians.</param>
        /// <param name="radius1">Radius of the circle the stroke follows, in world units.</param>
        /// <param name="radius2">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes along its centerline, each one outlined on its own.</param>
        public void BorderRing(Vector2 center, float angle1, float angle2, float radius1, float radius2, Gradient g, float thickness = 1f, float aaSize = 1.5f, DashStyle dash = default) {
            DrawRing(center, angle1, angle2, radius1, radius2, Color.Transparent, g, thickness, aaSize, dash);
        }

        /// <summary>
        /// Draws a pie with both a fill and a border: the slice of a circle between two angles,
        /// reaching in to the center. A full turn is the whole circle.
        /// </summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="angle1">Where the slice starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the slice ends, in radians.</param>
        /// <param name="radius">Radius of the circle, in world units.</param>
        /// <param name="fill">Color or gradient inside the border.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels. Lower is sharper.</param>
        public void DrawPie(Vector2 center, float angle1, float angle2, float radius, Gradient fill, Gradient border, float thickness = 1f, float aaSize = 1.5f) {
            // A pie is a ring whose band reaches from the center to the rim. A full turn has no
            // sides, so it would only keep the ring's inner edge, a point at the center, which
            // a border would show as a dot.
            if (MathF.Abs(Mod((angle2 - angle1) * 0.5f + MathF.PI, MathF.PI * 2f) - MathF.PI) >= MathF.PI) {
                DrawCircle(center, radius, fill, border, thickness, angle1, aaSize);
                return;
            }
            DrawRing(center, angle1, angle2, radius * 0.5f, radius * 0.5f, fill, border, thickness, aaSize);
        }
        /// <summary>Fills a pie, with no border. See <see cref="DrawPie"/>.</summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="angle1">Where the slice starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the slice ends, in radians.</param>
        /// <param name="radius">Radius of the circle, in world units.</param>
        /// <param name="g">Color or gradient to fill with.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void FillPie(Vector2 center, float angle1, float angle2, float radius, Gradient g, float aaSize = 1.5f) {
            DrawPie(center, angle1, angle2, radius, g, g, 0f, aaSize);
        }
        /// <summary>Outlines a pie, with nothing inside it. See <see cref="DrawPie"/>.</summary>
        /// <param name="center">Center of the circle.</param>
        /// <param name="angle1">Where the slice starts, in radians. 0 points right and angles increase clockwise.</param>
        /// <param name="angle2">Where the slice ends, in radians.</param>
        /// <param name="radius">Radius of the circle, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        public void BorderPie(Vector2 center, float angle1, float angle2, float radius, Gradient g, float thickness = 1f, float aaSize = 1.5f) {
            DrawPie(center, angle1, angle2, radius, Color.Transparent, g, thickness, aaSize);
        }

        /// <summary>
        /// Draws a texture through a world matrix, which is what every other Draw overload builds.
        /// The matrix transforms a 1x1 quad, so it reaches further than the SpriteBatch API does.
        /// The batch draws with a single texture slot, so switching textures costs a draw call.
        /// Group draw calls by texture, or pack an atlas and use the source overloads.
        /// </summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="world">Transform applied to a 1x1 quad to place it in the world.</param>
        /// <param name="source">Transform applied to a 1x1 quad to pick the part of the texture to read, in pixels. Null reads all of it.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA. Null leaves it alone.</param>
        public void Draw(Texture2D texture, Matrix3x2 world, Matrix3x2? source = null, Color? mask = null) {
            PrepareQuad();
            UseTexture(texture);

            Vector2 topLeft;
            Vector2 topRight;
            Vector2 bottomRight;
            Vector2 bottomLeft;
            if (source == null) {
                // The whole texture, whose corners GetUV would only divide back to the unit
                // square; a size over itself is exactly 1, so this is the same four numbers.
                topLeft = new Vector2(0f, 0f);
                topRight = new Vector2(1f, 0f);
                bottomRight = new Vector2(1f, 1f);
                bottomLeft = new Vector2(0f, 1f);
            } else {
                topLeft = GetUV(texture, Vector2.Transform(new Vector2(0f, 0f), source.Value));
                topRight = GetUV(texture, Vector2.Transform(new Vector2(1f, 0f), source.Value));
                bottomRight = GetUV(texture, Vector2.Transform(new Vector2(1f, 1f), source.Value));
                bottomLeft = GetUV(texture, Vector2.Transform(new Vector2(0, 1f), source.Value));
            }

            Vector2 wTopLeft = Vector2.Transform(new Vector2(0, 0), world);
            Vector2 wTopRight = Vector2.Transform(new Vector2(1f, 0), world);
            Vector2 wBottomRight = Vector2.Transform(new Vector2(1f, 1f), world);
            Vector2 wBottomLeft = Vector2.Transform(new Vector2(0, 1f), world);

            Gradient g = new(Vector2.Zero, mask ?? Color.White, Vector2.Zero, mask ?? Color.White, Gradient.Shape.None);

            VertexShape v = new(wTopLeft, topLeft, VertexShape.Shape.Texture, g, g, 0f, 1f);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], wTopRight, topRight);
            v.CopyTo(ref _vertices[_vertexCount + 2], wBottomRight, bottomRight);
            v.CopyTo(ref _vertices[_vertexCount + 3], wBottomLeft, bottomLeft);

            _vertexCount += 4;
            _indexCount += 6;
        }
        /// <summary>Draws a texture at its own size.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the texture's top left corner goes.</param>
        public void Draw(Texture2D texture, Vector2 xy) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(xy));
        }
        /// <summary>Draws a texture at its own size, tinted.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the texture's top left corner goes.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        public void Draw(Texture2D texture, Vector2 xy, Color mask) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(xy), mask: mask);
        }
        /// <summary>Draws part of a texture at that part's own size.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the top left corner goes.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        public void Draw(Texture2D texture, Vector2 xy, RectangleF source, Color mask) {
            Draw(texture, Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(xy), Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }
        /// <summary>Draws a texture rotated and scaled around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on each axis.</param>
        public void Draw(Texture2D texture, Vector2 xy, Color mask, float rotation, Vector2 origin, Vector2 scale) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(xy), Matrix3x2.CreateScale(texture.Width, texture.Height), mask: mask);
        }
        /// <summary>Draws a texture rotated and scaled evenly around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on both axes.</param>
        public void Draw(Texture2D texture, Vector2 xy, Color mask, float rotation, Vector2 origin, float scale) {
            Draw(texture, xy, mask, rotation, origin, new Vector2(scale));
        }
        /// <summary>Draws part of a texture rotated and scaled around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on each axis.</param>
        public void Draw(Texture2D texture, Vector2 xy, RectangleF source, Color mask, float rotation, Vector2 origin, Vector2 scale) {
            Draw(texture, Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(xy), Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }
        /// <summary>Draws part of a texture rotated and scaled evenly around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on both axes.</param>
        public void Draw(Texture2D texture, Vector2 xy, RectangleF source, Color mask, float rotation, Vector2 origin, float scale) {
            Draw(texture, xy, source, mask, rotation, origin, new Vector2(scale));
        }
        /// <summary>Draws a texture rotated, scaled and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on each axis.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, Vector2 xy, Color mask, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(xy), (effects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically)) != 0 ? Matrix3x2.CreateScale(1f) * Matrix3x2.CreateTranslation(-0.5f, -0.5f) * Matrix3x2.CreateScale((effects & SpriteEffects.FlipHorizontally) != 0 ? -1f : 1f, (effects & SpriteEffects.FlipVertically) != 0 ? -1f : 1f) * Matrix3x2.CreateTranslation(0.5f, 0.5f) * Matrix3x2.CreateScale(texture.Width, texture.Height) : Matrix3x2.CreateScale(texture.Width, texture.Height), mask: mask);
        }
        /// <summary>Draws a texture rotated, scaled evenly and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on both axes.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, Vector2 xy, Color mask, float rotation, Vector2 origin, float scale, SpriteEffects effects) {
            Draw(texture, xy, mask, rotation, origin, new Vector2(scale), effects);
        }
        /// <summary>Draws part of a texture rotated, scaled and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on each axis.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, Vector2 xy, RectangleF source, Color mask, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects) {
            Draw(texture, Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(xy), (effects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically)) != 0 ? Matrix3x2.CreateScale(1f) * Matrix3x2.CreateTranslation(-0.5f, -0.5f) * Matrix3x2.CreateScale((effects & SpriteEffects.FlipHorizontally) != 0 ? -1f : 1f, (effects & SpriteEffects.FlipVertically) != 0 ? -1f : 1f) * Matrix3x2.CreateTranslation(0.5f, 0.5f) * Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position) : Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }
        /// <summary>Draws part of a texture rotated, scaled evenly and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="xy">Where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation and scaling turn around, in texture pixels.</param>
        /// <param name="scale">Scale on both axes.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, Vector2 xy, RectangleF source, Color mask, float rotation, Vector2 origin, float scale, SpriteEffects effects) {
            Draw(texture, xy, source, mask, rotation, origin, new Vector2(scale), effects);
        }
        /// <summary>Draws a texture stretched to fill a rectangle.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units.</param>
        public void Draw(Texture2D texture, RectangleF destination) {
            Draw(texture, Matrix3x2.CreateScale(destination.Width, destination.Height) * Matrix3x2.CreateTranslation(destination.Position));
        }
        /// <summary>Draws a texture stretched to fill a rectangle, tinted.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        public void Draw(Texture2D texture, RectangleF destination, Color mask) {
            Draw(texture, Matrix3x2.CreateScale(destination.Width, destination.Height) * Matrix3x2.CreateTranslation(destination.Position), mask: mask);
        }
        /// <summary>Draws part of a texture stretched to fill a rectangle.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        public void Draw(Texture2D texture, RectangleF destination, RectangleF source, Color mask) {
            Draw(texture, Matrix3x2.CreateScale(destination.Width, destination.Height) * Matrix3x2.CreateTranslation(destination.Position), Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }
        /// <summary>Draws a texture stretched to fill a rectangle, rotated around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units. Its position is where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation turns around, in texture pixels.</param>
        public void Draw(Texture2D texture, RectangleF destination, Color mask, float rotation, Vector2 origin) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(destination.Width / texture.Width, destination.Height / texture.Height) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(destination.Position), Matrix3x2.CreateScale(texture.Width, texture.Height), mask: mask);
        }
        /// <summary>Draws part of a texture stretched to fill a rectangle, rotated around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units. Its position is where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation turns around, in texture pixels.</param>
        public void Draw(Texture2D texture, RectangleF destination, RectangleF source, Color mask, float rotation, Vector2 origin) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(destination.Width / texture.Width, destination.Height / texture.Height) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(destination.Position), Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }
        /// <summary>Draws a texture stretched to fill a rectangle, rotated and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units. Its position is where the origin lands.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation turns around, in texture pixels.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, RectangleF destination, Color mask, float rotation, Vector2 origin, SpriteEffects effects) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(destination.Width / texture.Width, destination.Height / texture.Height) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(destination.Position), (effects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically)) != 0 ? Matrix3x2.CreateScale(1f) * Matrix3x2.CreateTranslation(-0.5f, -0.5f) * Matrix3x2.CreateScale((effects & SpriteEffects.FlipHorizontally) != 0 ? -1f : 1f, (effects & SpriteEffects.FlipVertically) != 0 ? -1f : 1f) * Matrix3x2.CreateTranslation(0.5f, 0.5f) * Matrix3x2.CreateScale(texture.Width, texture.Height) : Matrix3x2.CreateScale(texture.Width, texture.Height), mask: mask);
        }
        /// <summary>Draws part of a texture stretched to fill a rectangle, rotated and flipped around an origin.</summary>
        /// <param name="texture">The texture to draw.</param>
        /// <param name="destination">The rectangle to fill, in world units. Its position is where the origin lands.</param>
        /// <param name="source">The part of the texture to read, in pixels.</param>
        /// <param name="mask">Color multiplied into the texture in raw RGBA.</param>
        /// <param name="rotation">Angle in radians.</param>
        /// <param name="origin">The point rotation turns around, in texture pixels.</param>
        /// <param name="effects">Flips the texture horizontally, vertically, or both.</param>
        public void Draw(Texture2D texture, RectangleF destination, RectangleF source, Color mask, float rotation, Vector2 origin, SpriteEffects effects) {
            Draw(texture, Matrix3x2.CreateScale(texture.Width, texture.Height) * Matrix3x2.CreateTranslation(-origin) * Matrix3x2.CreateScale(destination.Width / texture.Width, destination.Height / texture.Height) * Matrix3x2.CreateRotationZ(rotation) * Matrix3x2.CreateTranslation(destination.Position), (effects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically)) != 0 ? Matrix3x2.CreateScale(1f) * Matrix3x2.CreateTranslation(-0.5f, -0.5f) * Matrix3x2.CreateScale((effects & SpriteEffects.FlipHorizontally) != 0 ? -1f : 1f, (effects & SpriteEffects.FlipVertically) != 0 ? -1f : 1f) * Matrix3x2.CreateTranslation(0.5f, 0.5f) * Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position) : Matrix3x2.CreateScale(source.Width, source.Height) * Matrix3x2.CreateTranslation(source.Position), mask: mask);
        }

        /// <summary>
        /// Draws text from the font's own outlines, into the same batch as the shapes. Every glyph
        /// is solved curve by curve in the pixel shader rather than sampled out of an atlas, so it
        /// stays exact at any size and at any zoom, and mixing text with shapes still comes out as
        /// one draw call.
        ///
        /// Text lays out from its top left corner: <paramref name="position"/> is the top of the
        /// first line and the first baseline sits <see cref="ShapeFont.Ascent"/> below it, which is
        /// the box <see cref="ShapeFont.MeasureString(string, float)"/> hands back. So you can
        /// measure a string and place it without having drawn it first.
        ///
        /// A newline starts a line <see cref="ShapeFont.LineHeight"/> further down, back at the
        /// left edge, and kerning comes from the font. There is no wrapping, no alignment and no
        /// ellipsis. Those are layout decisions, and this draws what it is handed.
        ///
        /// A code point the font has no glyph for draws the font's own missing glyph box and
        /// advances by its width, so a hole in the text shows up instead of quietly closing.
        ///
        /// The fill is a whole <see cref="Gradient"/>, so text takes palettes, ramps and color
        /// ramps the same way a shape does. It runs across the string rather than restarting
        /// inside each glyph. A local gradient reads its two points in the text's own frame, the
        /// box <see cref="ShapeFont.MeasureString(string, float)"/> hands back with y down from
        /// <paramref name="position"/>, and turns with the text; a world one stays put.
        /// </summary>
        /// <param name="font">The font to draw with.</param>
        /// <param name="text">The text to draw. A newline starts a line, a carriage return is skipped.</param>
        /// <param name="position">Top left of the first line, before the origin is taken off.</param>
        /// <param name="size">Em size in world units, which is the size the text comes out at.</param>
        /// <param name="fill">Color or gradient the glyphs are filled with.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">
        /// The point rotation turns around, in world units out from the top left corner. Half of
        /// what <see cref="ShapeFont.MeasureString(string, float)"/> hands back turns the text
        /// around its middle.
        /// </param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="font"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawString(ShapeFont font, ReadOnlySpan<char> text, Vector2 position, float size, Gradient fill, float rotation = 0f, Vector2 origin = default, float aaSize = 1.5f) {
            DrawStringCore(font, text, position, size, fill, 0f, PathJoin.Round, rotation, origin, aaSize);
        }

        // One pass over a string: its fills, or the strokes along its outlines when radius is
        // above 0.
        private void DrawStringCore(ShapeFont font, ReadOnlySpan<char> text, Vector2 position, float size, Gradient fill, float radius, PathJoin join, float rotation, Vector2 origin, float aaSize) {
            ArgumentNullException.ThrowIfNull(font);
            if (text.IsEmpty) return;

            GlyphFont f = font.Font;
            // World units per design unit, which is what the font's own advances and kerning are
            // measured in.
            float scale = size / font.UnitsPerEm;
            float lineHeight = font.LineHeight * size;

            float sin = 0f;
            float cos = 1f;
            if (rotation != 0f) {
                (sin, cos) = SinCos(rotation);
            }

            // One frame for the whole string, resolved before the first glyph: a local gradient
            // is read in the layout box's own coordinates and every glyph then reads the same
            // world points out of it. Per glyph the gradient would start over inside each quad.
            if (fill.IsLocal) {
                GradientToWorld(ref fill, position, -origin, sin, cos);
            }

            // The pen rides in the text's own frame, y down from the top left corner with the
            // origin already taken off, and every glyph turns that frame into the world the same
            // way. So rotation costs one sine and one cosine for the whole string.
            float penX = -origin.X;
            float penY = font.Ascent * size - origin.Y;
            float lineStart = penX;
            var glyphScale = new Vector2(size, size);
            int prev = -1;
            for (int i = 0; i < text.Length;) {
                int codePoint = ShapeFont.CodePointAt(text, i, out int step);
                i += step;
                if (codePoint == '\r') continue;
                if (codePoint == '\n') {
                    penX = lineStart;
                    penY += lineHeight;
                    prev = -1;
                    continue;
                }
                BakedGlyph g = f.Lookup(codePoint);
                if (prev >= 0) penX += f.Kerning(prev, g.Glyph) * scale;
                if (g.HasOutline) {
                    var at = new Vector2(position.X + penX * cos - penY * sin,
                                         position.Y + penX * sin + penY * cos);
                    if (radius > 0f) {
                        StrokeGlyph(f, g, at, size, fill, radius, join, sin, cos, aaSize);
                    } else {
                        DrawGlyphQuad(g, at, glyphScale, fill, sin, cos, aaSize);
                    }
                }
                penX += g.Advance * scale;
                prev = g.Glyph;
            }
        }
        /// <summary>Draws a string. See the span overload.</summary>
        /// <param name="font">The font to draw with.</param>
        /// <param name="text">The text to draw. A newline starts a line, a carriage return is skipped.</param>
        /// <param name="position">Top left of the first line, before the origin is taken off.</param>
        /// <param name="size">Em size in world units, which is the size the text comes out at.</param>
        /// <param name="fill">Color or gradient the glyphs are filled with.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">The point rotation turns around, in world units out from the top left corner.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="font"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawString(ShapeFont font, string text, Vector2 position, float size, Gradient fill, float rotation = 0f, Vector2 origin = default, float aaSize = 1.5f) {
            DrawString(font, text.AsSpan(), position, size, fill, rotation, origin, aaSize);
        }
        /// <summary>
        /// Draws a string with a border around every letter. The border grows outward, so the
        /// letters keep their shape, and it sits behind the fills of the whole string, so it never
        /// covers a neighbor. A border in the fill's own color makes the text bolder.
        ///
        /// The border is drawn as a path, which takes many more quads than the letters do. It
        /// needs <see cref="ShapeFeatures.EllipsesAndPaths"/> next to
        /// <see cref="ShapeFeatures.Text"/> in a warmup. A translucent fill shows the border
        /// through it.
        /// </summary>
        /// <param name="font">The font to draw with.</param>
        /// <param name="text">The text to draw. A newline starts a line, a carriage return is skipped.</param>
        /// <param name="position">Top left of the first line, before the origin is taken off. The border doesn't move the text.</param>
        /// <param name="size">Em size in world units.</param>
        /// <param name="fill">Color or gradient the glyphs are filled with.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">How far the border reaches past the letters, in world units.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">The point rotation turns around, in world units out from the top left corner.</param>
        /// <param name="join">How the border goes around a letter's corners.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="font"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawString(ShapeFont font, ReadOnlySpan<char> text, Vector2 position, float size, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, Vector2 origin = default, PathJoin join = PathJoin.Round, float aaSize = 1.5f) {
            if (thickness > 0f) DrawStringCore(font, text, position, size, border, thickness, join, rotation, origin, aaSize);
            DrawStringCore(font, text, position, size, fill, 0f, join, rotation, origin, aaSize);
        }
        /// <summary>Draws a string with a border around every letter. See the span overload.</summary>
        /// <param name="font">The font to draw with.</param>
        /// <param name="text">The text to draw. A newline starts a line, a carriage return is skipped.</param>
        /// <param name="position">Top left of the first line, before the origin is taken off. The border doesn't move the text.</param>
        /// <param name="size">Em size in world units.</param>
        /// <param name="fill">Color or gradient the glyphs are filled with.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">How far the border reaches past the letters, in world units.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">The point rotation turns around, in world units out from the top left corner.</param>
        /// <param name="join">How the border goes around a letter's corners.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="font"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawString(ShapeFont font, string text, Vector2 position, float size, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, Vector2 origin = default, PathJoin join = PathJoin.Round, float aaSize = 1.5f) {
            DrawString(font, text.AsSpan(), position, size, fill, border, thickness, rotation, origin, join, aaSize);
        }

        // A stroke centered on a glyph's outline. Half of it lands inside the letter, where the
        // fill covers it.
        private void StrokeGlyph(GlyphFont font, BakedGlyph g, Vector2 pen, float size, in Gradient paint, float radius, PathJoin join, float sin, float cos, float aaSize) {
            UpdatePixelSize(pen, (g.Max - g.Min).Length() * MathF.Abs(size));
            foreach (Vector2[] line in font.Outline(g.Glyph, MathF.Abs(size) / _pixelSize)) {
                Span<Vector2> pts = Scratch(ref _outlinePoints, line.Length);
                for (int i = 0; i < line.Length; i++) {
                    pts[i] = GlyphCorner(line[i], pen, new Vector2(size, size), sin, cos);
                }
                DrawPathUniform(pts, radius, paint, paint, 0f, join, PathCap.Round, PathCap.Round, 4f, aaSize, true, default, false);
            }
        }

        /// <summary>
        /// Fills a <see cref="ShapePath"/>. Every outline in it counts as closed. The fill is
        /// solved from the curves per pixel, so it stays sharp at any size and under any scale.
        /// </summary>
        /// <param name="path">The outline to fill.</param>
        /// <param name="position">Where the path's own (0, 0) lands, before the origin is taken off.</param>
        /// <param name="fill">
        /// Color or gradient of the fill. A local gradient reads its two points in world units
        /// out from <paramref name="position"/>, turned with the path.
        /// </param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="scale">How many world units one path unit covers along each axis. Null is 1. A negative axis mirrors the path.</param>
        /// <param name="origin">The point rotation turns around, in world units out from <paramref name="position"/>, after scaling.</param>
        /// <param name="fillRule">Which points count as inside where outlines overlap or nest.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void FillPath(ShapePath path, Vector2 position, Gradient fill, float rotation = 0f, Vector2? scale = null, Vector2 origin = default, FillRule fillRule = FillRule.NonZero, float aaSize = 1.5f) {
            ArgumentNullException.ThrowIfNull(path);
            (float sin, float cos) = SinCos(rotation);
            if (fill.IsLocal) GradientToWorld(ref fill, position, -origin, sin, cos);
            FillOutline(path, position, scale ?? Vector2.One, origin, sin, cos, fill, fillRule, aaSize);
        }
        /// <summary>
        /// Strokes the outlines of a <see cref="ShapePath"/>. The stroke is centered on the
        /// outline, so half of it lands outside. Outlines that <see cref="ShapePath.Close"/>
        /// ended join their two ends, the others get caps.
        /// </summary>
        /// <param name="path">The outline to stroke.</param>
        /// <param name="position">Where the path's own (0, 0) lands, before the origin is taken off.</param>
        /// <param name="border">
        /// Color or gradient of the stroke. A local gradient reads its two points in world units
        /// out from <paramref name="position"/>, turned with the path.
        /// </param>
        /// <param name="thickness">The stroke's full width in world units. Scaling the path doesn't change it.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="scale">How many world units one path unit covers along each axis. Null is 1. A negative axis mirrors the path.</param>
        /// <param name="origin">The point rotation turns around, in world units out from <paramref name="position"/>, after scaling.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How open outlines start and end.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes, in world units. Each outline starts the pattern over.</param>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void BorderPath(ShapePath path, Vector2 position, Gradient border, float thickness = 1f, float rotation = 0f, Vector2? scale = null, Vector2 origin = default, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, float miterLimit = 4f, float aaSize = 1.5f, DashStyle dash = default) {
            ArgumentNullException.ThrowIfNull(path);
            (float sin, float cos) = SinCos(rotation);
            if (border.IsLocal) GradientToWorld(ref border, position, -origin, sin, cos);
            StrokeOutline(path, position, scale ?? Vector2.One, origin, sin, cos, border, thickness * 0.5f, join, cap, miterLimit, aaSize, dash);
        }
        /// <summary>
        /// Fills a <see cref="ShapePath"/> and strokes its outlines on top. See
        /// <see cref="FillPath(ShapePath, Vector2, Gradient, float, Vector2?, Vector2, FillRule, float)"/> and
        /// <see cref="BorderPath(ShapePath, Vector2, Gradient, float, float, Vector2?, Vector2, PathJoin, PathCap, float, float, DashStyle)"/>.
        /// A translucent stroke shows the inner half of the fill through it.
        /// </summary>
        /// <param name="path">The outline to draw.</param>
        /// <param name="position">Where the path's own (0, 0) lands, before the origin is taken off.</param>
        /// <param name="fill">Color or gradient of the fill.</param>
        /// <param name="border">Color or gradient of the stroke.</param>
        /// <param name="thickness">The stroke's full width in world units, centered on the outline. Scaling the path doesn't change it.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="scale">How many world units one path unit covers along each axis. Null is 1. A negative axis mirrors the path.</param>
        /// <param name="origin">The point rotation turns around, in world units out from <paramref name="position"/>, after scaling.</param>
        /// <param name="fillRule">Which points count as inside where outlines overlap or nest.</param>
        /// <param name="join">How segments connect at a joint.</param>
        /// <param name="cap">How open outlines start and end.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="dash">Cuts the stroke into dashes, in world units. Each outline starts the pattern over.</param>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawPath(ShapePath path, Vector2 position, Gradient fill, Gradient border, float thickness = 1f, float rotation = 0f, Vector2? scale = null, Vector2 origin = default, FillRule fillRule = FillRule.NonZero, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, float miterLimit = 4f, float aaSize = 1.5f, DashStyle dash = default) {
            ArgumentNullException.ThrowIfNull(path);
            (float sin, float cos) = SinCos(rotation);
            if (fill.IsLocal) GradientToWorld(ref fill, position, -origin, sin, cos);
            if (border.IsLocal) GradientToWorld(ref border, position, -origin, sin, cos);
            Vector2 s = scale ?? Vector2.One;
            FillOutline(path, position, s, origin, sin, cos, fill, fillRule, aaSize);
            StrokeOutline(path, position, s, origin, sin, cos, border, thickness * 0.5f, join, cap, miterLimit, aaSize, dash);
        }

        // A path's fill through the glyph shader. The baked fill keeps its own em frame, centered
        // on the path's box, so the quad's pen is that center put into the world.
        private void FillOutline(ShapePath path, Vector2 position, Vector2 scale, Vector2 origin, float sin, float cos, in Gradient fill, FillRule fillRule, float aaSize) {
            if (scale.X == 0f || scale.Y == 0f) return;
            PathFill? f = path.Fill();
            if (f == null) return;
            Vector2 pen = ShapePath.ToWorld(f.Center, position, scale, origin, sin, cos);
            Vector2 reach = scale * f.Unit;
            // A quad whose corners a float can't hold would draw garbage across the screen.
            if (!float.IsFinite(pen.X) || !float.IsFinite(pen.Y) || !float.IsFinite(reach.X * 4f) || !float.IsFinite(reach.Y * 4f)) return;
            VertexShape.Shape shape = fillRule == FillRule.EvenOdd ? VertexShape.Shape.EvenOdd : VertexShape.Shape.Glyph;
            DrawGlyphQuad(f.Glyph, pen, reach, fill, sin, cos, aaSize, shape);
        }

        // A path's outlines through the path renderer, one polyline each. The paint is already in
        // the world: the renderer would anchor a local one to each polyline's first point.
        private void StrokeOutline(ShapePath path, Vector2 position, Vector2 scale, Vector2 origin, float sin, float cos, in Gradient paint, float radius, PathJoin join, PathCap cap, float miterLimit, float aaSize, DashStyle dash, bool miterBevel = false) {
            if (!(radius > 0f)) return;
            PathLines lines = path.Lines();
            for (int i = 0; i < lines.Lines.Length; i++) {
                Vector2[] line = lines.Lines[i];
                Span<Vector2> pts = Scratch(ref _outlinePoints, line.Length);
                for (int j = 0; j < line.Length; j++) {
                    pts[j] = ShapePath.ToWorld(line[j], position, scale, origin, sin, cos);
                }
                DrawPathUniform(pts, radius, paint, paint, 0f, join, cap, cap, miterLimit, aaSize, lines.Closed[i], dash, miterBevel);
            }
        }

        /// <summary>
        /// Draws an SVG drawing in the colors the file gives it. Every filled element is solved
        /// from its curves the way a glyph is, so the drawing is exact at any size, and strokes go
        /// through the same path renderer <see cref="DrawPath(ReadOnlySpan{Vector2}, float, Gradient, Gradient, float, PathJoin, PathCap, PathCap?, float, float, bool, DashStyle)"/>
        /// uses. Elements draw in the order the file lists them, which is what stacks the picture,
        /// and they interleave with everything else in the batch.
        ///
        /// Sizes work like text: <paramref name="size"/> is one em in world units, and one em is
        /// the viewBox's height. So a 100 unit tall document drawn at 64 comes out 64 world units
        /// tall whatever the numbers inside it say.
        ///
        /// A drawing lays out from its top left corner: <paramref name="position"/> is the
        /// viewBox's corner, and <see cref="ShapeSvg.Measure"/> hands back the box it fills. What
        /// the file draws past that box is cut off, the way a viewer shows it, unless the file's
        /// root says `overflow="visible"`.
        /// </summary>
        /// <param name="svg">The drawing to draw.</param>
        /// <param name="position">Top left of the viewBox, before the origin is taken off.</param>
        /// <param name="size">Em size in world units, where one em is the viewBox's height.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">
        /// The point rotation turns around, in world units out from the top left corner. Half of
        /// what <see cref="ShapeSvg.Measure"/> hands back turns the drawing around its middle.
        /// </param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="currentColor">
        /// The paint for every fill and stroke the file paints with `currentColor`, so an icon
        /// can follow the color of the text beside it while keeping its other colors. A local
        /// gradient reads its two points in the drawing's own frame, like the overload that
        /// repaints everything. Null keeps the color the file resolved, which is black unless
        /// a `color` property in the file set it.
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="svg"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawSvg(ShapeSvg svg, Vector2 position, float size, float rotation = 0f, Vector2 origin = default, float aaSize = 1.5f, Gradient? currentColor = null) {
            DrawSvgCore(svg, position, size, default, false, currentColor, rotation, origin, aaSize);
        }
        /// <summary>
        /// Draws an SVG drawing in one color or gradient of your own, which replaces every paint in
        /// the file, fills and strokes alike. That makes the drawing a silhouette: what survives is
        /// its shape, not its colors. Handy for an icon that has to match the text beside it.
        ///
        /// A local gradient reads its two points in the drawing's own frame, the box
        /// <see cref="ShapeSvg.Measure"/> hands back with y down from <paramref name="position"/>,
        /// and turns with the drawing. A world one stays put. Either way it is resolved once for
        /// the whole drawing, so the gradient runs across the picture instead of restarting inside
        /// each element.
        ///
        /// Everything else works like the overload that keeps the file's colors.
        /// </summary>
        /// <param name="svg">The drawing to draw.</param>
        /// <param name="position">Top left of the viewBox, before the origin is taken off.</param>
        /// <param name="size">Em size in world units, where one em is the viewBox's height.</param>
        /// <param name="fill">Color or gradient every element is painted with.</param>
        /// <param name="rotation">Angle in radians, turned around <paramref name="position"/>.</param>
        /// <param name="origin">The point rotation turns around, in world units out from the top left corner.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <exception cref="ArgumentNullException"><paramref name="svg"/> is null.</exception>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called.</exception>
        public void DrawSvg(ShapeSvg svg, Vector2 position, float size, Gradient fill, float rotation = 0f, Vector2 origin = default, float aaSize = 1.5f) {
            DrawSvgCore(svg, position, size, fill, true, null, rotation, origin, aaSize);
        }

        // Both overloads, with one flag between them: whether the paint comes from the file or from
        // the caller. Nothing here throws on the draw path, the same way text doesn't - an element
        // whose fill would not seat is skipped, and a document with nothing drawable in it draws
        // nothing.
        private void DrawSvgCore(ShapeSvg svg, Vector2 position, float size, Gradient fill, bool overridden, Gradient? currentColor, float rotation, Vector2 origin, float aaSize) {
            ArgumentNullException.ThrowIfNull(svg);
            IReadOnlyList<SvgShape> shapes = svg.Shapes;
            if (shapes.Count == 0) return;

            float sin = 0f;
            float cos = 1f;
            if (rotation != 0f) {
                (sin, cos) = SinCos(rotation);
            }

            // One frame for the whole drawing, resolved before the first element, exactly the way
            // a string resolves its own: per element the gradient would start over inside each
            // quad. The file's own paints get the same treatment element by element below, since
            // each of those is written in the document's coordinates rather than the caller's.
            if (overridden && fill.IsLocal) {
                GradientToWorld(ref fill, position, -origin, sin, cos);
                // World coordinates from here on. The strokes go through the path renderer,
                // which resolves a local gradient against the first point of the polyline it
                // is given, so leaving the flag set would anchor the paint a second time and
                // paint the strokes a different color from the fills.
                fill.IsLocal = false;
            }
            Gradient current = currentColor ?? default;
            if (currentColor != null && current.IsLocal) {
                GradientToWorld(ref current, position, -origin, sin, cos);
                current.IsLocal = false;
            }

            var scale = new Vector2(size, size);
            // Elements in a row under the same clips share them, and each change of clips costs
            // a draw call, so they are only pushed when the next element needs different ones.
            SvgClip[]? clips = null;
            for (int i = 0; i < shapes.Count; i++) {
                SvgShape s = shapes[i];
                if (!SameClips(clips, s.Clips)) {
                    if (clips != null) {
                        for (int k = 0; k < clips.Length; k++) PopClip();
                    }
                    clips = s.Clips;
                    if (clips != null) {
                        foreach (SvgClip c in clips) {
                            Vector2 center = SvgToWorld(c.Center, position, origin, size, sin, cos);
                            Vector2 extent = c.Half * (2f * size);
                            PushClip(new RectangleF(center.X - extent.X * 0.5f, center.Y - extent.Y * 0.5f, extent.X, extent.Y),
                                     c.Rounding * size, c.Angle + rotation, aaSize);
                        }
                    }
                }
                if (s.HasFill && s.Fill != null) {
                    Gradient g = overridden ? fill
                        : currentColor != null && s.FillCurrent ? SvgFade(current, s.FillAlpha)
                        : SvgPaint(s.FillPaint, position, origin, size, sin, cos);
                    FillOutline(s.Fill, position, scale, origin, sin, cos, g, s.EvenOdd ? FillRule.EvenOdd : FillRule.NonZero, aaSize);
                }
                if (s.HasStroke) {
                    Gradient g = overridden ? fill
                        : currentColor != null && s.StrokeCurrent ? SvgFade(current, s.StrokeAlpha)
                        : SvgPaint(s.StrokePaint, position, origin, size, sin, cos);
                    DrawSvgStroke(s, position, size, g, origin, sin, cos, aaSize);
                }
            }
            if (clips != null) {
                for (int k = 0; k < clips.Length; k++) PopClip();
            }
        }

        private static bool SameClips(SvgClip[]? a, SvgClip[]? b) {
            if (a == b) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) {
                if (!a[i].Equals(b[i])) return false;
            }
            return true;
        }

        // One element's stroke, subpath by subpath, through the same path renderer a hand written
        // stroke goes through. The dash pattern never snaps: the file said where its dashes start
        // and refitting the period to the contour would throw that away. A pattern with several
        // dashes in its period draws once per dash.
        private void DrawSvgStroke(SvgShape s, Vector2 position, float size, in Gradient paint, Vector2 origin, float sin, float cos, float aaSize) {
            float radius = s.StrokeRadius * size;
            if (!(radius > 0f)) return;
            int passes = s.Dashed ? s.DashStarts.Length : 1;

            for (int i = 0; i < s.Stroke.Length; i++) {
                Vector2[] line = s.Stroke[i];
                if (line.Length < 2) continue;
                // The scratch array is this batch's own and is regrown rather than reallocated, so
                // a drawing redrawn every frame produces no garbage. It is a different array from
                // the one the path renderer copies into, which is what lets it read from this one.
                Span<Vector2> pts = Scratch(ref _outlinePoints, line.Length);
                for (int j = 0; j < line.Length; j++) {
                    pts[j] = SvgToWorld(line[j], position, origin, size, sin, cos);
                }
                bool closed = s.StrokeClosed[i];
                for (int k = 0; k < passes; k++) {
                    DashStyle dash = default;
                    if (s.Dashed) {
                        // DashStyle puts a dash's center on its phase on a closed contour, and its
                        // start there on an open one.
                        float length = s.DashLengths[k];
                        float start = s.DashStarts[k] + (closed ? length * 0.5f : 0f);
                        if (s.DashShift.Length > 0) start -= s.DashShift[i];
                        dash = new DashStyle(length * size, (s.DashPeriod - length) * size, start / s.DashPeriod, s.DashCap, DashSnap.Off);
                    }
                    DrawPathUniform(pts, radius, paint, paint, 0f, s.Join, s.Cap, s.Cap, s.MiterLimit, aaSize, closed, dash, !s.MiterClip);
                }
            }
        }

        // A point in the document's em frame, put into the world: scaled, flipped onto y down (the
        // em frame has y up, the way a glyph's does), moved by the origin and turned around the
        // position. This is the frame everything about a drawing goes through.
        private static Vector2 SvgToWorld(Vector2 em, Vector2 position, Vector2 origin, float size, float sin, float cos) {
            float x = em.X * size - origin.X;
            float y = -em.Y * size - origin.Y;
            return new Vector2(position.X + x * cos - y * sin, position.Y + x * sin + y * cos);
        }

        // A draw time color under the element's opacities. The two end colors fade, while a
        // palette or a color ramp keeps the alpha it was made with.
        private static Gradient SvgFade(Gradient g, float alpha) {
            if (alpha >= 1f || g.IsPalette || g.Colors != null) return g;
            g.AC = SvgGradients.Fade(g.AC, alpha);
            g.BC = SvgGradients.Fade(g.BC, alpha);
            return g;
        }

        // An element's own paint through that same frame. A gradient in the file is part of the
        // artwork, so its two points are written in the document's coordinates and it turns and
        // scales with the drawing. The offsets are already fractions of the gradient's length, so
        // they carry over untouched.
        private static Gradient SvgPaint(Gradient g, Vector2 position, Vector2 origin, float size, float sin, float cos) {
            if (g.S == Gradient.Shape.None) return g;
            g.AXY = SvgToWorld(g.AXY, position, origin, size, sin, cos);
            g.BXY = SvgToWorld(g.BXY, position, origin, size, sin, cos);
            return g;
        }

        /// <summary>
        /// Clips upcoming draws to the given rectangle, replacing every clip already active. Pass
        /// null to stop clipping. Everything in the batch still goes to the GPU in one upload, but
        /// each clip change costs a draw call.
        /// </summary>
        /// <param name="clipRect">The clip bounds in the same coordinate space as the shapes.</param>
        /// <param name="rounding">Corner radius of the clip rectangle. A fully rounded square gives a circle mask.</param>
        /// <param name="rotation">Rotation of the clip rectangle around its center in radians.</param>
        /// <param name="aaSize">Antialiasing band width of the clip edge in pixels. 0 gives a hard scissor edge.</param>
        public void SetClipRect(RectangleF? clipRect, float rounding = 0f, float rotation = 0f, float aaSize = 1.5f) {
            // A layer's clips are its own; the ones around it stay.
            int first = _openLayers.Count > 0 ? _openLayers[^1].ClipBase : 0;
            _clips.RemoveRange(first, _clips.Count - first);
            if (clipRect != null) _clips.Add(new Clip(clipRect.Value, rounding, rotation, aaSize));
            _clipsChanged = true;
        }

        /// <summary>
        /// Clips upcoming draws to the given rectangle as well as to every clip already active, so
        /// draws land only where all of them overlap. Each clip keeps its own rounding and rotation.
        /// <see cref="PopClip"/> takes it off again. Up to four clips that cut across each other
        /// apply at once. A clip that sits whole inside another doesn't count toward that. Past
        /// four, the outermost ones stop applying.
        /// </summary>
        /// <param name="clipRect">The clip bounds in the same coordinate space as the shapes.</param>
        /// <param name="rounding">Corner radius of the clip rectangle. A fully rounded square gives a circle mask.</param>
        /// <param name="rotation">Rotation of the clip rectangle around its center in radians.</param>
        /// <param name="aaSize">Antialiasing band width of the clip edge in pixels. 0 gives a hard scissor edge.</param>
        public void PushClip(RectangleF clipRect, float rounding = 0f, float rotation = 0f, float aaSize = 1.5f) {
            _clips.Add(new Clip(clipRect, rounding, rotation, aaSize));
            _clipsChanged = true;
        }

        /// <summary>Takes off the clip the last <see cref="PushClip"/> added.</summary>
        /// <exception cref="InvalidOperationException">No clip is active.</exception>
        public void PopClip() {
            if (_clips.Count == (_openLayers.Count > 0 ? _openLayers[^1].ClipBase : 0)) {
                throw new InvalidOperationException("PopClip was called with no clip active.");
            }
            _clips.RemoveAt(_clips.Count - 1);
            _clipsChanged = true;
        }

        private readonly struct Clip {
            public Clip(RectangleF r, float rounding, float rotation, float aaSize) {
                Center = new Vector2(r.X + r.Width / 2f, r.Y + r.Height / 2f);
                Half = new Vector2(r.Width / 2f, r.Height / 2f);
                Rounding = MathHelper.Clamp(rounding, 0f, MathF.Min(Half.X, Half.Y));
                U = rotation != 0f ? new Vector2(MathF.Cos(rotation), MathF.Sin(rotation)) : Vector2.UnitX;
                AaSize = MathF.Max(aaSize, 0f);
            }
            public readonly Vector2 Center;
            public readonly Vector2 Half;
            public readonly Vector2 U; // The rotation's cosine and sine.
            public readonly float Rounding;
            public readonly float AaSize;

            public Vector2 Corner(float x, float y) {
                Vector2 l = Half * new Vector2(x, y);
                return Center + new Vector2(l.X * U.X - l.Y * U.Y, l.X * U.Y + l.Y * U.X);
            }
            // Whether other sits whole inside this one, which makes this one add nothing.
            public bool Holds(in Clip other) {
                return Contains(other.Corner(-1f, -1f)) && Contains(other.Corner(1f, -1f)) && Contains(other.Corner(1f, 1f)) && Contains(other.Corner(-1f, 1f));
            }
            private bool Contains(Vector2 p) {
                Vector2 d = p - Center;
                Vector2 l = new(MathF.Abs(d.X * U.X + d.Y * U.Y), MathF.Abs(d.Y * U.X - d.X * U.Y));
                Vector2 q = l - Half + new Vector2(Rounding);
                float sdf = new Vector2(MathF.Max(q.X, 0f), MathF.Max(q.Y, 0f)).Length() + MathF.Min(MathF.Max(q.X, q.Y), 0f) - Rounding;
                // Layout math lands edges a float rounding error apart, which shouldn't count.
                return sdf <= 0.01f;
            }
        }

        // The clips that still cut anything, innermost last: one that holds a clip pushed after
        // it adds nothing over that one, and only the innermost four fit. They go to the end of _clipSets as four
        // frames and then four sizes, and the count comes back.
        private int ResolveClips() {
            int count = 0;
            for (int i = _clips.Count - 1; i >= _clipFloor && count < _clipFrames.Length; i--) {
                bool redundant = false;
                // Only a clip pushed after this one counts, since that one has already been kept
                // or skipped for one that holds still less. An earlier one might not fit.
                for (int j = i + 1; j < _clips.Count && !redundant; j++) {
                    redundant = _clips[i].Holds(_clips[j]);
                }
                if (redundant) continue;
                Clip c = _clips[i];
                int slot = _clipFrames.Length - 1 - count++;
                _clipFrames[slot] = new Vector4(c.Center, c.U.X, c.U.Y);
                _clipSizes[slot] = new Vector4(c.Half, c.Rounding, c.AaSize);
            }
            // The slots filled from the back, so the used ones move to the front.
            Array.Copy(_clipFrames, _clipFrames.Length - count, _clipFrames, 0, count);
            Array.Copy(_clipSizes, _clipSizes.Length - count, _clipSizes, 0, count);
            _clipSets.AddRange(_clipFrames);
            _clipSets.AddRange(_clipSizes);
            return count;
        }

        // A stretch of the batch that draws with one texture and one set of clips. Changing
        // either between draws starts the next one, and Flush draws them in order out of the one
        // upload. A run that hasn't drawn anything yet is taken over rather than left empty.
        private struct DrawRun {
            public int FirstIndex;
            public Texture2D? Texture; // Null until a texture quad lands in it, which lets it take any.
            public int ClipSet;        // Where its clips start in _clipSets.
            public int ClipCount;
            public Layer? Layer;     // The layer it draws into, or null for the batch's own target.
            public Layer? Composite; // The layer whose quad it is, which is all it holds then.
        }

        // Seats the texture the next quad reads. A run holds one, so a different one starts the
        // next run, under the same clips.
        private void UseTexture(Texture2D texture) {
            if (_runs[_runCount - 1].Texture is { } current && current != texture && _runs[_runCount - 1].FirstIndex != _indexCount) {
                DrawRun previous = _runs[_runCount - 1];
                ref DrawRun next = ref NextRun();
                next.ClipSet = previous.ClipSet;
                next.ClipCount = previous.ClipCount;
            }
            _runs[_runCount - 1].Texture = texture;
        }

        private ref DrawRun NextRun() {
            if (_runCount == 0 || _runs[_runCount - 1].FirstIndex != _indexCount) {
                if (_runCount == _runs.Length) Array.Resize(ref _runs, _runs.Length * 2);
                _runs[_runCount++] = new DrawRun { FirstIndex = _indexCount };
            }
            _runs[_runCount - 1].Layer = _layer;
            return ref _runs[_runCount - 1];
        }

        // The clips changed, so whatever draws next gets its own set.
        private void StartClipRun() {
            _clipsChanged = false;
            ref DrawRun run = ref NextRun();
            run.ClipSet = _clipSets.Count;
            run.ClipCount = ResolveClips();
        }

        // Where this batch's glyphs are seated, which is what the GPU smoke test rebuilds its
        // expectations from: the same arenas, the same texel bases, the same numbers the quads
        // carried. Nothing outside the assembly can reach it.
        internal GlyphTable Glyphs => _glyphs;

        // Draws one glyph from its outline rather than from an atlas of pixels: the quad carries
        // the curves' addresses and the pixel shader solves the coverage, so the glyph stays
        // exact at any size and interleaves with the shapes in the same draw call.
        //
        // The origin is the glyph's own, so position is the pen on the baseline and the outline
        // grows up and to the right of it. Scale is world units per em on each axis, positive on
        // both; keeping them apart is what makes an anisotropic size come out right, since each
        // of the shader's two scans measures along its own axis and they never mix. Rotation
        // turns the quad around the pen.
        //
        // Nothing here throws on the draw path. A glyph with no outline - whitespace, a code
        // point the font has no glyph for, an outline the baker cannot express - draws nothing,
        // and so does one the table has no room for.
        //
        // A local gradient is read from the pen, which is this glyph's own origin, and turns
        // with it. DrawString resolves its own frame across the whole string instead.
        internal void DrawGlyph(GlyphFont font, int codePoint, Vector2 position, Vector2 scale, Gradient fill, float rotation = 0f, float aaSize = 1.5f) {
            BakedGlyph g = font.Lookup(codePoint);
            if (!g.HasOutline) return;
            float sin = 0f;
            float cos = 1f;
            if (rotation != 0f) {
                (sin, cos) = SinCos(rotation);
            }
            if (fill.IsLocal) {
                GradientToWorld(ref fill, position, Vector2.Zero, sin, cos);
            }
            DrawGlyphQuad(g, position, scale, fill, sin, cos, aaSize);
        }

        // The quad itself, once the glyph is in hand and the rotation is resolved. A line of text
        // shares one sine and one cosine across every glyph in it, and one gradient already in
        // world space: the fill arrives resolved so a string paints one gradient rather than one
        // per letter.
        private void DrawGlyphQuad(BakedGlyph g, Vector2 position, Vector2 scale, in Gradient fill, float sin, float cos, float aaSize, VertexShape.Shape shape = VertexShape.Shape.Glyph) {
            if (g.Tiles != null) {
                // An outline too intricate for one quad draws as its tiles, which share its frame.
                foreach (BakedGlyph tile in g.Tiles) {
                    DrawGlyphQuad(tile, position, scale, fill, sin, cos, aaSize, shape);
                }
                return;
            }
            PrepareQuad(fill);
            int at = g.Seat(_glyphs);
            if (at < 0) {
                // Every resident glyph is pinned by a quad this batch hasn't drawn yet, so
                // drawing them is what makes room. A flush unpins everything, so the reseat
                // only fails when one glyph alone is larger than both arenas hold.
                Flush();
                PrepareQuad();
                at = g.Seat(_glyphs);
                if (at < 0) return;
            }

            // A rotation is orthonormal, so how far a unit of em reaches on screen along each
            // axis is the scale over the world size of a pixel whether the glyph is turned or
            // not - the same quantity aaSize is measured in, arrived at the same way.
            Vector2 worldPerEm = new(MathF.Abs(scale.X), MathF.Abs(scale.Y));
            Vector2 center = new(position.X + (g.Min.X + g.Max.X) * 0.5f * scale.X,
                                 position.Y - (g.Min.Y + g.Max.Y) * 0.5f * scale.Y);
            UpdatePixelSize(center, (g.Max - g.Min).Length() * MathF.Max(worldPerEm.X, worldPerEm.Y) * 0.5f);
            Vector2 pixelsPerEm = new(worldPerEm.X / _pixelSize, worldPerEm.Y / _pixelSize);
            if (!_isPerspective) {
                // A view that stretches one axis more than the other (a squashed drawing) has no
                // single pixel size: the isotropic one above is the coarser axis's, so the finer
                // axis would read far too few pixels per em, and both its margin and its fade
                // would balloon past the shape. Measure each em axis where it lands on screen.
                float jxx = _worldToClip.M11 * _halfViewport.X, jxy = _worldToClip.M21 * _halfViewport.X;
                float jyx = _worldToClip.M12 * _halfViewport.Y, jyy = _worldToClip.M22 * _halfViewport.Y;
                Vector2 emX = new(cos, sin);
                Vector2 emY = new(sin, -cos);
                float ax = jxx * emX.X + jxy * emX.Y, ay = jyx * emX.X + jyy * emX.Y;
                float screenPerEmX = MathF.Sqrt(ax * ax + ay * ay);
                float bx = jxx * emY.X + jxy * emY.Y, by = jyx * emY.X + jyy * emY.Y;
                float screenPerEmY = MathF.Sqrt(bx * bx + by * by);
                pixelsPerEm = new(worldPerEm.X * screenPerEmX, worldPerEm.Y * screenPerEmY);
            }

            // Coverage only reaches half a pixel past the outline, and outside the outline's own
            // box the two scans cancel to exactly zero however far out the sample sits, so the
            // margin is free to be generous: it costs fill rate and cannot change a pixel.
            Vector2 pad = new(MathF.Abs(aaSize) / MathF.Max(pixelsPerEm.X, 1e-6f), MathF.Abs(aaSize) / MathF.Max(pixelsPerEm.Y, 1e-6f));
            Vector2 emMin = g.Min - pad;
            Vector2 emMax = g.Max + pad;
            if (g.SeamMinX) emMin.X = g.Min.X;
            if (g.SeamMaxX) emMax.X = g.Max.X;
            if (g.SeamMinY) emMin.Y = g.Min.Y;
            if (g.SeamMaxY) emMax.Y = g.Max.Y;

            // Font space has y up and the world has it down, so the top of the glyph is its
            // largest em y. The corners still go round the way every other quad's do.
            var emTopLeft = new Vector2(emMin.X, emMax.Y);
            var emTopRight = new Vector2(emMax.X, emMax.Y);
            var emBottomRight = new Vector2(emMax.X, emMin.Y);
            var emBottomLeft = new Vector2(emMin.X, emMin.Y);

            Vector2 topLeft = GlyphCorner(emTopLeft, position, scale, sin, cos);
            Vector2 topRight = GlyphCorner(emTopRight, position, scale, sin, cos);
            Vector2 bottomRight = GlyphCorner(emBottomRight, position, scale, sin, cos);
            Vector2 bottomLeft = GlyphCorner(emBottomLeft, position, scale, sin, cos);
            // A mirrored quad would come out wound the other way and be culled, so its corners go
            // round the other way too. Each corner keeps its own em coordinates.
            if (scale.X * scale.Y < 0f) {
                (topRight, bottomLeft) = (bottomLeft, topRight);
                (emTopRight, emBottomLeft) = (emBottomLeft, emTopRight);
            }

            // The band block's address and the shape of the two scans ride in the four dash
            // channels, which no glyph dashes with. See the channel map above PixelInput in
            // apos-shapes.fx. A glyph baked with the long lists says so with a negative band count.
            VertexShape v = new(topLeft, emTopLeft, shape, fill, fill, 0f, 1f,
                                aaSize: Aa(aaSize), a: _glyphs.BandBase(at), b: g.Dense ? -g.Bands : g.Bands, c: pixelsPerEm.X, d: pixelsPerEm.Y,
                                colorSpace: ColorSpace, ramps: _ramps);
            // The em to band index transform, which is the one thing with nowhere else to ride.
            // A glyph has no border band, so the border gradient's slot is free.
            v.BorderCoord = g.Transform;
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], topRight, emTopRight);
            v.CopyTo(ref _vertices[_vertexCount + 2], bottomRight, emBottomRight);
            v.CopyTo(ref _vertices[_vertexCount + 3], bottomLeft, emBottomLeft);

            _vertexCount += 4;
            _indexCount += 6;
        }

        // One corner of a glyph quad, from em units to the world: scaled, flipped onto y down,
        // turned around the pen and moved to it.
        private static Vector2 GlyphCorner(Vector2 em, Vector2 position, Vector2 scale, float sin, float cos) {
            float x = em.X * scale.X;
            float y = -em.Y * scale.Y;
            return new Vector2(position.X + x * cos - y * sin, position.Y + x * sin + y * cos);
        }

        /// <summary>
        /// Ends the batch and sends everything drawn since <see cref="Begin"/> to the GPU.
        /// </summary>
        /// <exception cref="InvalidOperationException"><see cref="Begin"/> was never called, or a path or a layer is still open.</exception>
        public void End() {
            if (!_beginCalled) {
                throw new InvalidOperationException("Begin must be called before calling End.");
            }
            if (_pathOpen) {
                throw new InvalidOperationException("EndPath or ClosePath must be called before calling End.");
            }
            if (_openLayers.Count > 0) {
                throw new InvalidOperationException("PopLayer or PopMask must be called before calling End.");
            }
            _beginCalled = false;

            Flush();

            // TODO: Restore old states like rasterizer, depth stencil, blend state?
        }

        /// <summary>Releases the buffers and textures this batch owns.</summary>
        public void Dispose() {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
        /// <summary>Releases the buffers and textures this batch owns.</summary>
        /// <param name="disposing">True when called from <see cref="Dispose()"/> rather than a finalizer.</param>
        protected virtual void Dispose(bool disposing) {
            if (_disposed) return;
            if (disposing) {
                _vertexBuffer.Dispose();
                _indexBuffer.Dispose();
                _blueNoise.Dispose();
                _placeholder.Dispose();
                _rampAtlas?.Dispose();
                _glyphAtlas?.Dispose();
                DisposeLayers();
                if (_ownsEffect) {
                    _effect?.Effect.Dispose();
                    foreach (ShaderEffect? effect in _effects) {
                        if (effect != _effect) effect?.Effect.Dispose();
                    }
                }
            }
            _disposed = true;
        }

        private void Flush() {
            if (_indexCount == 0) {
                FinishLayers();
                return;
            }

            bool layers = PlanLayers();
            UploadRamps();
            UploadGlyphs();
            _parameterVersion++;
            // Making a texture binds it on whichever unit GL last had active, behind the back of
            // the device's record of what each unit holds, so a unit can end up holding a glyph
            // table while the record still says blue noise and nothing ever rebinds it. Clearing
            // the units makes every draw below bind what it uses.
            for (int i = 0; i < 5; i++) _graphicsDevice.Textures[i] = null;

            if (_indicesChanged) {
                _vertexBuffer.Dispose();
                _indexBuffer.Dispose();

                _vertexBuffer = new DynamicVertexBuffer(_graphicsDevice, typeof(VertexShape), _vertices.Length, BufferUsage.WriteOnly);

                GenerateIndexArray();

                _indexBuffer = new IndexBuffer(_graphicsDevice, typeof(uint), _indices.Length, BufferUsage.WriteOnly);
                _indexBuffer.SetData(_indices);

                _indicesChanged = false;
            }

            _vertexBuffer.SetData(_vertices, 0, layers ? _vertexCount + 4 : _vertexCount, SetDataOptions.Discard);
            _graphicsDevice.SetVertexBuffer(_vertexBuffer);

            _graphicsDevice.Indices = _indexBuffer;

            if (layers) DrawLayers();
            DrawRuns(null, 0, _runCount);

            _vertexCount = 0;
            _indexCount = 0;
            _runCount = 0;
            _clipSets.Clear();
            // The next batch starts a run of its own with the clips as they stand.
            _clipsChanged = true;
            // Everything packed so far is drawn, so the rows it referenced are free to recycle.
            _ramps.Flushed();
            _glyphs.Flushed();
            FinishLayers();
        }

        // Draws the runs that go into a layer, or the ones that go into none, to whatever is bound.
        private void DrawRuns(Layer? layer, int firstRun, int endRun) {
            BlendState blendState = layer == null ? _blendState : BlendState.AlphaBlend;
            SamplerState samplerState = _samplerState;
            _graphicsDevice.BlendState = blendState;
            _graphicsDevice.SamplerStates[0] = samplerState;
            // Layers have no depth buffer.
            _graphicsDevice.DepthStencilState = layer == null ? _depthStencilState : DepthStencilState.None;
            _graphicsDevice.RasterizerState = _rasterizerState;

            bool pixels = false;
            _targetTransform = TargetTransform(layer, pixels);
            _targetHalfViewport = layer == null ? _halfViewport : new Vector2(layer.Region.Width * 0.5f, layer.Region.Height * 0.5f);
            _parameterVersion++;

            int clipSet = -1;
            for (int r = firstRun; r < endRun; r++) {
                ref DrawRun run = ref _runs[r];
                if (run.Layer != layer) continue;
                int end = r + 1 < _runCount ? _runs[r + 1].FirstIndex : _indexCount;
                if (end == run.FirstIndex) continue;
                Texture2D? texture = run.Texture;
                BlendState blend = layer == null ? _blendState : BlendState.AlphaBlend;
                SamplerState sampler = _samplerState;
                if (run.Composite is { } inner) {
                    texture = inner.Targets[^1];
                    blend = inner.Blend;
                    // Pixel for pixel, unless the blur left it smaller.
                    sampler = inner.Scale == 1 ? SamplerState.PointClamp : SamplerState.LinearClamp;
                }
                if (blend != blendState) _graphicsDevice.BlendState = blendState = blend;
                if (sampler != samplerState) _graphicsDevice.SamplerStates[0] = samplerState = sampler;
                if ((run.Composite != null && _isPerspective) != pixels) {
                    pixels = !pixels;
                    _targetTransform = TargetTransform(layer, pixels);
                    _parameterVersion++;
                }
                if (run.ClipSet != clipSet) {
                    clipSet = run.ClipSet;
                    _clipSets.CopyTo(clipSet, _clipFrames, 0, 4);
                    _clipSets.CopyTo(clipSet + 4, _clipSizes, 0, 4);
                    _clipCount = run.ClipCount;
                    _parameterVersion++;
                }
                DrawSplit(texture, run.FirstIndex, end - run.FirstIndex, run.ClipCount > 0 ? (int)ShapeFeatures.Clips : 0);
            }
        }

        // Draws a run with the cheapest techniques that have already compiled. A stretch of quads
        // that needs fewer features than the run as a whole and covers enough of the screen
        // draws on its own with a smaller technique. The rest goes with its neighbors, so a few
        // dashed quads among solid ones don't each cost a draw call. runFeatures are the ones the
        // whole run needs, which is its clips. A replacement shader may not have a technique that
        // covers the whole run, so the run is cut where the features so far would stop being
        // covered.
        private void DrawSplit(Texture2D? texture, int firstIndex, int indexCount, int runFeatures) {
            if (!_anyAvailable) {
                DrawRange(texture, -1, firstIndex, indexCount);
                return;
            }
            // Stretches of quads with the same features, by first quad.
            int count = 0, all = _warmupFeatures;
            int endQuad = (firstIndex + indexCount) / 6;
            for (int q = firstIndex / 6; q < endQuad; q++) {
                int f = QuadFeatures(q) | runFeatures;
                if (count > 0 && _stretches[count - 1].Features == f) continue;
                if (count > 0 && (all | f) != all && Smallest(all | f, _available) < 0) {
                    DrawStretches(texture, firstIndex, q * 6 - firstIndex, count, all);
                    firstIndex = q * 6;
                    count = 0;
                    all = 0;
                }
                if (count == _stretches.Length) Array.Resize(ref _stretches, count * 2);
                _stretches[count++] = new Stretch { Start = q, Features = f };
                all |= f;
            }
            DrawStretches(texture, firstIndex, endQuad * 6 - firstIndex, count, all);
        }

        // Draws the first count stretches, which use all these features between them.
        private void DrawStretches(Texture2D? texture, int firstIndex, int indexCount, int count, int all) {
            int endQuad = (firstIndex + indexCount) / 6;
            if (_warmupFeatures == 0) UsedFeatures |= (ShapeFeatures)all;
            int whole = PickTechnique(all);
            if (count == 1 || whole <= 0 || _warmupFeatures != 0) {
                DrawRange(texture, whole, firstIndex, indexCount);
                return;
            }

            // Stretches that can't go smaller or are too small to pay for a draw call merge with
            // the ones around them into gaps. What's left are the anchors.
            int kept = 0;
            for (int i = 0; i < count; i++) {
                Stretch stretch = _stretches[i];
                int stretchEnd = i + 1 < count ? _stretches[i + 1].Start : endQuad;
                int t = Cover(stretch.Features, whole);
                bool anchor = t != whole && ScreenArea(stretch.Start, stretchEnd) >= _splitArea;
                if (!anchor && kept > 0 && _stretches[kept - 1].Technique < 0) {
                    _stretches[kept - 1].Features |= stretch.Features;
                    continue;
                }
                _stretches[kept++] = new Stretch { Start = stretch.Start, Features = stretch.Features, Technique = anchor ? t : -1 };
            }
            // A gap draws with an anchor next to it when that one covers it, which saves the draw
            // call between them.
            for (int i = 0; i < kept; i++) {
                ref Stretch gap = ref _stretches[i];
                if (gap.Technique >= 0) continue;
                int previous = i > 0 ? _stretches[i - 1].Technique : -1;
                int next = i + 1 < kept ? _stretches[i + 1].Technique : -1;
                if (previous >= 0 && (previous & gap.Features) == gap.Features) gap.Technique = previous;
                else if (next >= 0 && (next & gap.Features) == gap.Features) gap.Technique = next;
                else gap.Technique = Cover(gap.Features, whole);
            }

            for (int i = 0; i < kept;) {
                int j = i + 1;
                while (j < kept && _stretches[j].Technique == _stretches[i].Technique) j++;
                int from = _stretches[i].Start * 6;
                int to = j < kept ? _stretches[j].Start * 6 : firstIndex + indexCount;
                DrawRange(texture, _stretches[i].Technique, from, to - from);
                i = j;
            }
        }

        // Draws a stretch of the index buffer with a technique, by index. -1 means a replacement
        // shader's current technique.
        private void DrawRange(Texture2D? texture, int techniqueIndex, int firstIndex, int indexCount) {
            ShaderEffect effect = EffectFor(techniqueIndex);
            EffectTechnique technique = techniqueIndex < 0 ? effect.Effect.CurrentTechnique : _techniques[techniqueIndex]!;
            if (techniqueIndex >= 0) _compiled[techniqueIndex] = true;
            if (effect.Version != _parameterVersion) {
                effect.Version = _parameterVersion;
                SetParameters(effect);
            }
            if (effect.BlueNoise != null) {
                // The built-in shader names its textures, and each technique's shader may keep
                // them on different units, so they go over by name and Apply places them.
                // A table that doesn't exist yet gets a texel of its own rather than another
                // texture: GL keeps sampling settings on the texture, so sharing one would hand
                // the noise the ramp's clamping. The shader never reads it in that case.
                effect.Texture?.SetValue(texture ?? _placeholder);
                effect.Band?.SetValue(_glyphAtlas?.Band ?? _placeholder);
                effect.Curve?.SetValue(_glyphAtlas?.Curve ?? _placeholder);
                effect.BlueNoise.SetValue(_blueNoise);
                effect.Ramp?.SetValue(_rampAtlas ?? _placeholder);
                foreach (EffectPass pass in technique.Passes) {
                    pass.Apply();
                    DrawTriangles(firstIndex, indexCount / 3);
                }
                return;
            }
            foreach (EffectPass pass in technique.Passes) {
                pass.Apply();
                // A replacement shader without named textures gets them on five fixed units, in
                // the order the built-in one first samples them.
                if (texture != null) _graphicsDevice.Textures[0] = texture;
                if (_glyphAtlas?.Band != null && _glyphAtlas.Curve != null) {
                    // Both glyph tables are read texel by texel as data, so they must arrive
                    // unfiltered; clamped because a padded lane's fetch is free to land anywhere.
                    _graphicsDevice.Textures[1] = _glyphAtlas.Band;
                    _graphicsDevice.SamplerStates[1] = SamplerState.PointClamp;
                    _graphicsDevice.Textures[2] = _glyphAtlas.Curve;
                    _graphicsDevice.SamplerStates[2] = SamplerState.PointClamp;
                }
                _graphicsDevice.Textures[3] = _blueNoise;
                _graphicsDevice.SamplerStates[3] = SamplerState.PointWrap;
                // The ramp unit stays bound to something valid even with no atlas: the shader
                // only samples it under a ramp flag no quad sets in that case.
                _graphicsDevice.Textures[4] = _rampAtlas ?? _placeholder;
                _graphicsDevice.SamplerStates[4] = SamplerState.PointClamp;

                DrawTriangles(firstIndex, indexCount / 3);
            }
        }

        private void DrawTriangles(int firstIndex, int count) {
#if FNA
            // FNA only has the XNA overload, which also takes the range of vertices.
            _graphicsDevice.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, _vertexBuffer.VertexCount, firstIndex, count);
#else
            _graphicsDevice.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, firstIndex, count);
#endif
        }

        // The technique for a stretch that uses these features, by index, or -1 for a
        // replacement shader. One that hasn't drawn yet would stall on its first compile, so
        // while some technique that has drawn covers them, that one stands in instead. A warmup
        // asks for exactly what it names, since compiling that is the point of it. Otherwise one
        // that has to compile also covers the rest of the flush that would. A replacement
        // shader may leave techniques out, and then the smallest one it has that covers them
        // draws instead.
        private int PickTechnique(int features) {
            if (!_anyAvailable) return -1;
            if (_warmupFeatures == 0) {
                int best = Smallest(features, _compiled);
                if (best >= 0) return best;
                int shared = Smallest(features | MissingFeatures(), _available);
                if (shared >= 0) return shared;
            }
            int pick = Smallest(features, _available);
            if (pick < 0) throw CannotDraw(features);
            return pick;
        }
        // Names only the features that are in the way, not everything the shape uses.
        private InvalidOperationException CannotDraw(int features) {
            for (int bit = 1; bit < FeatureSets; bit <<= 1) {
                if (Smallest(features & ~bit, _available) < 0) features &= ~bit;
            }
            string together = (features & (features - 1)) != 0 ? " on the same shape" : "";
            return new InvalidOperationException($"This shader can't draw {(ShapeFeatures)features}{together}.");
        }
        // The largest mixes of these features that some technique covers. That's all of them
        // together, unless the shader leaves techniques out.
        private List<int> Coverable(int features) {
            var mixes = new List<int>();
            if (!_anyAvailable || Smallest(features, _available) >= 0) {
                mixes.Add(features);
                return mixes;
            }
            int covered = 0;
            for (int i = 0; i < FeatureSets; i++) {
                if (!_available[i]) continue;
                int mix = i & features;
                covered |= mix;
                if (mixes.Exists(m => (m & mix) == mix)) continue;
                mixes.RemoveAll(m => (m & mix) == m);
                mixes.Add(mix);
            }
            if (covered != features) throw CannotDraw(features);
            return mixes;
        }
        // The features of every run in the flush that no compiled technique covers.
        private int MissingFeatures() {
            int missing = 0;
            for (int r = 0; r < _runCount; r++) {
                int endQuad = (r + 1 < _runCount ? _runs[r + 1].FirstIndex : _indexCount) / 6;
                int q = _runs[r].FirstIndex / 6;
                if (q == endQuad) continue;
                int features = _runs[r].ClipCount > 0 ? (int)ShapeFeatures.Clips : 0;
                for (; q < endQuad; q++) features |= QuadFeatures(q);
                if (Smallest(features, _compiled) < 0) missing |= features;
            }
            return missing;
        }
        // The smallest compiled technique for a stretch of a run that draws with whole, or whole
        // itself, which is about to compile if it hasn't.
        private int Cover(int features, int whole) {
            int best = Smallest(features, _compiled);
            return best >= 0 ? best : whole;
        }

        // The technique among a set of them, by bit, that covers these features and is quickest
        // to compile, or -1 if none does.
        private static int Smallest(int features, bool[] among) {
            int best = -1;
            for (int i = 0; i < FeatureSets; i++) {
                if (among[i] && (i & features) == features && (best < 0 || CompileCost(i) < CompileCost(best))) best = i;
            }
            return best;
        }
        // Roughly how much each feature adds to a version's compile, relative to the others.
        private static int CompileCost(int features) {
            int cost = 0;
            if ((features & (int)ShapeFeatures.Dashes) != 0) cost += 12;
            if ((features & (int)ShapeFeatures.Gradients) != 0) cost += 16;
            if ((features & (int)ShapeFeatures.BorderGradients) != 0) cost += 16;
            if ((features & (int)ShapeFeatures.Text) != 0) cost += 18;
            if ((features & (int)ShapeFeatures.EllipsesAndPaths) != 0) cost += 10;
            if ((features & (int)ShapeFeatures.Clips) != 0) cost += 3;
            if ((features & (int)ShapeFeatures.Ramps) != 0) cost += 9;
            if ((features & (int)ShapeFeatures.DenseText) != 0) cost += 9;
            return cost;
        }

        // Which ShapeFeatures a quad uses, apart from clips, which belong to its run. The quad's
        // first vertex says, in the packed meta it carries for the shader and in the negated color
        // lanes that flag a palette, a ramp or a color ramp. A border on the fill's own gradient
        // reuses the fill's result in the shader, so only a border that differs needs its own.
        private int QuadFeatures(int q) {
            const ulong flags = 0x8000800080008000ul;
            ref VertexShape v = ref _vertices[q * 4];
            int meta = (int)v.TextureCoordinate.W;
            int shape = meta % 16;
            int fillStyle = meta / 16 % 64;
            int borderStyle = meta / 1024 % 64;
            int dash = meta / 262144 % 4;
            bool fillRows = ((v.FillA | v.FillB) & flags) != 0;
            bool borderRows = ((v.BorderA | v.BorderB) & flags) != 0;
            int features = 0;
            if (dash != 0) features |= (int)ShapeFeatures.Dashes;
            if (fillStyle % 16 != 0 || fillRows) features |= (int)ShapeFeatures.Gradients;
            if (fillRows) features |= (int)ShapeFeatures.Ramps;
            if ((borderStyle % 16 != 0 || borderRows)
                && !(borderStyle == fillStyle && v.FillA == v.BorderA && v.FillB == v.BorderB && v.FillCoord == v.BorderCoord && v.Meta3.X == v.Meta3.Z && v.Meta3.Y == v.Meta3.W)) {
                features |= (int)ShapeFeatures.BorderGradients;
                if (borderRows) features |= (int)ShapeFeatures.Ramps;
            }
            if (shape == (int)VertexShape.Shape.Glyph || shape == (int)VertexShape.Shape.EvenOdd) {
                features |= (int)ShapeFeatures.Text;
                if (v.Meta2.Y < 0f) features |= (int)ShapeFeatures.DenseText;
            }
            if (shape == (int)VertexShape.Shape.Ellipse || shape == (int)VertexShape.Shape.Path) features |= (int)ShapeFeatures.EllipsesAndPaths;
            return features;
        }

        // How many pixels a stretch of quads covers, overlaps counted twice, up to the split
        // threshold. A quad's corners go around it in order, so half the cross product of its
        // diagonals is its area.
        private float ScreenArea(int firstQuad, int endQuad) {
            float area = 0f;
            for (int q = firstQuad; q < endQuad && area < _splitArea; q++) {
                Vector2 a = ToScreen(_vertices[q * 4].Position);
                Vector2 b = ToScreen(_vertices[q * 4 + 1].Position);
                Vector2 c = ToScreen(_vertices[q * 4 + 2].Position);
                Vector2 d = ToScreen(_vertices[q * 4 + 3].Position);
                area += MathF.Abs((c.X - a.X) * (d.Y - b.Y) - (c.Y - a.Y) * (d.X - b.X)) * 0.5f;
            }
            return area;
        }
        private Vector2 ToScreen(Vector2 p) {
            float cx = p.X * _worldToClip.M11 + p.Y * _worldToClip.M21 + _worldToClip.M41;
            float cy = p.X * _worldToClip.M12 + p.Y * _worldToClip.M22 + _worldToClip.M42;
            float cw = p.X * _worldToClip.M14 + p.Y * _worldToClip.M24 + _worldToClip.M44;
            float iw = 1f / MathF.Max(cw, 1e-6f);
            return new Vector2(cx * iw * _halfViewport.X, cy * iw * _halfViewport.Y);
        }

        // Hands an effect what this flush draws with, apart from the textures. The shader only
        // reads the glyph tables' sizes under the glyph shape, so a batch that never drew one
        // leaves those parameters alone.
        private void SetParameters(ShaderEffect effect) {
            effect.ViewProjection.SetValue(_targetTransform);
            effect.HalfViewport?.SetValue(_targetHalfViewport);
            effect.PixelFootprint?.SetValue(PixelFootprint());
            effect.DitherScale?.SetValue(DitherStrength / 255f);
            effect.DitherMode?.SetValue(DitherNoiseSource == DitherNoise.BlueNoise ? 1f : 0f);
            effect.RampTexel?.SetValue(new Vector2(1f / (Ramp.Width * 2), _rampAtlas != null ? 1f / _rampAtlas.Height : 0f));
            if (_glyphAtlas?.Band != null) {
                effect.BandTexSize?.SetValue(new Vector2(_glyphAtlas.Band.Width, _glyphAtlas.Band.Height));
                effect.BandTexel?.SetValue(new Vector2(1f / _glyphAtlas.Band.Width, 1f / _glyphAtlas.Band.Height));
            }
            if (_glyphAtlas?.Curve != null) {
                effect.CurveTexel?.SetValue(new Vector2(1f / _glyphAtlas.Curve.Width, 1f / _glyphAtlas.Curve.Height));
            }
            effect.ClipFrame?.SetValue(_clipFrames);
            effect.ClipSize?.SetValue(_clipSizes);
            effect.ClipCount?.SetValue((float)_clipCount);
        }

        // Brings the two glyph textures up to date with the table's arenas.
        private void UploadGlyphs() {
            if (_glyphs.Count == 0) return;
            _glyphAtlas ??= new GlyphAtlas();
            _glyphAtlas.Upload(_graphicsDevice, _glyphs);
        }

        // Brings the atlas up to date with the global registry by generation: rows the atlas
        // has never seen and rows recycled since it last looked both come back dirty, and
        // adjacent dirty rows coalesce into one SetData. Growth reallocates then refills, which
        // keeps every already packed row index valid. A row is two physical texels per curve
        // texel, values then integral.
        private void UploadRamps() {
            int count = _ramps.Count;
            if (count == 0) return;
            if (_rampAtlas == null || _rampAtlas.Height < count) {
                _rampAtlas?.Dispose();
                int rows = 16;
                while (rows < count) rows *= 2;
                _rampAtlas = new Texture2D(_graphicsDevice, Ramp.Width * 2, rows, false, SurfaceFormat.Color);
                Array.Clear(_rampGenUploaded);
            }
            _ramps.CollectDirty(_rampGenUploaded, _rampDirty, ref _rampBuffer);
            for (int k = 0; k < _rampDirty.Count;) {
                if (_rampDirty[k] >= _rampAtlas.Height) {
                    // Added between the size check and the collect. Only quads packed after this
                    // flush can reference it, so it waits for the next one, unstamped.
                    _rampGenUploaded[_rampDirty[k]] = 0;
                    k++;
                    continue;
                }
                int run = 1;
                while (k + run < _rampDirty.Count && _rampDirty[k + run] == _rampDirty[k] + run && _rampDirty[k + run] < _rampAtlas.Height) run++;
                _rampAtlas.SetData(0, new Rectangle(0, _rampDirty[k], Ramp.Width * 2, run), _rampBuffer, k * Ramp.Width * 8, run * Ramp.Width * 8);
                k += run;
            }
        }
        // World units per pixel at a point on the z = 0 plane: the largest singular value
        // of the screen→world Jacobian of the view, projection and viewport chain. It is a
        // conservative bound used to grow quads around the AA band and to inset hollow
        // holes; the shader derives the actual per-pixel AA width itself.
        // The style rides in the sign of the width the shader reads, which costs nothing:
        // every interpolator is spoken for and the packed meta is one doubling short of what
        // one carries exactly. A call that passes a negative width asks for the centered band
        // whatever the batch is set to. See the note at the top of ShapePixel.
        private float Aa(float aaSize) => AAStyle == AAStyle.Centered ? -MathF.Abs(aaSize) : aaSize;

        // The sign of aaSize says where the fade sits, not how wide it is, so every margin
        // measures it with Abs. A centred fade only reaches half this far past the edge, which
        // leaves a quad slightly larger than it has to be rather than slightly smaller.
        private float AaOffset(float aaSize) => _pixelSize * MathF.Abs(aaSize);

        private float PixelSizeAt(Vector2 p) {
            float cx = p.X * _worldToClip.M11 + p.Y * _worldToClip.M21 + _worldToClip.M41;
            float cy = p.X * _worldToClip.M12 + p.Y * _worldToClip.M22 + _worldToClip.M42;
            float cw = p.X * _worldToClip.M14 + p.Y * _worldToClip.M24 + _worldToClip.M44;
            float iw2 = 1f / MathF.Max(cw * cw, 1e-12f);
            // World→screen Jacobian. The screen y flip is dropped, only magnitudes matter.
            float jxx = (_worldToClip.M11 * cw - cx * _worldToClip.M14) * iw2 * _halfViewport.X;
            float jxy = (_worldToClip.M21 * cw - cx * _worldToClip.M24) * iw2 * _halfViewport.X;
            float jyx = (_worldToClip.M12 * cw - cy * _worldToClip.M14) * iw2 * _halfViewport.Y;
            float jyy = (_worldToClip.M22 * cw - cy * _worldToClip.M24) * iw2 * _halfViewport.Y;
            float a = jxx * jxx + jxy * jxy + jyx * jyx + jyy * jyy;
            float det = MathF.Abs(jxx * jyy - jxy * jyx);
            if (det <= 1e-20f) return _pixelSize; // Degenerate view, keep the previous estimate.
            float sMax = MathF.Sqrt(0.5f * (a + MathF.Sqrt(MathF.Max(a * a - 4f * det * det, 0f))));
            return sMax / det; // 1 / σmin of world→screen = σmax of screen→world.
        }

        // The least and the most world units a pixel spans, which is what the shader antialiases
        // with. Zero under perspective, where it differs per pixel and the shader works it out.
        private Vector2 PixelFootprint() {
            if (_isPerspective) return Vector2.Zero;
            ref Matrix t = ref _targetTransform;
            // The viewport being drawn to, which a target set since Begin may have changed.
            Viewport viewport = _graphicsDevice.Viewport;
            float halfWidth = viewport.Width * 0.5f / t.M44;
            float halfHeight = viewport.Height * 0.5f / t.M44;
            float jxx = t.M11 * halfWidth;
            float jxy = t.M21 * halfWidth;
            float jyx = t.M12 * halfHeight;
            float jyy = t.M22 * halfHeight;
            float a = jxx * jxx + jxy * jxy + jyx * jyx + jyy * jyy;
            float det = MathF.Abs(jxx * jyy - jxy * jyx);
            if (!(det > 1e-20f)) return Vector2.Zero;
            float sMax = MathF.Sqrt(0.5f * (a + MathF.Sqrt(MathF.Max(a * a - 4f * det * det, 0f))));
            return new Vector2(1f / sMax, sMax / det);
        }

        // Under perspective the pixel size varies across the plane, so each draw call
        // resamples around its own shape and keeps the worst case for quad expansion.
        // Clip w is linear over the plane, so boundary samples dominate interior ones.
        private void UpdatePixelSize(Vector2 center, float extent) {
            if (!_isPerspective) return;
            _pixelSize = SamplePixelSize(center, extent);
        }
        private void UpdatePixelSize(Vector2 a, Vector2 b, float extent) {
            if (!_isPerspective) return;
            _pixelSize = MathF.Max(SamplePixelSize(a, extent), SamplePixelSize(b, extent));
        }
        private void UpdatePixelSize(Vector2 a, Vector2 b, Vector2 c, float extent) {
            if (!_isPerspective) return;
            _pixelSize = MathF.Max(MathF.Max(SamplePixelSize(a, extent), SamplePixelSize(b, extent)), SamplePixelSize(c, extent));
        }
        private float SamplePixelSize(Vector2 center, float extent) {
            float p = PixelSizeAt(center);
            if (extent <= 0f) return p;
            float d = extent * 0.70710678f;
            p = MathF.Max(p, PixelSizeAt(center + new Vector2(extent, 0f)));
            p = MathF.Max(p, PixelSizeAt(center - new Vector2(extent, 0f)));
            p = MathF.Max(p, PixelSizeAt(center + new Vector2(0f, extent)));
            p = MathF.Max(p, PixelSizeAt(center - new Vector2(0f, extent)));
            p = MathF.Max(p, PixelSizeAt(center + new Vector2(d, d)));
            p = MathF.Max(p, PixelSizeAt(center - new Vector2(d, d)));
            p = MathF.Max(p, PixelSizeAt(center + new Vector2(d, -d)));
            p = MathF.Max(p, PixelSizeAt(center + new Vector2(-d, d)));
            return p;
        }

        // MathF.Sin and MathF.Cos are JIT intrinsics, so the compiler folds repeats of the same
        // angle together across everything it inlines. MathF.SinCos is a call into the runtime:
        // slower on its own, and opaque to that folding. Measurably so - going the other way cost
        // the rotated shapes half their speed again.
        private static (float Sin, float Cos) SinCos(float a) {
            return (MathF.Sin(a), MathF.Cos(a));
        }
        private static Vector2 Rotate(Vector2 a, Vector2 origin, float rotation) {
            (float sin, float cos) = SinCos(rotation);
            return Rotate(a, origin, sin, cos);
        }
        // Every corner of a shape turns about the same center by the same angle, so the sine and
        // cosine are taken once for the whole shape. Called per corner the way it used to be, that
        // was four trig calls a corner, since the expression named each of them twice.
        private static Vector2 Rotate(Vector2 a, Vector2 origin, float sin, float cos) {
            float x = a.X - origin.X;
            float y = a.Y - origin.Y;
            return new Vector2(origin.X + x * cos - y * sin, origin.Y + x * sin + y * cos);
        }
        private static void RotateQuad(ref Vector2 a, ref Vector2 b, ref Vector2 c, ref Vector2 d, Vector2 origin, float rotation) {
            (float sin, float cos) = SinCos(rotation);
            a = Rotate(a, origin, sin, cos);
            b = Rotate(b, origin, sin, cos);
            c = Rotate(c, origin, sin, cos);
            d = Rotate(d, origin, sin, cos);
        }
        private static float Mod(float x, float m) {
            return (x % m + m) % m;
        }
        // True when a gradient still has to be mapped into world space. Worth asking before the
        // call, because the angle the mapping wants is an atan2 the shape has no other use for.
        private static bool IsLocal(in Gradient g1, in Gradient g2) {
            return g1.IsLocal || g2.IsLocal;
        }
        private static void GradientToWorld(ref Gradient g1, ref Gradient g2, Vector2 center, Vector2 offset, float rotation) {
            if (!IsLocal(g1, g2)) return;
            (float sin, float cos) = SinCos(rotation);
            if (g1.IsLocal) GradientToWorld(ref g1, center, offset, sin, cos);
            if (g2.IsLocal) GradientToWorld(ref g2, center, offset, sin, cos);
        }
        private static void GradientToWorld(ref Gradient g, Vector2 center, Vector2 offset, float sin, float cos) {
            g.AXY = Rotate(g.AXY + offset, Vector2.Zero, sin, cos);
            g.BXY = Rotate(g.BXY + offset, Vector2.Zero, sin, cos);

            g.AXY += center;
            g.BXY += center;
        }

        private static Vector2 GetUV(Texture2D texture, Vector2 xy) {
            return new Vector2(xy.X / texture.Width, xy.Y / texture.Height);
        }

        private void PrepareQuad() {
            if (!_beginCalled) {
                throw new InvalidOperationException("Begin must be called before drawing.");
            }
            EnsureSizeOrDouble(ref _vertices, _vertexCount + 4);
            _indicesChanged = EnsureSizeOrDouble(ref _indices, _indexCount + 6) || _indicesChanged;
            if (_clipsChanged) StartClipRun();
        }

        // The gradient-taking form also seats the rows the quad's ramps and color ramps need,
        // before anything packs. Rows pin from first pack to flush, so a table refusing means
        // this batch referenced 256 distinct curves since its last flush, and drawing them is
        // what makes room; after the flush nothing is pinned and the repin can't fail. The
        // flush also ends every run, so the quad starts a new one.
        private void PrepareQuad(in Gradient fill, in Gradient border) {
            PrepareQuad();
            if (fill.R != null || fill.Colors != null || border.R != null || border.Colors != null) {
                if (!PinRamps(fill, border)) {
                    Flush();
                    PrepareQuad();
                    PinRamps(fill, border);
                }
            }
        }
        // Same, for the one shape with a fill and no border: a glyph.
        private void PrepareQuad(in Gradient fill) {
            PrepareQuad();
            if (fill.R != null || fill.Colors != null) {
                if (!PinRamps(fill)) {
                    Flush();
                    PrepareQuad();
                    PinRamps(fill);
                }
            }
        }
        private bool PinRamps(in Gradient fill, in Gradient border) {
            return PinRamps(fill) && PinRamps(border);
        }
        private bool PinRamps(in Gradient g) {
            return (g.Colors == null || g.Colors.TryPin(_ramps, ColorSpace))
                && (g.R == null || g.R.TryPin(_ramps));
        }

        // Hollow shapes (rings, arcs, transparent fills with a border) only shade a thin band, so they
        // get a mesh that skips the interior instead of one big quad. The pixel shader reads the SDF
        // from linearly interpolated local coordinates, so any mesh renders identically as long as each
        // vertex carries the local coordinate that matches its world position. Only worth doing once
        // the skipped interior is large on screen: the mesh multiplies vertex count.
        private const float _hollowMinHolePixels = 32f;
        // How deep a rounded corner's inner arc has to be before the hole follows it.
        private const float _hollowArcPixels = 24f;
        // Chords may overshoot the band by up to this sagitta; sector counts scale with radius to hold it.
        private const float _hollowMaxSagPixels = 2f;
        private const int _hollowMaxSectors = 128;
        // How far past the join arc a round joint's miter tip may reach before it stops being
        // worth standing in for the fan. Pure overdraw, not error, so the budget buys vertices.
        private const float _pathMiterForFanPixels = 1f;
        // How much of a tapered joint's outline may be cut away before the joint goes to
        // overlapping slabs. A quarter pixel sits well inside the antialiasing band, so what is
        // lost softens the edge instead of stepping it; past that it reads as a nick with a hard
        // side to it. Buys back the fill and the single blend on every joint that tapers gently,
        // which on a pressure stroke is nearly all of them.
        private const float _pathTaperBitePixels = 0.25f;

        private static bool IsTransparent(in Gradient g) {
            return g.AC.A == 0 && g.BC.A == 0;
        }

        // Whether a large shape goes out as its band around a hole instead of one quad: either
        // nothing shows in the hole, or a flat fill does and the hole draws faster on its own.
        private static bool Hollows(in Gradient fill, float thickness, out bool interior) {
            interior = fill.S == Gradient.Shape.None && !fill.IsPalette && fill.R == null && fill.Colors == null && !IsTransparent(fill);
            return interior || thickness > 0f && IsTransparent(fill);
        }

        // The hole of a shape with a flat fill: every pixel in it is past the border and all the
        // fades, so it is the fill and nothing else, and the shader hands that over without
        // working out a distance. Fanned from its first corner, wound the way culling keeps.
        private void EmitInterior(Vector2 origin, float rotation, ReadOnlySpan<Vector2> hole, in Gradient fill, float aaSize) {
            (float sin, float cos) = SinCos(rotation);
            Vector2 W(Vector2 l) => origin + new Vector2(l.X * cos - l.Y * sin, l.X * sin + l.Y * cos);
            bool reverse = PolygonArea(hole) < 0f;
            int n = hole.Length;
            int At(int i) => reverse ? (n - i) % n : i;
            PrepareQuad(fill, fill);
            VertexShape template = new(Vector2.Zero, Vector2.Zero, VertexShape.Shape.Interior, fill, fill, 0f, 0f, aaSize: Aa(aaSize), colorSpace: ColorSpace, ramps: _ramps);
            for (int j = 1; j + 1 < n; j += 2) {
                PrepareQuad();
                template.CopyTo(ref _vertices[_vertexCount + 0], W(hole[At(j)]), Vector2.Zero);
                template.CopyTo(ref _vertices[_vertexCount + 1], W(hole[At(j + 1)]), Vector2.Zero);
                template.CopyTo(ref _vertices[_vertexCount + 2], W(hole[At(Math.Min(j + 2, n - 1))]), Vector2.Zero);
                template.CopyTo(ref _vertices[_vertexCount + 3], W(hole[At(0)]), Vector2.Zero);
                _vertexCount += 4;
                _indexCount += 6;
            }
        }

        private void EmitHollowQuad(Vector2 w0, Vector2 w1, Vector2 w2, Vector2 w3, Vector2 l0, Vector2 l1, Vector2 l2, Vector2 l3, VertexShape.Shape shape, Gradient fill, Gradient border, float thickness, float sdfSize, float height, float aaSize, float rounded, float a, float b, float c, float d, int dash = 0) {
            PrepareQuad(fill, border);

            VertexShape v = new(w0, l0, shape, fill, border, thickness, sdfSize, height, aaSize: Aa(aaSize), rounded: rounded, a: a, b: b, c: c, d: d, colorSpace: ColorSpace, ramps: _ramps, dash: dash);
            _vertices[_vertexCount + 0] = v;
            v.CopyTo(ref _vertices[_vertexCount + 1], w1, l1);
            v.CopyTo(ref _vertices[_vertexCount + 2], w2, l2);
            v.CopyTo(ref _vertices[_vertexCount + 3], w3, l3);

            _vertexCount += 4;
            _indexCount += 6;
        }

        // Covers the band between two concentric (possibly elliptical) rings with a fan of quads.
        // Angles are measured from the local +y axis to line up with the arc and ring SDFs. Outer
        // vertices circumscribe the band so the chords never clip it; inner vertices sit on the hole
        // boundary so their chords only dip into the hole. Quads are wound clockwise on screen.
        private void EmitHollowAnnulus(Vector2 origin, float rotation, Vector2 localCenter, float angleCenter, float halfSpan, Vector2 axesInner, Vector2 axesOuter, bool wrap, VertexShape.Shape shape, Gradient fill, Gradient border, float thickness, float sdfSize, float height, float aaSize, float rounded, float a, float b, float c, float d, int dash = 0, bool interior = false) {
            float rMax = MathF.Max(axesOuter.X, axesOuter.Y);
            float phi = MathF.Acos(MathF.Max(1f - _hollowMaxSagPixels * _pixelSize / rMax, 0f));
            int n = Math.Clamp((int)MathF.Ceiling(halfSpan / MathF.Max(phi, 1e-4f)), 3, _hollowMaxSectors);
            float step = 2f * halfSpan / n;
            float overshoot = 1f / MathF.Cos(step * 0.5f);

            (float sinR, float cosR) = SinCos(rotation);
            Vector2 W(Vector2 l) => origin + new Vector2(l.X * cosR - l.Y * sinR, l.X * sinR + l.Y * cosR);

            (float sinT, float cosT) = SinCos(angleCenter - halfSpan);
            Vector2 first = new(sinT, cosT);
            Vector2 outerPrev = localCenter + axesOuter * first * overshoot;
            Vector2 innerPrev = localCenter + axesInner * first;
            // A full ring with a flat fill also covers its hole, through the same inner points.
            Span<Vector2> hole = interior ? stackalloc Vector2[n] : Span<Vector2>.Empty;
            if (interior) hole[0] = innerPrev;
            for (int i = 1; i <= n; i++) {
                Vector2 dir;
                if (i < n) {
                    (sinT, cosT) = SinCos(angleCenter - halfSpan + i * step);
                    dir = new Vector2(sinT, cosT);
                } else if (wrap) {
                    dir = first; // Exact repeat keeps the wrap seam watertight.
                } else {
                    (sinT, cosT) = SinCos(angleCenter + halfSpan);
                    dir = new Vector2(sinT, cosT);
                }

                Vector2 outerCur = localCenter + axesOuter * dir * overshoot;
                Vector2 innerCur = localCenter + axesInner * dir;

                EmitHollowQuad(W(outerCur), W(outerPrev), W(innerPrev), W(innerCur), outerCur, outerPrev, innerPrev, innerCur, shape, fill, border, thickness, sdfSize, height, aaSize, rounded, a, b, c, d, dash);

                outerPrev = outerCur;
                innerPrev = innerCur;
                if (interior && i < n) hole[i] = innerCur;
            }
            if (interior) EmitInterior(origin, rotation, hole, fill, aaSize);
        }

        private enum PathJointMode : byte {
            Partition = 0, // Both quads end on the shared inner miter point: exact single-blend seam.
            Overlap = 1,   // Segment too short for the miter: slabs run to their full corners and overlap.
            Reversal = 2   // Bisector degenerates: both segments get overlapping round caps.
        }
        private struct PathJoint {
            public PathJointMode Mode;
            public PathJoin Join;   // Effective join; dashed non-round styles fall back to Round outside Partition mode.
            public bool Clip;       // A miter clipped flat at the miter limit, end mode 5.
            public bool Cut;        // Partition only: MOut stops short of the miter tip, on the bevel or clip line's AA edge.
            public float Reach;     // How far MOut stands from the joint along the bisector, when Cut.
            public float Sign;      // Which side of the incoming segment the inner miter is on.
            public Vector2 BIn;     // Inner miter point, on both offset lines (Partition mode only).
            public Vector2 MOut;    // Outer miter tip, or the bevel or clip cut's far corner on the bisector.
            public bool FlatCut;    // Round joint cut straight across the bisector, from BIn to MOut.
            public Vector2 E1Prev;  // Outer wall corner of the incoming segment; first fan vertex.
            public Vector2 E1Next;  // Outer wall corner of the outgoing segment; last fan vertex.
            public Vector2 WPrev;   // Overlap wedges only: where the cut leaves each outer wall.
            public Vector2 WNext;
            public int WedgePrev;   // Overlap wedges only: corners past the joint, see SharpCorner.
            public int WedgeNext;
            public float Theta;     // Turn angle of the joint.
            public float Demand;    // Solid only: how far along each segment the inner miter runs.
            public float CHalf;     // Cosine and sine of half the turn angle.
            public float SHalf;
            public int Chords;
            public float Overshoot; // Chord vertices circumscribe the join arc by this factor.
            // Dashed only, from here on.
            public float TauCode;   // Turn angle as an 11 bit code over [0, pi].
            public float DashRadiusCode; // The pattern's circle as a 7 bit code over [0, 2 * radius].
            public float DashTangent; // How far back along each segment the pattern meets that circle.
            public float DashFan;   // Pattern length around the circle.
            public float DashStart; // Where the pattern reaches the circle.
        }

        // What a dashed half needs from one end of its segment. Sign is the joint's own, which
        // says where the inside of its turn is, and stays 0 where the pattern runs straight.
        private struct PathEnd {
            public float Mode;
            public float TauCode;
            public float RadiusCode;
            public float Sign;
            public float Start;     // Where the pattern reaches the end's circle.
        }

        private static PathEnd PathEndOf(in PathJoint jd, bool joint, bool square, PathCap cap, float capStart) {
            if (!joint) return new PathEnd { Mode = (float)cap, Start = capStart };
            if (square || jd.Mode != PathJointMode.Partition) return new PathEnd { Start = jd.DashStart };
            return new PathEnd {
                Mode = jd.Join == PathJoin.Round ? 0f : JoinEndMode(jd),
                TauCode = jd.TauCode,
                RadiusCode = jd.DashRadiusCode,
                Sign = jd.Sign,
                Start = jd.DashStart,
            };
        }

        // One half of a dashed path segment. Its frame puts the joint or cap at its own end at
        // the origin, with x running into the segment and y on the outer side of the joint's turn.
        private struct PathPiece {
            public Vector2 Origin;
            public Vector2 X;
            public Vector2 Y;
            public float Radius;    // Half width at the origin.
            public float RadiusFar; // Half width at the segment's other end.
            public float Length;    // Of the whole segment, negative for the half that leaves a joint.
            public float Turns;     // The two ends' turns as 11 bit codes, this end's above.
            public float Codes;     // End mode, the far circle's side, both circles' codes, then the miter limit.
            public float FracPhase; // The pattern, with its phase counted from this end's circle.
        }

        // nrm is the segment's left normal. Both halves of a segment and both halves at a joint
        // share an end's pattern position exactly, so each counts its phase from its own end.
        // clipCode is the path's miter limit as the shader reads it, which tops the codes off at
        // 2^24, as far as a float counts exactly.
        private static PathPiece PathHalf(in PathEnd own, in PathEnd far, Vector2 origin, Vector2 x, Vector2 nrm, bool leaving, float radius, float radiusFar, float len, in ResolvedDash rd, float clipCode) {
            // A joint's inner side is +Sign along the left normal.
            Vector2 y = own.Sign != 0f ? -own.Sign * nrm : nrm;
            float farSide = far.Sign * Vector2.Dot(nrm, y) < 0f ? 1f : 0f;
            float phase = rd.Phase - own.Start / rd.Period;
            phase -= MathF.Floor(phase);
            return new PathPiece {
                Origin = origin,
                X = x,
                Y = y,
                Radius = radius,
                RadiusFar = radiusFar,
                Length = leaving ? -len : len,
                Turns = PackedPair.Pack(own.TauCode, far.TauCode),
                Codes = own.Mode + 8f * (farSide + 2f * (own.RadiusCode + 128f * (far.RadiusCode + 128f * clipCode))),
                FracPhase = PackedPair.Pack11(rd.Frac, phase),
            };
        }

        // A dashed path's half as a fan of quads from its first vertex. The rounding slot carries
        // the pattern's fraction and phase, which a path never rounds with, and the four spare
        // channels carry the turns, the codes, the far half width and the period.
        private void EmitPathPiece(in PathPiece pc, ReadOnlySpan<Vector2> poly, in Gradient fill, in Gradient border, float thickness, float aaSize, in ResolvedDash rd) {
            for (int k = 1; k + 1 < poly.Length; k += 2) {
                Vector2 w0 = poly[0];
                Vector2 w1 = poly[k];
                Vector2 w2 = poly[k + 1];
                Vector2 w3 = poly[Math.Min(k + 2, poly.Length - 1)];
                EmitHollowQuad(w0, w1, w2, w3, PieceLocal(pc, w0), PieceLocal(pc, w1), PieceLocal(pc, w2), PieceLocal(pc, w3), VertexShape.Shape.Path, fill, border, thickness, pc.Radius, pc.Length, aaSize, pc.FracPhase, pc.Turns, pc.Codes, pc.RadiusFar, rd.Period, rd.TypeDigit);
            }
        }
        private static Vector2 PieceLocal(in PathPiece pc, Vector2 w) {
            Vector2 r = w - pc.Origin;
            return new Vector2(Vector2.Dot(r, pc.X), Vector2.Dot(r, pc.Y));
        }

        // The radius a butt dash pattern turns a corner on, which runs wider than the shape's
        // rounding so the center every cut in that corner converges on lands past the border
        // band's inner edge instead of inside it.
        private static float PatternRadius(float rounded, float thickness, float cap) {
            return MathF.Max(rounded, MathF.Min(1.5f * thickness, cap));
        }

        // The eight corners of a chamfer box, clockwise on screen from where the top edge leaves
        // the top-left cut.
        private static void ChamferCorners(Vector2 half, float cTL, float cTR, float cBR, float cBL, Span<Vector2> corners) {
            corners[0] = new Vector2(-half.X + cTL, -half.Y);
            corners[1] = new Vector2(half.X - cTR, -half.Y);
            corners[2] = new Vector2(half.X, -half.Y + cTR);
            corners[3] = new Vector2(half.X, half.Y - cBR);
            corners[4] = new Vector2(half.X - cBR, half.Y);
            corners[5] = new Vector2(-half.X + cBL, half.Y);
            corners[6] = new Vector2(-half.X, half.Y - cBL);
            corners[7] = new Vector2(-half.X, -half.Y + cTL);
        }

        // The first and last vertices reuse the stored wall corners so the fan shares them bitwise with
        // the segment quads, mirroring the exact-repeat trick in EmitHollowAnnulus.
        private static Vector2 PathFanVertex(in PathJoint jd, Vector2 joint, float baseAngle, float step, float reach, int t) {
            if (t == 0) return jd.E1Prev;
            if (t == jd.Chords) return jd.E1Next;
            (float sin, float cos) = SinCos(baseAngle + step * t);
            return joint + new Vector2(cos, sin) * reach;
        }

        // A path quad's local coordinates live in its segment's frame: x along the segment, y across it.
        // Meta2 carries the packed end modes, the bevel plane angles for StrokeSDF, and the far end's
        // half width, which equals radius on a uniform path and tells the shader to take the plain
        // capsule. joints rides in the rounding slot, see JointCodes.
        private void EmitPathQuad(Vector2 origin, Vector2 u, Vector2 nrm, float len, Vector2 w0, Vector2 w1, Vector2 w2, Vector2 w3, in Gradient fill, in Gradient border, float thickness, float radius, float radiusEnd, float aaSize, float modes, float angStart, float angEnd, float joints = 0f) {
            Vector2 Local(Vector2 w) {
                Vector2 r = w - origin;
                return new Vector2(Vector2.Dot(r, u), Vector2.Dot(r, nrm));
            }
            EmitHollowQuad(w0, w1, w2, w3, Local(w0), Local(w1), Local(w2), Local(w3), VertexShape.Shape.Path, fill, border, thickness, radius, len, aaSize, joints, modes, angStart, angEnd, radiusEnd);
        }

        // One quad per edge between two nested convex polygons with matching corner counts. Adjacent
        // quads share their mitre edges exactly so the frame is watertight. Corners must be listed
        // clockwise on screen.
        private void EmitHollowFrame(Vector2 origin, float rotation, ReadOnlySpan<Vector2> outer, ReadOnlySpan<Vector2> inner, VertexShape.Shape shape, Gradient fill, Gradient border, float thickness, float sdfSize, float height, float aaSize, float rounded, float a, float b, float c, float d) {
            (float sinR, float cosR) = SinCos(rotation);
            Vector2 W(Vector2 l) => origin + new Vector2(l.X * cosR - l.Y * sinR, l.X * sinR + l.Y * cosR);

            for (int i = 0; i < outer.Length; i++) {
                int j = i + 1 == outer.Length ? 0 : i + 1;
                EmitHollowQuad(W(outer[i]), W(outer[j]), W(inner[j]), W(inner[i]), outer[i], outer[j], inner[j], inner[i], shape, fill, border, thickness, sdfSize, height, aaSize, rounded, a, b, c, d);
            }
        }

        // One corner of a dashed outline, in the shape's own frame. The pattern runs straight
        // along each edge and around one circle at each corner, which can be wider than the
        // rounding; Start is where the pattern reaches that circle.
        private struct OutlineCorner {
            public Vector2 Fillet;
            public Vector2 N1; // Outward normal of the edge coming in.
            public Vector2 N2; // Outward normal of the edge going out.
            public Vector2 Bisector;
            public float Turn;
            public float CosHalf; // Of half the turn, which is what the bisector makes with each normal.
            public float TanHalf;
            public float Radius;
            public float Cut; // How far back along both edges a square corner is cut straight across.
            public float PatternRadius;
            public float Start;
            public Vector3 Beyond; // The line of an edge past the splits that can still be the nearest: its normal and offset.
        }

        // A dashed outline goes out as one piece per corner: the corner and the half of each edge
        // beside it, up to the split where the next corner's piece takes over. A piece only ever
        // walks the pattern straight or around one circle, so the shader needs nothing shape
        // specific to dash. Each split is a line square across its edge, and the caller places
        // them along the outline's medial axis, so the distance inside a piece only ever involves
        // its own corner and two edges and stays exact all the way in. vertices are where the edge
        // lines meet, clockwise on screen, and edge k runs from vertex k to vertex k + 1 with its
        // split at splits[k]. Piece k closes inward through inner[innerEnds[k - 1]..innerEnds[k]],
        // listed from its outgoing split around to its incoming one. A corner can also be a square
        // one cut straight across, and can be handed the circle its pattern turns on; both stay
        // empty for everything but a chamfer. Returns false when the pattern comes out solid.
        private bool EmitDashedOutline(Vector2 origin, float rotation, ReadOnlySpan<Vector2> vertices, ReadOnlySpan<float> radii, ReadOnlySpan<Vector2> splits, ReadOnlySpan<Vector2> inner, ReadOnlySpan<int> innerEnds, Gradient fill, Gradient border, float thickness, float aaOffset, float aaSize, DashStyle dash, ReadOnlySpan<float> cuts = default, ReadOnlySpan<float> patternRadii = default, ReadOnlySpan<Vector3> beyond = default, bool startMidCorner = false) {
            int n = vertices.Length;
            Span<OutlineCorner> corners = stackalloc OutlineCorner[n];
            float length = ResolveOutline(vertices, radii, cuts, patternRadii, splits, thickness, dash.Cap == DashCap.Round, corners, out float perimeter);
            for (int k = 0; k < n; k++) corners[k].Beyond = beyond.IsEmpty ? _nothingBeyond : beyond[k];
            if (startMidCorner) {
                // The pattern counts from the middle of the last corner's circle rather than from
                // where it leaves it.
                ref OutlineCorner last = ref corners[n - 1];
                float shift = last.Turn * MathF.Max(last.PatternRadius - thickness * 0.5f, 0f) * 0.5f;
                for (int k = 0; k < n; k++) corners[k].Start += shift;
            }
            ResolvedDash pattern = dash.Resolve(length, closed: true, fit: perimeter);
            if (pattern.TypeDigit == 0) return false;

            // The colors and gradients pack once for the whole outline; each piece only changes its
            // corners and which corner of the outline it walks.
            PrepareQuad(fill, border);
            VertexShape template = new(Vector2.Zero, Vector2.Zero, VertexShape.Shape.OutlinePiece, fill, border, thickness, pattern.Period, pattern.Frac, aaSize: Aa(aaSize), colorSpace: ColorSpace, ramps: _ramps, dash: pattern.TypeDigit);

            // Past the band and its fade a transparent fill leaves nothing to draw, and a flat
            // one is nothing but its color, so a piece skips its share of the hole once that
            // share is worth the extra quad, and a flat fill draws the share as an interior. The
            // piece's inner edge then runs from each split to one point on the corner's
            // bisector, where the band's inner side crosses it.
            float depth = thickness + aaOffset + _pixelSize;
            float minHole = 2f * _hollowMinHolePixels * _pixelSize;
            bool hollow = Hollows(fill, thickness, out bool interior);
            Span<bool> skips = stackalloc bool[n];
            Span<Vector2> holes = stackalloc Vector2[n];
            Span<Vector2> outer = stackalloc Vector2[2 * n];
            Span<int> outerCounts = stackalloc int[n];
            Span<Vector2> poly = stackalloc Vector2[16];
            for (int k = 0; k < n; k++) outerCounts[k] = OuterChain(corners[k], aaOffset, outer[(2 * k)..]);
            for (int k = 0; hollow && k < n; k++) {
                ref OutlineCorner c = ref corners[k];
                ReadOnlySpan<Vector2> chain = inner[(k == 0 ? 0 : innerEnds[k - 1])..innerEnds[k]];
                bool deep = true;
                for (int i = 0; i < chain.Length; i++) deep &= PieceDistance(c, chain[i]) < -depth;
                if (!deep) continue;
                Vector2 hole = HollowCorner(c, depth);
                Vector2 s1 = splits[k == 0 ? n - 1 : k - 1];
                Vector2 s2 = splits[k];
                if (MathF.Max(BeyondDistance(c, hole), MathF.Max(BeyondDistance(c, s1 - c.N1 * depth), BeyondDistance(c, s2 - c.N2 * depth))) > -depth) continue;
                int m = 0;
                for (int i = 0; i < outerCounts[k]; i++) poly[m++] = outer[2 * k + i];
                poly[m++] = s2 + c.N2 * aaOffset;
                for (int i = 0; i < chain.Length; i++) poly[m++] = chain[i];
                poly[m++] = s1 + c.N1 * aaOffset;
                if (!InsideConvex(poly[..m], hole)) continue;
                // The share skipped: the hole corner, the two splits' inner points, and the chain.
                m = 0;
                poly[m++] = hole;
                poly[m++] = s2 - c.N2 * depth;
                for (int i = 0; i < chain.Length; i++) poly[m++] = chain[i];
                poly[m++] = s1 - c.N1 * depth;
                skips[k] = MathF.Abs(PolygonArea(poly[..m])) > minHole * minHole;
                holes[k] = hole;
            }

            (float sin, float cos) = SinCos(rotation);
            for (int k = 0; k < n; k++) {
                ref OutlineCorner c = ref corners[k];
                int prev = k == 0 ? n - 1 : k - 1;
                int next = k + 1 == n ? 0 : k + 1;
                Vector2 s1 = splits[prev];
                Vector2 s2 = splits[k];
                Vector2 f1 = s1 + c.N1 * aaOffset;
                Vector2 f2 = s2 + c.N2 * aaOffset;
                // A split's inner point is a vertex on both sides of it whenever either side skips
                // its hole, which keeps the two pieces' shared edge the same edge.
                Vector2 g1 = s1 - c.N1 * depth;
                Vector2 g2 = s2 - c.N2 * depth;
                int m = 0;
                if (skips[k]) {
                    poly[m++] = holes[k];
                    poly[m++] = g1;
                    poly[m++] = f1;
                    for (int i = 0; i < outerCounts[k]; i++) poly[m++] = outer[2 * k + i];
                    poly[m++] = f2;
                    poly[m++] = g2;
                } else {
                    // The fan starts on the outer corner, which no split runs through.
                    for (int i = 0; i < outerCounts[k]; i++) poly[m++] = outer[2 * k + i];
                    poly[m++] = f2;
                    if (skips[next]) poly[m++] = g2;
                    ReadOnlySpan<Vector2> chain = inner[(k == 0 ? 0 : innerEnds[k - 1])..innerEnds[k]];
                    for (int i = 0; i < chain.Length; i++) poly[m++] = chain[i];
                    if (skips[prev]) poly[m++] = g1;
                    poly[m++] = f1;
                }
                template.Meta2 = new Vector4(c.Turn, c.Cut > 0f ? -c.Cut : c.Radius, c.PatternRadius, c.Start + pattern.Start);
                EmitPieceFan(template, c, poly[..m], origin, sin, cos);
                if (skips[k] && interior) {
                    ReadOnlySpan<Vector2> chain = inner[(k == 0 ? 0 : innerEnds[k - 1])..innerEnds[k]];
                    m = 0;
                    poly[m++] = holes[k];
                    poly[m++] = g2;
                    for (int i = 0; i < chain.Length; i++) poly[m++] = chain[i];
                    poly[m++] = g1;
                    EmitInterior(origin, rotation, poly[..m], fill, aaSize);
                }
            }
            return true;
        }

        // The same, for an outline whose splits all meet in one point.
        private bool EmitDashedOutline(Vector2 origin, float rotation, ReadOnlySpan<Vector2> vertices, ReadOnlySpan<float> radii, ReadOnlySpan<Vector2> splits, Vector2 hub, Gradient fill, Gradient border, float thickness, float aaOffset, float aaSize, DashStyle dash) {
            int n = vertices.Length;
            Span<Vector2> inner = stackalloc Vector2[n];
            Span<int> innerEnds = stackalloc int[n];
            for (int k = 0; k < n; k++) {
                inner[k] = hub;
                innerEnds[k] = k + 1;
            }
            return EmitDashedOutline(origin, rotation, vertices, radii, splits, inner, innerEnds, fill, border, thickness, aaOffset, aaSize, dash);
        }

        // Fills in every corner's frame and pattern circle, and returns the pattern's length along
        // with the outline's own.
        private static float ResolveOutline(ReadOnlySpan<Vector2> vertices, ReadOnlySpan<float> radii, ReadOnlySpan<float> cuts, ReadOnlySpan<float> patternRadii, ReadOnlySpan<Vector2> splits, float thickness, bool round, Span<OutlineCorner> corners, out float perimeter) {
            int n = vertices.Length;
            float rd = thickness * 0.5f;
            // Each edge's normal is worked out once, so the two corners either side of it share
            // it bit for bit and so do the points their pieces build from it.
            Vector2 first = EdgeNormal(vertices[n - 1], vertices[0]);
            Vector2 nIn = first;
            for (int k = 0; k < n; k++) {
                Vector2 v = vertices[k];
                Vector2 nOut = k + 1 < n ? EdgeNormal(v, vertices[k + 1]) : first;
                float cosT = Vector2.Dot(nIn, nOut);
                float sinT = nIn.X * nOut.Y - nIn.Y * nOut.X;
                float turn = MathF.Atan2(sinT, cosT);
                Vector2 bisector = Vector2.Normalize(nIn + nOut);
                float cosHalf = Vector2.Dot(bisector, nIn);
                float tanHalf = sinT / MathF.Max(1f + cosT, 1e-6f);
                float r = radii[k];
                // Round caps follow the band's own centerline, which has no arc where the corner
                // is tighter than half the band. A butt cut is a ray out of the circle's center,
                // and those meet there, so it turns on a wider circle that keeps them apart.
                // Either way the circle has to leave the edges before the splits either side, or
                // the next piece would read that stretch as straight.
                float room = MathF.Min(Vector2.Distance(v, splits[k == 0 ? n - 1 : k - 1]), Vector2.Distance(v, splits[k])) / MathF.Max(tanHalf, 1e-6f);
                float rp = k < patternRadii.Length && patternRadii[k] > 0f ? patternRadii[k] : MathF.Max(round ? r : PatternRadius(r, thickness, room * 0.5f), rd);
                corners[k] = new OutlineCorner {
                    Fillet = v - (nIn + nOut) * (r / MathF.Max(1f + cosT, 1e-6f)),
                    N1 = nIn,
                    N2 = nOut,
                    Bisector = bisector,
                    Turn = turn,
                    CosHalf = cosHalf,
                    TanHalf = tanHalf,
                    Radius = r,
                    Cut = k < cuts.Length ? cuts[k] : 0f,
                    PatternRadius = MathF.Min(rp, room),
                };
                nIn = nOut;
            }
            // The pattern starts where the last edge leaves the last corner's circle.
            float u = 0f;
            perimeter = 0f;
            for (int k = 0; k < n; k++) {
                int prev = k == 0 ? n - 1 : k - 1;
                ref OutlineCorner c = ref corners[k];
                float edge = Vector2.Distance(vertices[prev], vertices[k]);
                u += MathF.Max(edge - PatternTangent(corners[prev]) - PatternTangent(c), 0f);
                c.Start = u;
                u += c.Turn * MathF.Max(c.PatternRadius - rd, 0f);
                // A cut takes its length off both edges and puts back the diagonal across them.
                perimeter += edge - c.Radius * (2f * c.TanHalf - c.Turn) - c.Cut * (2f - MathF.Sqrt(2f));
            }
            return u;
        }

        private static Vector2 EdgeNormal(Vector2 a, Vector2 b) {
            Vector2 t = Vector2.Normalize(b - a);
            return new Vector2(t.Y, -t.X);
        }

        // How far back from the vertex the pattern's circle meets each edge.
        private static float PatternTangent(in OutlineCorner c) {
            return c.PatternRadius * c.TanHalf;
        }

        // Mirrors the piece's distance in the shader.
        private static readonly Vector3 _nothingBeyond = new(0f, 0f, 1e6f);
        private static float BeyondDistance(in OutlineCorner c, Vector2 p) => p.X * c.Beyond.X + p.Y * c.Beyond.Y - c.Beyond.Z;
        private static float PieceDistance(in OutlineCorner c, Vector2 p) => MathF.Max(CornerDistance(c, p), BeyondDistance(c, p));
        private static float CornerDistance(in OutlineCorner c, Vector2 p) {
            Vector2 q = p - c.Fillet;
            float x = Vector2.Dot(q, c.N1);
            float y = c.N1.X * q.Y - c.N1.Y * q.X;
            if (c.Cut > 0f) return CutCornerDistance(new Vector2(x, y), c.Cut);
            bool cone = c.Turn > 0f && y >= 0f && q.X * c.N2.Y - q.Y * c.N2.X >= 0f;
            return cone ? q.Length() - c.Radius : MathF.Max(x, Vector2.Dot(q, c.N2)) - c.Radius;
        }

        // Mirrors the shader's CutCornerSDF.
        private static float CutCornerDistance(Vector2 q, float cut) {
            if (q.Y > q.X) q = new Vector2(q.Y, q.X);
            Vector2 v = q + new Vector2(0f, cut);
            float across = (v.X + v.Y) * 0.70710678f;
            float d = MathF.Max(q.X, across);
            if (d <= 0f || v.Y <= 0f) return d;
            return v.Y - v.X >= 0f ? across : v.Length();
        }

        // Where the band's inner side, depth in from the outline, crosses the corner's bisector.
        private static Vector2 HollowCorner(in OutlineCorner c, float depth) {
            if (c.Cut > 0f) return c.Fillet - c.Bisector * MathF.Max(c.Cut * 0.70710678f + depth, depth / MathF.Max(c.CosHalf, 1e-4f));
            if (c.Radius >= depth) return c.Fillet + c.Bisector * (c.Radius - depth);
            return c.Fillet - c.Bisector * ((depth - c.Radius) / MathF.Max(c.CosHalf, 1e-4f));
        }

        // The outer side of a corner, reach past its fillet: the miter point where the two edges'
        // offsets meet, or a third tangent across the middle once the miter wastes enough area
        // past the arc to pay for the extra triangle.
        private int OuterChain(in OutlineCorner c, float ext, Span<Vector2> dst) {
            float reach = c.Radius + ext;
            // tan of a quarter turn, from the half turn's sine and cosine.
            float tanQuarter = c.TanHalf * c.CosHalf / (1f + c.CosHalf);
            float waste = reach * reach * (c.TanHalf - 2f * tanQuarter);
            if (waste < _pieceMiterWastePixels * _pixelSize * _pixelSize) {
                dst[0] = c.Fillet + c.Bisector * (reach / MathF.Max(c.CosHalf, 1e-4f));
                return 1;
            }
            dst[0] = c.Fillet + (c.N1 + c.Bisector) * (reach / (1f + c.CosHalf));
            dst[1] = c.Fillet + (c.Bisector + c.N2) * (reach / (1f + c.CosHalf));
            return 2;
        }
        private const float _pieceMiterWastePixels = 256f;

        private static bool InsideConvex(ReadOnlySpan<Vector2> poly, Vector2 p) {
            for (int i = 0; i < poly.Length; i++) {
                Vector2 a = poly[i];
                Vector2 e = poly[i + 1 == poly.Length ? 0 : i + 1] - a;
                if (e.X * (p.Y - a.Y) - e.Y * (p.X - a.X) <= 0f) return false;
            }
            return true;
        }

        private static float PolygonArea(ReadOnlySpan<Vector2> poly) {
            float sum = 0f;
            for (int i = 0; i < poly.Length; i++) {
                Vector2 a = poly[i];
                Vector2 b = poly[i + 1 == poly.Length ? 0 : i + 1];
                sum += a.X * b.Y - a.Y * b.X;
            }
            return sum * 0.5f;
        }

        // A piece's polygon, clockwise on screen, as a fan of quads around its first vertex. Its
        // local frame has the corner's fillet center at the origin, the incoming edge's normal on
        // x and the incoming direction of travel on y.
        private void EmitPieceFan(in VertexShape template, in OutlineCorner c, ReadOnlySpan<Vector2> poly, Vector2 origin, float sin, float cos) {
            for (int j = 1; j + 1 < poly.Length; j += 2) {
                PrepareQuad();
                PieceVertex(template, c, ref _vertices[_vertexCount + 0], poly[j], origin, sin, cos);
                PieceVertex(template, c, ref _vertices[_vertexCount + 1], poly[j + 1], origin, sin, cos);
                PieceVertex(template, c, ref _vertices[_vertexCount + 2], poly[Math.Min(j + 2, poly.Length - 1)], origin, sin, cos);
                PieceVertex(template, c, ref _vertices[_vertexCount + 3], poly[0], origin, sin, cos);
                _vertexCount += 4;
                _indexCount += 6;
            }
        }
        private void PieceVertex(in VertexShape template, in OutlineCorner c, ref VertexShape dst, Vector2 p, Vector2 origin, float sin, float cos) {
            Vector2 w = origin + new Vector2(p.X * cos - p.Y * sin, p.X * sin + p.Y * cos);
            Vector2 q = p - c.Fillet;
            template.CopyTo(ref dst, w, new Vector2(Vector2.Dot(q, c.N1), c.N1.X * q.Y - c.N1.Y * q.X));
            dst.TextureCoordinate.Z = BeyondDistance(c, p);
        }

        // A chamfer splits the way its distance does: into quadrants through the center, and each
        // cut corner once more along the diagonal through its box corner, which runs square across
        // the cut. A diagonal meets the quadrant's side at the same point as the neighboring
        // quadrant's diagonal does, and a corner left square keeps that point as a vertex too, so
        // every two pieces share their edge whole.
        //
        // A square corner's pattern turns on a circle that a cut's own two corners can't share
        // until the cut reaches it, so a corner cut less than that stays one corner that knows
        // its cut and keeps the square corner's circle. Past that both corners turn on that same
        // circle for as long as they have room, and at the handover it runs through both of them
        // exactly as it ran through the one, which keeps the pattern still while a cut grows.
        private bool EmitDashedChamfer(Vector2 center, float rotation, Vector2 half, float cTL, float cTR, float cBR, float cBL, Gradient fill, Gradient border, float thickness, float aaOffset, float aaSize, DashStyle dash) {
            // A cut all the way to the middle of a side would leave that side no length to carry a
            // normal or a split, so the dashed outline stops a hair short of it.
            float maxC = MathF.Min(half.X, half.Y) * 0.999f;
            ReadOnlySpan<float> cuts = stackalloc float[] { MathF.Min(cTR, maxC), MathF.Min(cBR, maxC), MathF.Min(cBL, maxC), MathF.Min(cTL, maxC) };
            bool wide = half.X >= half.Y;
            bool square = half.X == half.Y;
            // The square corner's circle, as ResolveOutline picks it, and the cut that reaches it.
            float rd = thickness * 0.5f;
            float room = MathF.Min(half.X, half.Y);
            float rpSquare = dash.Cap == DashCap.Round ? rd : MathF.Min(MathF.Max(PatternRadius(0f, thickness, room * 0.5f), rd), room);
            float split = MathF.Max((2f - MathF.Sqrt(2f)) * rpSquare, maxC * 1e-4f);
            Span<Vector2> outline = stackalloc Vector2[8];
            Span<Vector2> splits = stackalloc Vector2[8];
            Span<float> radii = stackalloc float[8];
            Span<float> cornerCuts = stackalloc float[8];
            Span<float> patternRadii = stackalloc float[8];
            Span<Vector3> beyond = stackalloc Vector3[8];
            Span<Vector2> inner = stackalloc Vector2[16];
            Span<int> innerEnds = stackalloc int[8];
            // The same handover from the other side: two cut corners whose side between them runs
            // shorter than that turn as the square corner their two diagonals make, with the side
            // as its cut. At the handover the two diagonals' circles both touch the side at its
            // middle, so they are already that corner's one circle.
            Span<bool> merged = stackalloc bool[4];
            for (int q = 0; q < 4; q++) {
                int q1 = (q + 1) & 3;
                float side = 2f * (q % 2 == 0 ? half.Y : half.X) - cuts[q] - cuts[q1];
                merged[q] = cuts[q] > split && cuts[q1] > split && side * 0.70710678f < split;
            }
            // The line each corner's cut runs along.
            Span<Vector3> diagonals = stackalloc Vector3[4];
            for (int q = 0; q < 4; q++) {
                diagonals[q] = new Vector3(q < 2 ? 1f : -1f, q is 1 or 2 ? 1f : -1f, half.X + half.Y - cuts[q]) * 0.70710678f;
            }
            int n = 0;
            int m = 0;
            // Quadrants in travel order from the top right. Each one is entered along one side and
            // left along the next, and the diagonal meets the horizontal axis on a box wider than
            // it is tall, the vertical one otherwise.
            for (int q = 0; q < 4; q++) {
                Vector2 tIn = q switch { 0 => new(1f, 0f), 1 => new(0f, 1f), 2 => new(-1f, 0f), _ => new(0f, -1f) };
                Vector2 tOut = new(-tIn.Y, tIn.X);
                Vector2 corner = (tIn - tOut) * half;
                Vector2 sOut = q % 2 == 0 ? new Vector2(corner.X, 0f) : new Vector2(0f, corner.Y);
                Vector2 meet = wide ? new Vector2(MathF.Sign(corner.X) * (half.X - half.Y), 0f) : new Vector2(0f, MathF.Sign(corner.Y) * (half.Y - half.X));
                bool meetOnOut = (q % 2 == 0) == wide;
                float c = cuts[q];
                int qPrev = (q + 3) & 3;
                int qNext = (q + 1) & 3;
                if (c > split) {
                    Vector2 a = corner - tIn * c;
                    Vector2 b = corner + tOut * c;
                    // The diagonal's own corner where it starts, unless the corner before took it
                    // in. Its piece closes on the inner points from its split around to sOut's.
                    if (!merged[qPrev]) {
                        beyond[n] = diagonals[qPrev];
                        outline[n] = a;
                        splits[n] = (a + b) * 0.5f;
                        cornerCuts[n] = 0f;
                        patternRadii[n] = rpSquare;
                        if (square) {
                            inner[m++] = Vector2.Zero;
                        } else if (meetOnOut) {
                            inner[m++] = meet;
                            inner[m++] = Vector2.Zero;
                        } else {
                            inner[m++] = meet;
                        }
                        innerEnds[n] = m;
                        n++;
                    }
                    if (!merged[q]) {
                        beyond[n] = diagonals[qNext];
                        outline[n] = b;
                        splits[n] = sOut;
                        cornerCuts[n] = 0f;
                        patternRadii[n] = rpSquare;
                        if (square) {
                            inner[m++] = Vector2.Zero;
                        } else if (meetOnOut) {
                            inner[m++] = meet;
                        } else {
                            inner[m++] = Vector2.Zero;
                            inner[m++] = meet;
                        }
                    } else {
                        // The square corner past the side, which reaches it at the side's middle
                        // pushed out by half the side, and runs on along the next diagonal to
                        // that diagonal's split. Its piece is the two pieces either side of sOut
                        // made one, so it closes on the next diagonal's inner points and then
                        // this one's.
                        int q1 = qNext;
                        Vector2 tOut1 = -tIn;
                        Vector2 corner1 = (tOut - tOut1) * half;
                        Vector2 a1 = corner1 - tOut * cuts[q1];
                        Vector2 b1 = corner1 + tOut1 * cuts[q1];
                        float side = Vector2.Distance(b, a1);
                        outline[n] = (b + a1) * 0.5f + tIn * (side * 0.5f);
                        splits[n] = (a1 + b1) * 0.5f;
                        beyond[n] = _nothingBeyond;
                        cornerCuts[n] = side * 0.70710678f;
                        patternRadii[n] = rpSquare;
                        Vector2 meet1 = wide ? new Vector2(MathF.Sign(corner1.X) * (half.X - half.Y), 0f) : new Vector2(0f, MathF.Sign(corner1.Y) * (half.Y - half.X));
                        if (square) {
                            inner[m++] = Vector2.Zero;
                        } else if (meetOnOut) {
                            // The next quadrant's diagonal ends on its meet, which is this one's.
                            inner[m++] = meet;
                        } else {
                            inner[m++] = meet1;
                            inner[m++] = Vector2.Zero;
                            inner[m++] = meet;
                        }
                    }
                    innerEnds[n] = m;
                    n++;
                } else {
                    // Of the two corners beside this one, the cut that comes closest to the
                    // middle of the side between them.
                    (float sideIn, float sideOut) = q % 2 == 0 ? (half.X, half.Y) : (half.Y, half.X);
                    beyond[n] = cuts[qPrev] - sideIn > cuts[qNext] - sideOut ? diagonals[qPrev] : diagonals[qNext];
                    outline[n] = corner;
                    splits[n] = sOut;
                    cornerCuts[n] = c;
                    patternRadii[n] = 0f;
                    inner[m++] = !square && meetOnOut ? meet : Vector2.Zero;
                    if (!square) inner[m++] = meetOnOut ? Vector2.Zero : meet;
                    innerEnds[n] = m;
                    n++;
                }
            }
            radii[..n].Clear();
            // The pattern counts from where it leaves the top left corner's circle onto the top side.
            // Once that side is merged away, the same place is the middle of the merged corner's.
            return EmitDashedOutline(center, rotation, outline[..n], radii[..n], splits[..n], inner[..m], innerEnds[..n], fill, border, thickness, aaOffset, aaSize, dash, cornerCuts[..n], patternRadii[..n], beyond[..n], merged[3]);
        }

        // A dashed ellipse keeps the shader's own distance, which is exact, and goes out in pieces
        // only so each one can carry its stretch of the pattern: a cubic from the folded angle of
        // the nearest point to the outline's length so far, in periods. A piece runs between the
        // normals at its two ends and closes on the major axis, where those normals land, so the
        // pieces partition the plane; their outer side is the offset tangent across the middle of
        // the piece. An ellipse taller than wide is laid out a quarter turn round, which puts the
        // major axis first here the same way the shader's fold does.
        private bool EmitDashedEllipse(Vector2 center, float rotation, float radius1, float radius2, Gradient fill, Gradient border, float thickness, float aaOffset, float aaSize, DashStyle dash) {
            bool tall = radius2 > radius1;
            double a = tall ? radius2 : radius1;
            double b = tall ? radius1 : radius2;
            if (b <= 0.0) return false;
            double rd = thickness * 0.5;

            // The folded angles a quadrant splits at, as few as keep each cubic within a twentieth
            // of a pixel of the true length, and that length at each of them.
            Span<double> cuts = stackalloc double[_ellipseMaxPieces + 1];
            Span<double> lengths = stackalloc double[_ellipseMaxPieces + 1];
            int k = EllipseCuts(a, b, 0.05 * _pixelSize, cuts);
            lengths[0] = 0.0;
            for (int i = 0; i < k; i++) lengths[i + 1] = lengths[i] + EllipseLength(a, b, cuts[i], cuts[i + 1]);
            // The pattern runs along the band's centerline, which is shorter than the outline by
            // half the band for every radian the outline turns.
            double quarter = lengths[k] - rd * Math.PI * 0.5;
            ResolvedDash pattern = dash.Resolve(4f * (float)quarter, closed: true, fit: 4f * (float)lengths[k]);
            if (pattern.TypeDigit == 0) return false;

            // The first quadrant's boundaries: where each normal meets the major axis, and where
            // the offset tangents of the pieces either side meet outside.
            Span<Vector2> axis = stackalloc Vector2[_ellipseMaxPieces + 1];
            Span<Vector2> outer = stackalloc Vector2[_ellipseMaxPieces + 1];
            Span<Vector2> hole = stackalloc Vector2[_ellipseMaxPieces + 1];
            double focal = (a * a - b * b) / a;
            double prevNx = 0.0, prevNy = 0.0, prevC = 0.0;
            for (int i = 0; i <= k; i++) {
                axis[i] = new Vector2(i == k ? 0f : (float)(focal * Math.Cos(cuts[i])), 0f);
                if (i == k) {
                    outer[i] = new Vector2(0f, (float)(prevC / prevNy));
                    break;
                }
                double tm = 0.5 * (cuts[i] + cuts[i + 1]);
                (double nx, double ny) = EllipseNormal(a, b, tm);
                double c = nx * a * Math.Cos(tm) + ny * b * Math.Sin(tm) + aaOffset;
                if (i == 0) {
                    outer[i] = new Vector2((float)(c / nx), 0f);
                } else {
                    double det = prevNx * ny - prevNy * nx;
                    outer[i] = new Vector2((float)((prevC * ny - c * prevNy) / det), (float)((prevNx * c - nx * prevC) / det));
                }
                prevNx = nx;
                prevNy = ny;
                prevC = c;
            }

            // Past the band and its fade a transparent fill leaves nothing to draw. Each boundary
            // then starts where it crosses the band's inner side, and the chords between those
            // stay inside it while that side is still convex, which is while it stays inside the
            // tightest curvature, at the ends of the major axis.
            double depth = thickness + aaOffset + 2f * _pixelSize;
            float minHole = 2f * _hollowMinHolePixels * _pixelSize;
            bool hollow = Hollows(fill, thickness, out bool interior) && depth < 0.9 * b * b / a && Math.PI * (a - depth) * (b - depth) > minHole * minHole;
            for (int i = 0; hollow && i <= k; i++) {
                (double nx, double ny) = EllipseNormal(a, b, cuts[i]);
                double qx = a * Math.Cos(cuts[i]) - axis[i].X;
                double qy = b * Math.Sin(cuts[i]);
                double mx = outer[i].X - axis[i].X;
                double my = outer[i].Y;
                double lambda = (qx * nx + qy * ny - depth) / (mx * nx + my * ny);
                hole[i] = new Vector2((float)(axis[i].X + lambda * mx), (float)(lambda * my));
            }
            ReadOnlySpan<Vector2> inner = hollow ? hole : axis;

            PrepareQuad(fill, border);
            (float sin, float cos) = SinCos(tall ? rotation + MathF.PI * 0.5f : rotation);
            VertexShape template = new(Vector2.Zero, Vector2.Zero, VertexShape.Shape.Ellipse, fill, border, thickness, radius1, radius2, aaSize: Aa(aaSize), rounded: pattern.Frac, colorSpace: ColorSpace, ramps: _ramps, dash: pattern.TypeDigit);
            // Clockwise on screen, the quadrants run from the end of the major axis through the
            // end of the minor one and back, mirrored in turn, every other one walking the folded
            // angle backwards. The pattern starts on the ellipse's own +x axis either way, which
            // on a tall one is where the last quadrant starts, so nothing moves as one overtakes
            // the other.
            double period = pattern.Period;
            for (int q = 0; q < 4; q++) {
                Vector2 sg = new(q == 1 || q == 2 ? -1f : 1f, q >= 2 ? -1f : 1f);
                bool back = q % 2 == 1;
                double offset = tall ? (q == 0 || q == 3 ? 1.0 : 3.0) * quarter : (q == 0 ? 0.0 : q == 3 ? 4.0 : 2.0) * quarter;
                for (int j = 0; j < k; j++) {
                    int i = back ? k - 1 - j : j;
                    template.Meta2 = EllipseCubic(cuts[i], cuts[i + 1], lengths[i], lengths[i + 1], EllipseSpeed(a, b, cuts[i]), EllipseSpeed(a, b, cuts[i + 1]), back ? -1.0 : 1.0, offset + pattern.Start, period);
                    int from = back ? i + 1 : i;
                    int to = back ? i : i + 1;
                    PrepareQuad();
                    EllipseVertex(template, ref _vertices[_vertexCount + 0], outer[from] * sg, tall, center, sin, cos);
                    EllipseVertex(template, ref _vertices[_vertexCount + 1], outer[to] * sg, tall, center, sin, cos);
                    EllipseVertex(template, ref _vertices[_vertexCount + 2], inner[to] * sg, tall, center, sin, cos);
                    EllipseVertex(template, ref _vertices[_vertexCount + 3], inner[from] * sg, tall, center, sin, cos);
                    _vertexCount += 4;
                    _indexCount += 6;
                }
            }
            if (hollow && interior) {
                // The hole's ring, once round: each quadrant shares its last point with the next.
                Span<Vector2> ring = stackalloc Vector2[4 * k];
                int m = 0;
                for (int q = 0; q < 4; q++) {
                    Vector2 sg = new(q == 1 || q == 2 ? -1f : 1f, q >= 2 ? -1f : 1f);
                    for (int j = 0; j < k; j++) ring[m++] = hole[q % 2 == 1 ? k - j : j] * sg;
                }
                EmitInterior(center, tall ? rotation + MathF.PI * 0.5f : rotation, ring, fill, aaSize);
            }
            return true;
        }
        private const int _ellipseMaxPieces = 8;

        // A point laid out with the major axis first, back in the ellipse's own frame, where the
        // shader reads it, and out in the world.
        private void EllipseVertex(in VertexShape template, ref VertexShape dst, Vector2 p, bool tall, Vector2 center, float sin, float cos) {
            Vector2 w = center + new Vector2(p.X * cos - p.Y * sin, p.X * sin + p.Y * cos);
            template.CopyTo(ref dst, w, tall ? new Vector2(-p.Y, p.X) : p);
        }

        // Splits the quadrant until every piece's cubic is within tol of the true length at its
        // middle, where a cubic that matches both ends and both slopes misses the most, bisecting
        // the worst piece first. Returns the number of pieces.
        private static int EllipseCuts(double a, double b, double tol, Span<double> cuts) {
            int n = 1;
            cuts[0] = 0.0;
            cuts[1] = Math.PI * 0.5;
            while (n < _ellipseMaxPieces) {
                int worst = -1;
                double miss = tol;
                for (int i = 0; i < n; i++) {
                    double t0 = cuts[i];
                    double t1 = cuts[i + 1];
                    double h = t1 - t0;
                    double guess = 0.5 * EllipseLength(a, b, t0, t1) + 0.125 * h * (EllipseSpeed(a, b, t0) - EllipseSpeed(a, b, t1));
                    double e = Math.Abs(guess - EllipseLength(a, b, t0, 0.5 * (t0 + t1)));
                    if (e > miss) {
                        miss = e;
                        worst = i;
                    }
                }
                if (worst < 0) break;
                for (int j = n; j > worst; j--) cuts[j + 1] = cuts[j];
                cuts[worst + 1] = 0.5 * (cuts[worst] + cuts[worst + 2]);
                n++;
            }
            return n;
        }

        // The cubic in the folded angle that matches the outline's length and its rate at both ends
        // of a piece, turned around for a quadrant walked backwards, moved on to where that
        // quadrant starts, and counted in periods.
        private static Vector4 EllipseCubic(double t0, double t1, double s0, double s1, double v0, double v1, double sign, double offset, double period) {
            double h = t1 - t0;
            double ds = s1 - s0;
            double e0 = s0;
            double e1 = h * v0;
            double e2 = 3.0 * ds - h * (2.0 * v0 + v1);
            double e3 = -2.0 * ds + h * (v0 + v1);
            double al = 1.0 / h;
            double be = -t0 / h;
            double c0 = e0 + be * (e1 + be * (e2 + be * e3));
            double c1 = al * (e1 + be * (2.0 * e2 + 3.0 * be * e3));
            double c2 = al * al * (e2 + 3.0 * be * e3);
            double c3 = al * al * al * e3;
            double scale = sign / period;
            return new Vector4((float)(c0 * scale + offset / period), (float)(c1 * scale), (float)(c2 * scale), (float)(c3 * scale));
        }

        private static double EllipseSpeed(double a, double b, double t) {
            double s = Math.Sin(t);
            double c = Math.Cos(t);
            return Math.Sqrt(a * a * s * s + b * b * c * c);
        }

        private static (double, double) EllipseNormal(double a, double b, double t) {
            double nx = b * Math.Cos(t);
            double ny = a * Math.Sin(t);
            double l = Math.Sqrt(nx * nx + ny * ny);
            return (nx / l, ny / l);
        }

        // Arc length between two angles, by eight point Gauss-Legendre, which the speed is smooth
        // enough for over a piece.
        private static double EllipseLength(double a, double b, double t0, double t1) {
            double m = 0.5 * (t0 + t1);
            double r = 0.5 * (t1 - t0);
            double sum = 0.0;
            for (int i = 0; i < 4; i++) {
                double x = _gaussNodes[i] * r;
                sum += _gaussWeights[i] * (EllipseSpeed(a, b, m - x) + EllipseSpeed(a, b, m + x));
            }
            return sum * r;
        }
        private static readonly double[] _gaussNodes = { 0.1834346424956498, 0.5255324099163290, 0.7966664774136267, 0.9602898564975363 };
        private static readonly double[] _gaussWeights = { 0.3626837833783620, 0.3137066458778873, 0.2223810344533745, 0.1012285362903763 };

        // A regular polygon's corners and edge midpoints, with its first edge's normal at start.
        private static void RegularOutline(float apothem, float start, Span<Vector2> vertices, Span<Vector2> splits) {
            int n = vertices.Length;
            float step = MathF.Tau / n;
            float reach = apothem / MathF.Cos(step * 0.5f);
            for (int k = 0; k < n; k++) {
                (float sinV, float cosV) = SinCos(start + (k - 0.5f) * step);
                vertices[k] = new Vector2(cosV, sinV) * reach;
                (float sinS, float cosS) = SinCos(start + k * step);
                splits[k] = new Vector2(cosS, sinS) * apothem;
            }
        }

        private static void HexagonCorners(float apothem, Span<Vector2> corners) {
            float circumradius = 2f * apothem / MathF.Sqrt(3f);
            float half = apothem / MathF.Sqrt(3f);
            corners[0] = new Vector2(circumradius, 0f);
            corners[1] = new Vector2(half, apothem);
            corners[2] = new Vector2(-half, apothem);
            corners[3] = new Vector2(-circumradius, 0f);
            corners[4] = new Vector2(-half, -apothem);
            corners[5] = new Vector2(half, -apothem);
        }

        private static bool EnsureSizeOrDouble<T>(ref T[] array, int neededCapacity) {
            if (array.Length < neededCapacity) {
                // Doubling is what the growth is meant to be, but a caller asking for more than
                // that at once has to be served too, or the resize silently comes back short.
                int size = Math.Max(array.Length, 1) * 2;
                while (size < neededCapacity) size *= 2;
                Array.Resize(ref array, size);
                return true;
            }
            return false;
        }

        // Working room for a path too long to stack allocate. Kept and regrown rather than
        // allocated per call, so a long stroke redrawn every frame produces no garbage.
        private static Span<T> Scratch<T>(ref T[] array, int needed) {
            EnsureSizeOrDouble(ref array, needed);
            return array.AsSpan(0, needed);
        }
        // Long enough that a path drawn by hand almost always stays on the stack.
        private const int _pathStackPoints = 256;

        private void GenerateIndexArray() {
            for (uint i = _fromIndex, j = _fromVertex; i < _indices.Length; i += 6, j += 4) {
                _indices[i + 0] = j + 0;
                _indices[i + 1] = j + 1;
                _indices[i + 2] = j + 3;
                _indices[i + 3] = j + 1;
                _indices[i + 4] = j + 2;
                _indices[i + 5] = j + 3;
            }
            _fromIndex = (uint)_indices.Length;
            _fromVertex = (uint)_vertices.Length;
        }

        private DrawRun[] _runs = new DrawRun[16];
        private int _runCount = 0;
        private readonly List<Vector4> _clipSets = new();

        // This batch's own glyph table and the two textures that mirror its arenas, built the
        // first time a glyph is drawn. Per batch for the same reason the ramp table is: two
        // batches never contend for room, and a seat stays valid until the quad holding it
        // draws. Glyphs seated since the last flush are pinned, so an eviction can't pull one
        // out from under an undrawn quad; DrawGlyph flushes early when every one of them is.
        private readonly GlyphTable _glyphs = new();
        private GlyphAtlas? _glyphAtlas;

        private const int _initialVertices = 2048 * 4;
        private const int _initialIndices = 2048 * 6;

        // Whether any batch has run a warmup.
        private static bool _warmed = false;
        // A warmup draw shorter than this didn't compile anything worth a present.
        private const double _warmDrawMilliseconds = 30.0;

        private readonly GraphicsDevice _graphicsDevice;
        private VertexShape[] _vertices;
        private uint[] _indices;
        private int _vertexCount = 0;
        private int _indexCount = 0;

        private DynamicVertexBuffer _vertexBuffer;
        private IndexBuffer _indexBuffer;

        private BlendState _blendState = null!;
        private SamplerState _samplerState = null!;
        private DepthStencilState _depthStencilState = null!;
        private RasterizerState _rasterizerState = null!;

        private Matrix _view;
        private Matrix _projection;
        // An effect and the parameters the batch sets on it.
        private sealed class ShaderEffect {
            public readonly Effect Effect;
            public readonly EffectParameter ViewProjection;
            public readonly EffectParameter? HalfViewport;
            public readonly EffectParameter? PixelFootprint;
            public readonly EffectParameter? DitherScale;
            public readonly EffectParameter? DitherMode;
            public readonly EffectParameter? RampTexel;
            public readonly EffectParameter? BandTexSize;
            public readonly EffectParameter? BandTexel;
            public readonly EffectParameter? CurveTexel;
            public readonly EffectParameter? ClipFrame;
            public readonly EffectParameter? ClipSize;
            public readonly EffectParameter? ClipCount;
            public readonly EffectParameter? Texture;
            public readonly EffectParameter? Band;
            public readonly EffectParameter? Curve;
            public readonly EffectParameter? BlueNoise;
            public readonly EffectParameter? Ramp;
            // The batch's _parameterVersion when it last set the parameters above.
            public int Version = -1;

            public ShaderEffect(Effect effect) {
                Effect = effect;
                ViewProjection = effect.Parameters["view_projection"];
                // Null-safe so custom effects compiled before these parameters existed keep working.
                HalfViewport = effect.Parameters["half_viewport"];
                PixelFootprint = effect.Parameters["pixel_footprint"];
                DitherScale = effect.Parameters["dither_scale"];
                DitherMode = effect.Parameters["dither_mode"];
                RampTexel = effect.Parameters["ramp_texel"];
                BandTexSize = effect.Parameters["band_tex_size"];
                BandTexel = effect.Parameters["band_texel"];
                CurveTexel = effect.Parameters["curve_texel"];
                ClipFrame = effect.Parameters["clip_frame"];
                ClipSize = effect.Parameters["clip_size"];
                ClipCount = effect.Parameters["clip_count"];
                Texture = effect.Parameters["TextureTex"];
                Band = effect.Parameters["BandTex"];
                Curve = effect.Parameters["CurveTex"];
                BlueNoise = effect.Parameters["BlueNoiseTex"];
                Ramp = effect.Parameters["RampTex"];
            }
        }
        // A replacement shader, or null for the built-in one, where each technique is an effect
        // of its own that loads from the archive.
        private readonly ShaderEffect? _effect;
        private readonly ShaderArchive? _archive;
        // Every mix of ShapeFeatures, which is how the tables below are indexed.
        private const int FeatureSets = 256;
        // The features a technique's name carries inverted; see TechniqueFeatures.
        private const int InvertedFeatures = (int)(ShapeFeatures.EllipsesAndPaths | ShapeFeatures.Clips | ShapeFeatures.Ramps | ShapeFeatures.DenseText);
        // Whether the batch loaded its effects, and so disposes them, rather than taking one.
        private readonly bool _ownsEffect;
        // The built-in shader's techniques by the features they carry, and the effects that
        // hold them. Null for a technique that hasn't loaded yet, or that a replacement shader
        // doesn't have. A replacement with none of them draws with its current technique.
        private readonly EffectTechnique?[] _techniques = new EffectTechnique?[FeatureSets];
        private readonly ShaderEffect?[] _effects = new ShaderEffect?[FeatureSets];
        // The techniques there are to draw with, and the ones already paid to compile. Every batch
        // on the built-in shader shares the second, since the driver compiles each version once.
        private readonly bool[] _available = new bool[FeatureSets];
        private readonly bool[] _compiled;
        private static readonly bool[] _builtInCompiled = new bool[FeatureSets];
        private readonly bool _anyAvailable;
        // Goes up whenever a parameter changes, so each effect gets them again before it draws.
        private int _parameterVersion;
        // Set only while a warmup draws, to the features it was asked to compile.
        private int _warmupFeatures;
        // A run's stretches of quads while it splits by technique. Technique is -1 for a gap.
        private struct Stretch {
            public int Start;
            public int Features;
            public int Technique;
        }
        private Stretch[] _stretches = new Stretch[16];
        // How many pixels a stretch needs before a smaller technique pays for the draw calls
        // around it, about two full HD screens.
        private const float _splitArea = 4194304f;
        private readonly Texture2D _blueNoise;
        private readonly Texture2D _placeholder;
        // This batch's own ramp table and the atlas that mirrors it lazily by row generation,
        // so recycled rows reupload exactly like new ones. Rows referenced since the last
        // flush stay pinned, so they can't be recycled out from under the quads that packed
        // them; PrepareQuad's pre-pin flushes early when all 256 are.
        private Texture2D? _rampAtlas;
        private readonly RampTable _ramps = new();
        private readonly int[] _rampGenUploaded = new int[256];
        private readonly List<int> _rampDirty = new();
        private byte[] _rampBuffer = Array.Empty<byte>();

        private float _pixelSize = 1f;
        private Matrix _worldToClip = Matrix.Identity;
        private Vector2 _halfViewport = Vector2.One;
        private bool _isPerspective = false;
        // The same two for the target that's drawing, which a layer's covers only part of.
        private Matrix _targetTransform = Matrix.Identity;
        private Vector2 _targetHalfViewport = Vector2.One;

        private bool _beginCalled = false;
        private bool _disposed = false;

        private bool _indicesChanged = false;
        private uint _fromIndex = 0;
        private uint _fromVertex = 0;


        private readonly List<Clip> _clips = new();
        private bool _clipsChanged = true;
        private readonly Vector4[] _clipFrames = new Vector4[4];
        private readonly Vector4[] _clipSizes = new Vector4[4];
        private int _clipCount;

        // Working room for paths longer than _pathStackPoints, grown on demand and kept. Nothing
        // here outlives the call that fills it; they are fields only so the memory is reused.
        private Vector2[] _scratchPoints = [];
        // An SVG stroke's polyline mapped into the world, kept apart from the one above because
        // the path renderer copies out of this one and into that one.
        private Vector2[] _outlinePoints = [];
        private float[] _scratchRadii = [];
        private PathJoin[] _scratchJoins = [];
        private PathJoint[] _scratchJoints = [];

        // Streaming path state for BeginPath/PathTo/EndPath. The point buffer is reused across paths.
        private PathPoint[] _pathPoints = new PathPoint[64];
        private float[] _pathRadii = new float[64];
        private int _pathPointCount;
        private bool _pathTapered;
        private bool _pathOpen;
        private float _pathRadius;
        private Gradient _pathFill;
        private Gradient _pathBorder;
        private float _pathThickness;
        private PathJoin _pathJoin;
        private PathCap _pathCap;
        private PathCap? _pathCapEnd;
        private float _pathMiterLimit;
        private float _pathAaSize;
        private DashStyle _pathDash;
    }

    /// <summary>
    /// Path overloads whose points carry join styles. A point's style applies to the joint at that
    /// point and to every following joint until another point sets a different one; the join parameter
    /// seeds the style before the first styled point. Points convert implicitly from Vector2 and from
    /// (position, join) tuples. Each one comes in a varying width flavor too, taking a radius per
    /// point in place of the single one. These are extension methods so plain Vector2 point lists keep
    /// binding the ShapeBatch overloads without ambiguity on every C# language version.
    /// </summary>
    public static class ShapeBatchPathExtensions {
        /// <summary>
        /// Draws a styled path with both a fill and a border. Points that carry a join style switch
        /// it from that joint on. See the
        /// <see cref="ShapeBatch.DrawPath(ReadOnlySpan{Vector2}, float, Gradient, Gradient, float, PathJoin, PathCap, PathCap?, float, float, bool, DashStyle)"/>
        /// overload.
        /// </summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="fill">Color or gradient inside the border, spanning the whole stroke.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public static void DrawPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, float radius, Gradient fill, Gradient border, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, radius, fill, border, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }
        /// <summary>Fills a styled path, with no border. See the DrawPath overload.</summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient to fill with, spanning the whole stroke.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public static void FillPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, float radius, Gradient g, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, radius, g, g, 0f, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }
        /// <summary>Outlines a styled path, with nothing inside it. See the DrawPath overload.</summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radius">Half the stroke's thickness, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, each one outlined on its own.</param>
        public static void BorderPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, float radius, Gradient g, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, radius, Color.Transparent, g, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash);
        }

        /// <summary>
        /// Draws a styled path whose width varies, with a radius per point: the stroke runs between
        /// the two end circles of every segment, so it swells and tapers smoothly instead of stepping.
        /// Feed one radius per point; the shorter of the two lists decides how far the path goes.
        /// See the <see cref="ShapeBatch.DrawPath(ReadOnlySpan{Vector2}, ReadOnlySpan{float}, Gradient, Gradient, float, PathJoin, PathCap, PathCap?, float, float, bool, DashStyle)"/> overload.
        /// </summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="fill">Color or gradient inside the border, spanning the whole stroke.</param>
        /// <param name="border">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public static void DrawPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, ReadOnlySpan<float> radii, Gradient fill, Gradient border, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, 0f, fill, border, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash, radii);
        }
        /// <summary>Fills a styled path whose width varies, with a radius per point. See the DrawPath overload.</summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="g">Color or gradient to fill with, spanning the whole stroke.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine.</param>
        public static void FillPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, ReadOnlySpan<float> radii, Gradient g, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, 0f, g, g, 0f, join, cap, capEnd, miterLimit, aaSize, closed, dash, radii);
        }
        /// <summary>Outlines a styled path whose width varies, with a radius per point. See the DrawPath overload.</summary>
        /// <param name="sb">The batch to draw with.</param>
        /// <param name="points">The points the path runs through, each one optionally carrying a join style.</param>
        /// <param name="radii">Half the stroke's thickness at each point, in world units.</param>
        /// <param name="g">Color or gradient of the border.</param>
        /// <param name="thickness">Size of the border in world units. It grows inward from the edge.</param>
        /// <param name="join">Join style before the first point that sets one.</param>
        /// <param name="cap">How the path starts, and how it ends unless <paramref name="capEnd"/> says otherwise.</param>
        /// <param name="capEnd">How the path ends, or null to end the way it started.</param>
        /// <param name="miterLimit">How far a miter reaches past its joint before it's cut flat, in stroke radii, like SVG's miterlimit. It goes in steps of 0.25, up to 16.75.</param>
        /// <param name="aaSize">Size of the anti-aliasing edge in pixels.</param>
        /// <param name="closed">Joins the last point back to the first, which leaves the cap styles unused.</param>
        /// <param name="dash">Cuts the stroke into dashes along the spine, each one outlined on its own.</param>
        public static void BorderPath(this ShapeBatch sb, ReadOnlySpan<PathPoint> points, ReadOnlySpan<float> radii, Gradient g, float thickness = 1f, PathJoin join = PathJoin.Round, PathCap cap = PathCap.Round, PathCap? capEnd = null, float miterLimit = 4f, float aaSize = 1.5f, bool closed = false, DashStyle dash = default) {
            sb.DrawPathPoints(points, 0f, Color.Transparent, g, thickness, join, cap, capEnd, miterLimit, aaSize, closed, dash, radii);
        }
    }
}
