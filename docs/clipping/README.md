# Clipping
This guide will show you how to clip your draws to a rectangle.

Call `SetClipRect` to clip everything that gets drawn after it. Pass `null` to stop clipping. `RectangleF` comes from MonoGame.Extended:

```csharp
using MonoGame.Extended;
```

```csharp
_sb.Begin();

_sb.SetClipRect(new RectangleF(100, 100, 200, 150));
_sb.FillCircle(new Vector2(120, 120), 75, Color.White);
_sb.SetClipRect(null);

_sb.End();
```

![A circle cut off by a clip rectangle](clipping.png)

The circle gets cut off at the edges of the clip rectangle. The outline shows where the clip rectangle is. Clipping is done on the GPU and applies to shapes, text, and textures alike. Each time the clip changes, what was drawn so far goes out in its own draw call.

The clip rectangle is independent from `Begin` and `End`. It stays active until you clear it with `null`.

## Rounded corners

The second parameter rounds the corners of the clip rectangle. Fully rounding a square clip gives a circle mask:

```csharp
_sb.SetClipRect(new RectangleF(100, 100, 200, 200), 100f);
```

![A gradient clipped to a circle mask](clipping-rounded.png)

## Rotation

The third parameter rotates the clip rectangle around its center. The angle is in radians.

```csharp
_sb.SetClipRect(new RectangleF(100, 100, 200, 150), 0f, MathF.PI / 4f);
```

![A gradient clipped to a rotated rectangle](clipping-rotation.png)

## Anti-aliasing

The fourth parameter is the size of the anti-aliasing edge in pixels. The default is `1.5f` which matches the shapes. Set it to `0f` to get a hard scissor edge.

```csharp
_sb.SetClipRect(new RectangleF(100, 100, 200, 150), aaSize: 0f);
```

Both images are zoomed in. The first one uses the default anti-aliasing, the second one has it turned off:

![A zoomed clip edge with the default anti-aliasing](clipping-aa-default.png)
![A zoomed clip edge with a hard scissor edge](clipping-aa-zero.png)

## Nesting

`PushClip` clips to a rectangle inside the clips that are already active, so draws only land where all of them overlap. `PopClip` takes it off again. Every clip keeps its own rounding and rotation:

```csharp
_sb.PushClip(new RectangleF(50, 50, 180, 180), 40f, 0.35f);
_sb.PushClip(new RectangleF(-30, 110, 340, 60), 35f, -0.45f);
_sb.FillRectangle(new Vector2(0, 0), new Vector2(280, 280), gradient);
_sb.PopClip();
_sb.PopClip();
```

![A gradient clipped to where two rotated rounded rectangles overlap](clipping-nested.png)

Up to four clips that cut across each other apply at once. A clip that sits whole inside another one doesn't count toward that, which covers the usual case of panels inside panels. `SetClipRect` replaces every clip that's active with its own.

## Any shape

Clips are rectangles. To cut your draws to any other shape, use a mask. Draw the mask after `PushMask`, then call `ApplyMask`, draw what the mask cuts, and call `PopMask`:

```csharp
_sb.PushMask();
_sb.DrawString(_font, "MASK", new Vector2(20, 5), 120f, Color.White);
_sb.ApplyMask();
_sb.FillRectangle(new Vector2(0, 0), new Vector2(330, 160), gradient);
_sb.PopMask();
```

![The word MASK filled with a gradient](mask.png)

Anything can be a mask: shapes, paths, text, textures, SVGs, or a mix of them. Its colors don't matter. Where the mask is see-through, so is what it cuts.

`invert` cuts a hole instead, and `blur` softens the edge. `blur` is in world units, like the [blurred shapes](../blur/README.md):

```csharp
_sb.PushMask(invert: true, blur: 8f);
_sb.FillCircle(new Vector2(165, 80), 45f, Color.White);
_sb.ApplyMask();
_sb.FillRectangle(new Vector2(20, 20), new Vector2(290, 120), color, 16f);
_sb.PopMask();
```

![A rounded rectangle with a soft round hole in it](mask-invert.png)

Masks nest, and they work with clips. A mask costs more than a clip though. It draws the mask and what it cuts to render targets of their own first, the same way [layers](../layers/README.md) do. Use `PushClip` for a rectangle, a rounded rectangle or a circle.

## Follow up

[Layers](../layers/README.md), a guide that shows how to fade, blur and blend a group of shapes as one.
