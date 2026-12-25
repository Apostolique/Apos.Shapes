using System.Text;
using Apos.Shapes;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoGame.Extended;

// Draws SVGs that used to draw nothing or streak, one pixel per document unit, and layers, and
// checks pixels.
using (var game = new SmokeGame()) {
    game.Run();
    Environment.ExitCode = game.Failures == 0 ? 0 : 1;
}

internal sealed class SmokeGame : Game {
    private const int Height = 100;

    public int Failures { get; private set; }

    public SmokeGame() {
        // Apos.Shapes needs a shader model the Reach profile doesn't have.
        new GraphicsDeviceManager(this) {
            GraphicsProfile = GraphicsProfile.HiDef,
            PreferredBackBufferWidth = 320,
            PreferredBackBufferHeight = 240,
        };
    }

    protected override void Draw(GameTime gameTime) {
#if !FNA
        Console.WriteLine($"backend: {GraphicsDevice.Adapter.Backend}");
#endif

        // A single shape a few times wider than it is tall. Its curves reach past what the
        // curve texture holds unless the shape is rescaled, and an element that wide used to be
        // dropped outright.
        foreach (int width in new[] { 300, 600, 1200 }) {
            WideShapeFillsItsWholeBox(width);
        }

        DenseShapeKeepsEveryHole();
        foreach (int h in new[] { 12, 20, 40 }) DenseShapeAtIconSize(h);

        SquashedDrawingStaysInsideItsBox(horizontal: true);
        SquashedDrawingStaysInsideItsBox(horizontal: false);

        AdditiveAddsTheColor();
        LayerFadesAsOne();
        LayerBlurSpreads();
        MaskCutsWhatFollows();
        LayersKeepTheTarget(RenderTargetUsage.PreserveContents);
        LayersKeepTheTarget(RenderTargetUsage.DiscardContents);
        UsedFeaturesNamesWhatDrew();
        PathChangedBetweenDrawsKeepsBoth();
#if FNA
        EveryVersionLoads();
        FnaNamesWhatItLacks();
        FnaWarmsUpWhatItCan();
#else
        MixedBatchDrawsWithoutOneTechnique();
        WarmupCompilesWhatAMixedBatchNeeds();
        MissingFeatureIsNamed();
#endif

        Console.WriteLine(Failures == 0 ? "PASS" : $"FAIL: {Failures} check(s) failed");
        Exit();
    }

    private void WideShapeFillsItsWholeBox(int width) {
        Color[] px = Render(
            $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {Height}"><path d="M0,0H{width}V{Height}H0Z" fill="#f00"/></svg>""",
            width);
        string name = $"{width / Height}:1 shape";

        // Every pixel of the shape, ends included. A rescaled shape that was clamped instead
        // comes out black at both ends.
        Check(AllRed(px, width, 0, 0, width, Height, margin: 2), $"{name} is solid from end to end");
        Check(IsRed(Get(px, width, width / 2, Height / 2)), $"{name} center is red");
    }

    // One bar with 39 holes cut out of it: about 80 curves cross every row, far more than a band
    // holds, so a whole-shape bake loses the holes it can't list and streaks. It is cut into
    // tiles instead, and the seams between tiles must not show.
    private void DenseShapeKeepsEveryHole() {
        const int Width = 600;
        const int Holes = 39;
        const int Pitch = 15;
        const int HoleWidth = 6;
        var path = new StringBuilder("M0,0H600V100H0Z");
        for (int i = 0; i < Holes; i++) {
            int x = 12 + i * Pitch;
            path.Append($"M{x},20V80H{x + HoleWidth}V20Z");
        }
        Color[] px = Render(
            $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {Width} {Height}"><path d="{path}" fill="#f00"/></svg>""",
            Width);

        int emptyHoles = 0;
        int solidGaps = 0;
        for (int i = 0; i < Holes; i++) {
            int holeCenter = 12 + i * Pitch + HoleWidth / 2;
            if (Get(px, Width, holeCenter, 50) == Color.Black) emptyHoles++;
            // The solid gap after a hole, top to bottom: a seam between tiles would cut it.
            int gapCenter = holeCenter + Pitch / 2;
            if (i < Holes - 1 && AllRed(px, Width, gapCenter, 3, gapCenter + 1, Height - 3, margin: 0)) solidGaps++;
        }
        Check(emptyHoles == Holes, $"dense shape: every hole is empty ({emptyHoles}/{Holes})");
        Check(solidGaps == Holes - 1, $"dense shape: every gap between holes is solid top to bottom ({solidGaps}/{Holes - 1})");

        // The bars above and below the holes, along their whole length: a seam would cut them.
        Check(AllRed(px, Width, 3, 3, Width - 3, 18, margin: 0), "dense shape: top bar is solid along its length");
        Check(AllRed(px, Width, 3, 82, Width - 3, Height - 3, margin: 0), "dense shape: bottom bar is solid along its length");
    }

