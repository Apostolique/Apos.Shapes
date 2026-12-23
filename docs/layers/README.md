# Layers
This guide will show you how to fade, blur and blend a group of shapes as if it was a single image.

Everything drawn between `PushLayer` and `PopLayer` goes into a layer. The layer then draws in the batch as one image:

```csharp
_sb.PushLayer(0.6f);
_sb.FillCircle(new Vector2(290, 75), 45f, blue);
_sb.FillCircle(new Vector2(345, 75), 45f, pink);
_sb.PopLayer();
```

![Two overlapping circles that are each see-through, next to two that are see-through as one](opacity.png)

The first pair has no layer. Each circle is see-through on its own, so you can see one through the other. The second pair is in a layer with an opacity of `0.6f`. That's what you want for a menu that fades in, or for see-through text with a border.

Shapes, text, textures and SVGs can all go in a layer.

## Blur

The second parameter blurs the layer. It's the standard deviation of a Gaussian blur, in world units, so it zooms with the shapes. Draw something blurred and then draw it again on top to get a soft shadow:

```csharp
_sb.PushLayer(0.8f, blur: 4f);
_sb.DrawString(_font, "Soft shadow", new Vector2(46, 33), 50f, Color.Black);
_sb.PopLayer();

_sb.DrawString(_font, "Soft shadow", new Vector2(42, 26), 50f, Color.White);
```

![White text over a soft black shadow](blur.png)

For a circle, an ellipse, a rectangle, a chamfer or a line on its own, use the [blurred shapes](../blur/README.md) instead. They cost a single quad.

The first blur loads a small shader. You can draw a blurred layer on your loading screen to get that out of the way.

## Blending

The third parameter is the `BlendState` the layer draws with. `BlendState.Additive` adds the layer to what's behind it, which makes it glow:

```csharp
_sb.PushLayer(blur: 7f, blend: BlendState.Additive);
_sb.DrawString(_font, "Glow", new Vector2(145, 20), 60f, sky, sky, 3f);
_sb.PopLayer();

_sb.DrawString(_font, "Glow", new Vector2(145, 20), 60f, Color.White);
```

![White text with a blue glow around it](glow.png)

Without one, the layer blends the way the batch does. Shapes inside a layer always blend with each other normally.

## Frosted glass

A layer can blur a texture too. If your game draws its scene to a `RenderTarget2D`, you can draw that scene again inside a panel, blurred:

```csharp
_sb.Begin();
_sb.Draw(_scene, Vector2.Zero);

var panel = new RectangleF(40, 90, 230, 130);
var area = new RectangleF(-30, -30, _scene.Width + 60, _scene.Height + 60);
_sb.PushClip(panel, 16f);
_sb.PushLayer(blur: 8f);
_sb.Draw(_scene, area, area, Color.White);
_sb.PopLayer();
_sb.PopClip();

_sb.DrawRectangle(panel, new Color(255, 255, 255, 40), new Color(255, 255, 255, 120), 1.5f, 16f);
_sb.End();
```

![Two glass panels with a blurred city behind them](glass.png)

`area` is a little larger than the scene, by about three to four times the blur. That repeats the scene's last pixels past its edges, so a panel at the edge of the screen has something to blur. Use a [mask](../clipping/README.md#any-shape) instead of the clip for a panel of any other shape. Only the part inside the clip gets blurred, so a small panel is cheap.

## Clips

A clip that's active when you call `PushLayer` cuts the finished layer, so a blur stops at its edge. A clip pushed inside the layer cuts what you draw in it, and then its edge gets blurred too. Clips pushed inside a layer end with it.

To cut a layer to any other shape, see [masks](../clipping/README.md#any-shape).

## Nesting

Layers can go inside other layers. An outer layer applies to the ones inside it, so a menu can fade out with its own shadows and glows.

## Cost

Each layer draws to a render target about as large as what's in it, then draws that to the screen. A blur adds a few passes over it. A few dozen layers are fine, but don't put every icon in one of its own. A layer with an opacity of 1, no blur and no blend state costs nothing, so you can leave one around a menu that only fades sometimes.

`End` draws the layers and then goes back to the render target you had bound. If you draw to your own `RenderTarget2D`, create it with `RenderTargetUsage.PreserveContents`. The default is `DiscardContents`, which takes an extra copy to keep what you already drew, and clears the depth buffer.

## Follow up

[Text](../text/README.md), a guide that shows how to draw text with the `ShapeBatch`.
