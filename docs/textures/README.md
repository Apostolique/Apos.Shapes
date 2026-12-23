# Textures
This guide will show you how to draw textures with the `ShapeBatch`.

The `ShapeBatch` implements the `SpriteBatch` texture API. This makes it possible to draw textures along with shapes without breaking the batch.

```csharp
protected override void LoadContent() {
    _sb = new ShapeBatch(GraphicsDevice);
    _texture = Content.Load<Texture2D>("image");
}

protected override void Draw(GameTime gameTime) {
    GraphicsDevice.Clear(Color.Black);

    _sb.Begin();
    _sb.Draw(_texture, new Vector2(100, 100));
    _sb.FillCircle(new Vector2(280, 132), 75, new Color(96, 165, 250));
    _sb.End();

    base.Draw(gameTime);
}

ShapeBatch _sb;
Texture2D _texture;
```

![A texture drawn next to a circle](textures.png)

The overloads mirror the `SpriteBatch` ones. You can pass a destination rectangle, a source rectangle, a mask color, a rotation, an origin, a scale, and sprite effects. `RectangleF` comes from MonoGame.Extended:

```csharp
using MonoGame.Extended;
```

```csharp
_sb.Draw(_texture, new RectangleF(100, 100, 200, 150), Color.White);
_sb.Draw(_texture, new Vector2(400, 175), Color.White, MathF.PI / 4f, new Vector2(50, 50), 2f);
```

![A stretched texture and a rotated scaled texture](textures-overloads.png)

Textures need premultiplied alpha, or see-through edges come out too bright. The content pipeline does that for you. `Texture2D.FromStream` doesn't unless you ask it to:

```csharp
using Stream stream = File.OpenRead("image.png");
var texture = Texture2D.FromStream(GraphicsDevice, stream, DefaultColorProcessors.PremultiplyAlpha);
```

## Rounded corners

`FillRectangle` and `DrawRectangle` take a texture in place of a color. The texture stretches over the rectangle, and the corners round the same way they do on a shape. A source rectangle picks the part of the texture to read:

```csharp
_sb.FillRectangle(new Vector2(100, 100), new Vector2(200, 150), _photo, 16f);
_sb.FillRectangle(new Vector2(320, 100), new Vector2(150, 150), _photo, 75f, source: new RectangleF(64, 0, 192, 192));
_sb.DrawRectangle(new Vector2(490, 100), new Vector2(200, 150), _photo, Color.White, 4f, 16f);
```

![Textures in a rounded rectangle, a circle, and a rounded rectangle with a border](textures-rounded.png)

They take a `CornerRadii`, a rotation, and an anti-aliasing size like a rectangle does, then a source rectangle and a mask color. The edge is anti-aliased like a shape's, so a rotated texture stays smooth. The border is a color or a gradient, and it grows inward over the texture.

## World matrix

The draw calls are backed by a `Matrix3x2`. The matrix transforms a 1x1 quad which supports more drawing options than what the `SpriteBatch` provides. You can pass it directly:

```csharp
_sb.Draw(_texture, Matrix3x2.CreateScale(_texture.Width, _texture.Height) * Matrix3x2.CreateRotationZ(MathF.PI / 4f) * Matrix3x2.CreateTranslation(100, 100));
```

![A texture transformed by a world matrix](textures-matrix.png)

## One texture at a time

The `ShapeBatch` draws with a single texture slot, so switching to a different texture costs a draw call. Group your draw calls by texture when possible, or pack your images into a texture atlas and use the source rectangle overloads.

Text is not affected. It's drawn from the font's outlines, which sit in their own texture slots.