    // A drawing squashed hard along one axis by the view, the way Gum stretches an SVG to a width
    // that disagrees with its aspect ratio. The pixel size is not the same in both directions, and
    // a margin or fade sized from the coarse one runs far past the box on the fine one.
    private void SquashedDrawingStaysInsideItsBox(bool horizontal) {
        const int Size = 100;
        const float Squash = 0.04f;
        const int Origin = 50;
        const int Target = 300;
        string name = horizontal ? "squashed horizontally" : "squashed vertically";
        const string Markup = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100"><path d="M0,0H100V100H0Z" fill="#f00"/></svg>""";
        if (!ShapeSvg.TryLoad(Markup, out ShapeSvg? svg)) throw new InvalidOperationException("The SVG didn't load.");

        using var target = new RenderTarget2D(GraphicsDevice, Target, Target, false, SurfaceFormat.Color, DepthFormat.None);
        var batch = new ShapeBatch(GraphicsDevice);
        GraphicsDevice.SetRenderTarget(target);
        GraphicsDevice.Clear(Color.Black);
        var scale = horizontal ? new Vector3(Squash, 1f, 1f) : new Vector3(1f, Squash, 1f);
        Matrix view = Matrix.CreateTranslation(-Origin, -Origin, 0f) * Matrix.CreateScale(scale) * Matrix.CreateTranslation(Origin, Origin, 0f);
        batch.Begin(view);
        batch.DrawSvg(svg, new Vector2(Origin), Size, aaSize: 1);
        batch.End();
        GraphicsDevice.SetRenderTarget(null);
        var px = new Color[Target * Target];
        target.GetData(px);

        // The drawing lands in a Size by Squash * Size box. Nothing may be lit a pixel past it.
        int boxW = horizontal ? (int)MathF.Ceiling(Size * Squash) : Size;
        int boxH = horizontal ? Size : (int)MathF.Ceiling(Size * Squash);
        int stray = 0;
        int worst = 0;
        for (int y = 0; y < Target; y++) {
            for (int x = 0; x < Target; x++) {
                bool inside = x >= Origin - 1 && x <= Origin + boxW + 1 && y >= Origin - 1 && y <= Origin + boxH + 1;
                int r = Get(px, Target, x, y).R;
                if (!inside && r > 3) {
                    stray++;
                    worst = Math.Max(worst, r);
                }
            }
        }
        Check(stray == 0, $"{name}: nothing is drawn outside its box ({stray} stray pixels, brightest {worst})");
        Check(IsRed(Get(px, Target, Origin + boxW / 2, Origin + boxH / 2)), $"{name}: center is red");
    }

    // The same element at icon sizes, where the seam margin (a fraction of an em) shrinks to a
    // fraction of a pixel. The bars above and below the holes cross every seam, and they are
    // several pixels deep at these sizes, so a seam that dims or cuts them shows up in the rows
    // that lie wholly inside them.
    private void DenseShapeAtIconSize(int h) {
        const int Holes = 39;
        var path = new StringBuilder("M0,0H600V100H0Z");
        for (int i = 0; i < Holes; i++) {
            int x = 12 + i * 15;
            path.Append($"M{x},20V80H{x + 6}V20Z");
        }
        int w = (int)MathF.Ceiling(600 * h / 100f);
        Color[] px = Render(
            $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 600 100"><path d="{path}" fill="#f00"/></svg>""",
            w, h);

        // Rows 1 up to the hole top, and from the hole bottom up to the last, lie wholly inside the
        // bars at every size drawn here. Two columns at each end are left out for the shape's own edge.
        int top = (int)MathF.Floor(h * 0.2f);
        int bottom = (int)MathF.Ceiling(h * 0.8f);
        Check(AllRed(px, w, 2, 1, w - 2, top, margin: 0),
              $"dense shape at {h} px: top bar is solid along its length");
        Check(AllRed(px, w, 2, bottom, w - 2, h - 1, margin: 0),
              $"dense shape at {h} px: bottom bar is solid along its length");
    }

