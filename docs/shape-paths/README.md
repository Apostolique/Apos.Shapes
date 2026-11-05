# Shape paths
This guide will show you how to draw your own outlines with a `ShapePath`.

A `ShapePath` is an outline made of lines, curves and arcs, like a `path` in an SVG file. You build it once, then fill it, stroke it, or both, as often as you want. The fill is solved from the curves per pixel the same way text is, so it stays sharp at any size, rotation and zoom. It's also what SVG drawings are made of.

## Build a path

`MoveTo` starts an outline. `LineTo`, `QuadTo`, `CubicTo` and `ArcTo` add to it from where the last one ended, and `Close` joins it back to where it started:

```csharp
protected override void LoadContent() {
    _sb = new ShapeBatch(GraphicsDevice);

    _heart = new ShapePath();
    _heart.MoveTo(new Vector2(120, 70));
    _heart.CubicTo(new Vector2(120, 30), new Vector2(40, 20), new Vector2(40, 80));
    _heart.CubicTo(new Vector2(40, 130), new Vector2(100, 160), new Vector2(120, 200));
    _heart.CubicTo(new Vector2(140, 160), new Vector2(200, 130), new Vector2(200, 80));
    _heart.CubicTo(new Vector2(200, 20), new Vector2(120, 30), new Vector2(120, 70));
    _heart.Close();
}

ShapeBatch _sb;
ShapePath _heart;
```

Then fill it between `Begin` and `End`. `position` is where the path's own (0, 0) lands:

```csharp
_sb.Begin();
_sb.FillPath(_heart, Vector2.Zero, Color.White);
_sb.End();
```

![A heart filled from four cubic curves](fill.png)

A path can hold any number of outlines. Call `MoveTo` again to start the next one. A fill treats every outline as closed, whether or not you called `Close`.

`ArcTo` takes an arc the way SVG writes one: the two radii of an ellipse, how far it's turned, which of the two ways around to go, and where to end.

## Fill rules

An outline that crosses itself, or one inside another, needs a rule for what counts as inside. `FillRule.NonZero` fills wherever the outline wraps at all, while `FillRule.EvenOdd` only fills where it wraps an odd number of times:

```csharp
var star = new ShapePath();
for (int i = 0; i < 5; i++) {
    float a = -MathF.PI / 2 + i * 4 * MathF.PI / 5;
    Vector2 p = new Vector2(MathF.Cos(a), MathF.Sin(a)) * 100;
    if (i == 0) star.MoveTo(p);
    else star.LineTo(p);
}
star.Close();

_sb.FillPath(star, new Vector2(120, 125), Color.White);
_sb.FillPath(star, new Vector2(360, 125), Color.White, fillRule: FillRule.EvenOdd);
```

![A star drawn in one stroke, filled nonzero then even-odd](fill-rule.png)

The rule is picked when you draw, so one path can be drawn both ways. With nonzero, an outline that goes around the other way from the one around it cuts a hole. With even-odd, every outline inside another cuts a hole whichever way it goes.

## Strokes

`BorderPath` strokes the outlines and `DrawPath` fills then strokes on top. The stroke is centered on the outline, so half of it lands outside. An outline you closed joins its two ends, the others get caps. Joins, caps, the miter limit and dashes work the same way they do on the other [paths](../shapes/README.md#path):

```csharp
var wave = new ShapePath();
wave.MoveTo(new Vector2(270, 170));
wave.CubicTo(new Vector2(310, 10), new Vector2(390, 230), new Vector2(450, 70));

_sb.DrawPath(_heart, Vector2.Zero, new Color(37, 99, 235), Color.White, 8f);
_sb.BorderPath(wave, Vector2.Zero, Color.White, 8f, dash: new DashStyle(16f, 12f, cap: DashCap.Round));
```

![A blue heart with a white stroke, next to a dashed curve](strokes.png)

`thickness` is the stroke's full width in world units. Scaling the path doesn't change it. A dash pattern starts over on every outline.

## Move, turn and scale it

`scale` sets how many world units one path unit covers, per axis, so a path doesn't have to be built at the size you draw it. A negative axis mirrors it. `rotation` turns it around `position`, and `origin` moves the point it turns around, in world units after scaling:

```csharp
Vector2 middle = new Vector2(120, 110) * 0.5f;
_sb.FillPath(_heart, new Vector2(0, 60), Color.White, scale: new Vector2(0.5f));
_sb.FillPath(_heart, new Vector2(210, 120), Color.White, rotation: 0.5f, scale: new Vector2(0.5f), origin: middle);
_sb.FillPath(_heart, new Vector2(290, 85), Color.White, scale: new Vector2(0.75f, 0.35f));
```

![A small heart, a turned one, and a squashed one](transform.png)

None of this costs anything extra, since the path is only prepared once. A local gradient reads its points in world units out from `position`, and turns with the path.

To skew a path, or to move its points for good, call `Transform` with a `Matrix`. That changes the path itself. `Clone` gives you a copy to change without touching the original.

## Change it every frame

The first draw after a change prepares the fill, and that's the expensive part. A path you only move, turn, scale or recolor pays it once. A path you edit pays it again on the next draw, so you can animate the outline itself by calling `Clear` and building it again every frame, though that frame pays for the bake. Keep the paths that don't change apart from the ones that do.

To pay it before the first frame instead, call `Prepare` once the path is built, on a loading screen or another thread:

```csharp
_heart.Close();
_heart.Prepare();
```

One path can be drawn by any number of batches, from any thread. Don't change it while another thread is drawing it.

## Bounds and points

`Measure.Path` gives the box a path covers once it's drawn, with the same position, rotation, scale and origin you draw it with. Pass the stroke's thickness, join and miter limit when you stroke it, since a sharp miter reaches past the stroke. Like every other measure it needs no batch, so a camera can cull with it:

```csharp
RectangleF box = Measure.Path(_heart, new Vector2(210, 120), 8f, rotation: 0.5f, scale: new Vector2(0.5f), origin: middle);
```

`Bounds` is the same box in the path's own units, before any of that.

`Flatten` hands back one outline as the points of a polyline that follows it, the same one a stroke follows. `OutlineCount` says how many there are and `IsClosed` whether `Close` ended one. That's handy for collisions and physics shapes:

```csharp
var points = new List<Vector2>();
for (int i = 0; i < _heart.OutlineCount; i++) {
    _heart.Flatten(i, points);
    // Feed the points to your physics engine.
}
```

## Curve accuracy

Cubic curves and arcs are approximated as they're added, and strokes follow the outline as short straight pieces. By default each curve is held to a thousandth of its own size. Set `Tolerance` to a distance in the path's own units to pick it yourself. It applies to the curves added after you set it, so set it first:

```csharp
var path = new ShapePath(tolerance: 0.05f);
```

A path built small and drawn at a large scale shows that approximation larger too, so give it a smaller tolerance.

## Follow up

[Textures](../textures/README.md), a guide that shows how to draw textures with the `ShapeBatch`.