    // Half of a red added to black is half red, whether it's added by the batch or by a layer.
    private void AdditiveAddsTheColor() {
        var half = new Color(255, 0, 0, 128);
        Color batch = Get(Draw(RenderTargetUsage.PreserveContents, b => b.FillCircle(new Vector2(50, 50), 30, half), blend: BlendState.Additive), Height, 50, 50);
        Color layer = Get(Draw(RenderTargetUsage.PreserveContents, b => {
            b.PushLayer(blend: BlendState.Additive);
            b.FillCircle(new Vector2(50, 50), 30, half);
            b.PopLayer();
        }), Height, 50, 50);
        Check(Math.Abs(batch.R - 128) <= 2 && Math.Abs(layer.R - 128) <= 2, $"additive adds the color once ({batch} from the batch, {layer} from a layer)");
    }

    // Two circles that overlap in a half opaque layer. The overlap must not come out darker.
    private void LayerFadesAsOne() {
        Color[] px = Draw(RenderTargetUsage.PreserveContents, batch => {
            batch.PushLayer(0.5f);
            batch.FillCircle(new Vector2(40, 50), 30, Color.Red);
            batch.FillCircle(new Vector2(60, 50), 30, Color.Red);
            batch.PopLayer();
        });
        Color alone = Get(px, Height, 20, 50);
        Color overlap = Get(px, Height, 50, 50);
        Check(Math.Abs(alone.R - 128) <= 2 && alone == overlap, $"layer fades as one ({alone} alone, {overlap} where two overlap)");
    }

    // One path drawn, rebuilt and drawn again before anything reaches the GPU. Twice over, so the
    // second time writes over arrays an earlier bake left behind.
    private void PathChangedBetweenDrawsKeepsBoth() {
        var path = new ShapePath();
        void Box(float width, float height) {
            path.Clear();
            path.MoveTo(Vector2.Zero);
            path.LineTo(new Vector2(width, 0));
            path.LineTo(new Vector2(width, height));
            path.LineTo(new Vector2(0, height));
            path.Close();
        }
        for (int i = 0; i < 2; i++) {
            Color[] px = Draw(RenderTargetUsage.PreserveContents, batch => {
                Box(80, 20);
                batch.FillPath(path, new Vector2(10, 5), Color.Red);
                Box(20, 60);
                batch.FillPath(path, new Vector2(10, 35), Color.Red);
            });
            Check(AllRed(px, Height, 10, 5, 90, 25, margin: 2) && IsBlack(Get(px, Height, 50, 30))
                && AllRed(px, Height, 10, 35, 30, 95, margin: 2) && IsBlack(Get(px, Height, 60, 60)),
                "a path changed between two draws draws both");
        }
    }

    // The edge of a blurred square sits at half, and it's as soft on every side.
    private void LayerBlurSpreads() {
        foreach (float blur in new[] { 3f, 6f, 9f }) {
            Color[] px = Draw(RenderTargetUsage.PreserveContents, batch => {
                // Without this the square's own fade makes it a little larger than asked.
                batch.AAStyle = AAStyle.Centered;
                batch.PushLayer(blur: blur);
                batch.FillRectangle(new Vector2(25, 25), new Vector2(50, 50), Color.Red, aaSize: 1f);
                batch.PopLayer();
            });
            int left = Get(px, Height, 24, 50).R + Get(px, Height, 25, 50).R;
            int right = Get(px, Height, 74, 50).R + Get(px, Height, 75, 50).R;
            int top = Get(px, Height, 50, 24).R + Get(px, Height, 50, 25).R;
            int bottom = Get(px, Height, 50, 74).R + Get(px, Height, 50, 75).R;
            int most = Math.Max(Math.Max(left, right), Math.Max(top, bottom));
            int least = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
            Check(least >= 247 && most <= 263 && most - least <= 8, $"layer blurred by {blur} is even on every side (edges sum to {left}, {right}, {top}, {bottom})");
        }
    }

    // A round mask over a square, and the same mask inverted.
    private void MaskCutsWhatFollows() {
        foreach (bool invert in new[] { false, true }) {
            Color[] px = Draw(RenderTargetUsage.PreserveContents, batch => {
                batch.PushMask(invert);
                batch.FillCircle(new Vector2(50, 50), 25, Color.White);
                batch.ApplyMask();
                batch.FillRectangle(new Vector2(10, 10), new Vector2(80, 80), Color.Red);
                batch.PopMask();
            });
            Color inside = Get(px, Height, 50, 50);
            Color outside = Get(px, Height, 15, 15);
            Check(invert ? IsBlack(inside) && IsRed(outside) : IsRed(inside) && IsBlack(outside), $"{(invert ? "inverted mask" : "mask")} cuts what follows");
        }
    }

    // Layers draw somewhere else first, and going back must not lose what was already drawn.
    private void LayersKeepTheTarget(RenderTargetUsage usage) {
        Color[] px = Draw(usage, batch => {
            batch.PushLayer(0.5f, 2f);
            batch.FillCircle(new Vector2(70, 50), 15, Color.White);
            batch.PopLayer();
        }, batch => batch.FillRectangle(new Vector2(10, 10), new Vector2(20, 20), Color.Red));
        Check(IsRed(Get(px, Height, 20, 20)) && IsBlack(Get(px, Height, 5, 95)) && Get(px, Height, 70, 50).G > 100, $"layers keep what's in a {usage} target");
    }

    private void UsedFeaturesNamesWhatDrew() {
        using var batch = new ShapeBatch(GraphicsDevice, ShapeFeatures.Dashes);
        var fade = new Gradient(new Vector2(0, 0), Color.Red, new Vector2(50, 0), Color.Blue);
        var palette = new Gradient(new Vector2(0, 0), new Vector2(50, 0), new Palette(new Vector3(0.5f), new Vector3(0.5f), new Vector3(1f), new Vector3(0f, 0.33f, 0.67f)));
        Check(batch.UsedFeatures == ShapeFeatures.None, $"a warmup isn't a used feature ({batch.UsedFeatures})");

        ShapeFeatures expected = ShapeFeatures.None;
        void Uses(string name, ShapeFeatures added, Action draw) {
            batch.Begin();
            draw();
            batch.End();
            expected |= added;
            Check(batch.UsedFeatures == expected, $"{name}: used features are {expected} ({batch.UsedFeatures})");
        }
        Uses("circle", ShapeFeatures.None, () => batch.FillCircle(new Vector2(50, 50), 20, Color.Red));
        Uses("clip", ShapeFeatures.Clips, () => {
            batch.PushClip(new RectangleF(10, 10, 50, 50));
            batch.FillCircle(new Vector2(50, 50), 20, Color.Red);
            batch.PopClip();
        });
        Uses("ellipse in a layer", ShapeFeatures.EllipsesAndPaths, () => {
            batch.PushLayer(0.5f);
            batch.FillEllipse(new Vector2(50, 50), 20, 10, Color.Red);
            batch.PopLayer();
        });
        Uses("gradient", ShapeFeatures.Gradients, () => batch.FillCircle(new Vector2(50, 50), 20, fade));
        Uses("border gradient", ShapeFeatures.BorderGradients, () => batch.BorderCircle(new Vector2(50, 50), 20, fade, 2f));
#if !FNA
        Uses("palette", ShapeFeatures.Ramps, () => batch.FillCircle(new Vector2(50, 50), 20, palette));
#endif
        Uses("dashes", ShapeFeatures.Dashes, () => batch.BorderCircle(new Vector2(50, 50), 20, Color.Red, 2f, dash: new DashStyle(4f, 4f)));
    }

#if FNA
    // FNA translates the bytecode when a version loads, and refuses some that compiled. A warmup
    // picks the smallest version that covers what it asks for, so asking for every mix loads all
    // of them.
    private void EveryVersionLoads() {
        string? error = null;
        using var batch = new ShapeBatch(GraphicsDevice, warmup: false);
        for (int i = 0; i <= (int)ShapeFeatures.All && error is null; i++) {
            var features = (ShapeFeatures)i;
            if ((features & ShapeFeatures.Ramps) != 0) continue;
            try {
                batch.Warmup(features);
            } catch (Exception e) {
                error = $"{features}: {e.Message}";
            }
        }
        Check(error is null, $"every version of the shader loads ({error})");
    }

    private void FnaNamesWhatItLacks() {
        var fade = new Gradient(new Vector2(20, 0), Color.Red, new Vector2(80, 0), Color.Blue);
        var palette = new Gradient(new Vector2(0, 0), new Vector2(50, 0), new Palette(new Vector3(0.5f), new Vector3(0.5f), new Vector3(1f), new Vector3(0f, 0.33f, 0.67f)));
        var dash = new DashStyle(4f, 4f);
        void Fails(string expected, Action<ShapeBatch> draw) {
            using var batch = new ShapeBatch(GraphicsDevice);
            batch.Begin();
            draw(batch);
            string? error = Error(batch.End);
            Check(error == expected, $"a shape FNA can't draw says why ({error})");
        }
        Fails("This shader can't draw Ramps.", b => b.FillCircle(new Vector2(50, 50), 20, palette));
        Fails("This shader can't draw Dashes, Gradients, EllipsesAndPaths on the same shape.", b => b.DrawEllipse(new Vector2(50, 50), 30, 20, fade, Color.Red, 2f, dash: dash));
        Fails("This shader can't draw Dashes, BorderGradients, EllipsesAndPaths on the same shape.", b => b.DrawEllipse(new Vector2(50, 50), 30, 20, Color.Red, fade, 2f, dash: dash));
    }

    private void FnaWarmsUpWhatItCan() {
        using var batch = new ShapeBatch(GraphicsDevice, warmup: false);
        string? error = Error(() => batch.Warmup(ShapeFeatures.All & ~ShapeFeatures.Ramps));
        Check(error is null, $"warmup takes features that no version has together ({error})");
        error = Error(() => batch.Warmup(ShapeFeatures.All));
        Check(error == "This shader can't draw Ramps.", $"warmup names the feature FNA lacks ({error})");
    }
#else
    // A batch with dashes and gradients in it, on a shader that has a technique for each but none
    // for both. Overlaps make sure the shapes keep their order.
    private void MixedBatchDrawsWithoutOneTechnique() {
        using Effect effect = MixedBatchEffect();
        var fade = new Gradient(new Vector2(20, 0), Color.Red, new Vector2(80, 0), Color.Blue);
        var shapes = new Action<ShapeBatch>[] {
            b => b.FillRectangle(new Vector2(5, 5), new Vector2(60, 60), Color.White),
            b => b.BorderCircle(new Vector2(40, 40), 30, Color.Lime, 6f, dash: new DashStyle(8f, 8f)),
            b => b.FillCircle(new Vector2(50, 50), 25, fade),
            b => b.BorderRectangle(new Vector2(35, 35), new Vector2(50, 50), Color.Yellow, 6f, dash: new DashStyle(8f, 8f)),
            b => b.FillCircle(new Vector2(75, 75), 15, fade),
        };

        Color[] apart = Draw(shapes.Length, i => shapes[i]);
        string result;
        bool same = false;
        try {
            Color[] together = Draw(1, _ => b => { foreach (var shape in shapes) shape(b); });
            int different = together.Zip(apart).Count(p => p.First != p.Second);
            same = different == 0;
            result = $"{different} pixels differ";
        } catch (InvalidOperationException e) {
            result = e.Message;
        }
        GraphicsDevice.SetRenderTarget(null);
        Check(same, $"a mixed batch draws what a batch per shape does ({result})");

        Color[] Draw(int batches, Func<int, Action<ShapeBatch>> draw) {
            using var target = new RenderTarget2D(GraphicsDevice, Height, Height, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            GraphicsDevice.SetRenderTarget(target);
            GraphicsDevice.Clear(Color.Black);
            using var batch = new ShapeBatch(GraphicsDevice, effect);
            for (int i = 0; i < batches; i++) {
                batch.Begin();
                draw(i)(batch);
                batch.End();
            }
            GraphicsDevice.SetRenderTarget(null);
            var pixels = new Color[Height * Height];
            target.GetData(pixels);
            return pixels;
        }
    }

    private Effect MixedBatchEffect() {
        using var stream = new MemoryStream();
        typeof(SmokeGame).Assembly.GetManifestResourceStream("MixedBatch.knifx")!.CopyTo(stream);
        return new Effect(GraphicsDevice, stream.ToArray());
    }

    // UsedFeatures can name features that no single technique has, and it's made to go to Warmup.
    private void WarmupCompilesWhatAMixedBatchNeeds() {
        using Effect effect = MixedBatchEffect();
        using var batch = new ShapeBatch(GraphicsDevice, effect, warmup: false);
        Check(Error(() => batch.Warmup(ShapeFeatures.Dashes | ShapeFeatures.Gradients)) is null, "warmup takes features that no technique has together");
        string? error = Error(() => batch.Warmup(ShapeFeatures.Dashes | ShapeFeatures.Text));
        Check(error == "This shader can't draw Text.", $"warmup names a feature the shader doesn't have ({error})");
    }

    // The error has to say which feature is in the way, since a shape can use several.
    private void MissingFeatureIsNamed() {
        using Effect effect = MixedBatchEffect();
        var fade = new Gradient(new Vector2(20, 0), Color.Red, new Vector2(80, 0), Color.Blue);
        void Fails(string expected, Action<ShapeBatch> draw) {
            using var batch = new ShapeBatch(GraphicsDevice, effect);
            batch.Begin();
            draw(batch);
            string? error = Error(batch.End);
            Check(error == expected, $"a shape the shader can't draw says why ({error})");
        }
        Fails("This shader can't draw EllipsesAndPaths.", b => b.DrawEllipse(new Vector2(50, 50), 30, 20, fade, Color.Red));
        Fails("This shader can't draw Dashes, Gradients on the same shape.", b => b.DrawCircle(new Vector2(50, 50), 30, fade, Color.Red, 2f, dash: new DashStyle(4f, 4f)));
    }

#endif

    private static string? Error(Action action) {
        try {
            action();
            return null;
        } catch (InvalidOperationException e) {
            return e.Message;
        }
    }

    private Color[] Draw(RenderTargetUsage usage, Action<ShapeBatch> draw, Action<ShapeBatch>? before = null, BlendState? blend = null) {
        using var target = new RenderTarget2D(GraphicsDevice, Height, Height, false, SurfaceFormat.Color, DepthFormat.None, 0, usage);
        using var batch = new ShapeBatch(GraphicsDevice);
        GraphicsDevice.SetRenderTarget(target);
        GraphicsDevice.Clear(Color.Black);
        if (before != null) {
            batch.Begin();
            before(batch);
            batch.End();
        }
        batch.Begin(blendState: blend);
        draw(batch);
        batch.End();
        GraphicsDevice.SetRenderTarget(null);
        var pixels = new Color[Height * Height];
        target.GetData(pixels);
        return pixels;
    }

    private Color[] Render(string markup, int width, int height = Height) {
        if (!ShapeSvg.TryLoad(markup, out ShapeSvg? svg)) throw new InvalidOperationException("The SVG didn't load.");
        using var target = new RenderTarget2D(GraphicsDevice, width, height, false, SurfaceFormat.Color, DepthFormat.None);
        var batch = new ShapeBatch(GraphicsDevice);
        GraphicsDevice.SetRenderTarget(target);
        GraphicsDevice.Clear(Color.Black);
        batch.Begin();
        batch.DrawSvg(svg, Vector2.Zero, height);
        batch.End();
        GraphicsDevice.SetRenderTarget(null);
        var pixels = new Color[width * height];
        target.GetData(pixels);
        return pixels;
    }

    private static Color Get(Color[] px, int width, int x, int y) => px[y * width + x];

    // A few levels of slack: coverage is rounded to eight bits, so a solid pixel can read 254.
    // A gap or a missing area is far darker than that.
    private static bool IsRed(Color c) => c.R >= 245 && c.G <= 10 && c.B <= 10;

    private static bool IsBlack(Color c) => c.R <= 10 && c.G <= 10 && c.B <= 10;

    // Whether every pixel in the rectangle is red, leaving out a margin of pixels at its
    // edge where the shape's own anti aliased border may fall. Prints the first one that isn't.
    private static bool AllRed(Color[] px, int width, int x0, int y0, int x1, int y1, int margin) {
        for (int y = y0 + margin; y < y1 - margin; y++) {
            for (int x = x0 + margin; x < x1 - margin; x++) {
                Color c = Get(px, width, x, y);
                if (!IsRed(c)) {
                    Console.WriteLine($"     first pixel that isn't red: ({x}, {y}) is {c}");
                    return false;
                }
            }
        }
        return true;
    }

    private void Check(bool ok, string description) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {description}");
        if (!ok) Failures++;
    }
}
