# Getting started
This guide will show you how to get started with the Apos.Shapes library.

Before you start, make sure that you have a valid MonoGame project. You can create a new project by following this [other guide](https://learn-monogame.github.io/how-to/get-started/).

You can run this example directly in your browser [here](https://xnafiddle.net/#code=H4sIAAAAAAAAA41S20rEMBB9X9h_mMcUllAFXxQf9uINLIi66puk6Ww7GJOSpFtU_HebWrsXF3ZDoe3MnDNzTqZypHN4-HAe38-Gg6r9TUha48zC8xct-KUV71gb-7Yvz6-sKAuSri8cl8bxh0KUGGLDQVmliiRIJZyD5OOqAcIptK-v4QCa80cxwyVJTIQWOVp4zVfMoaqlnAgvC3h1aUsdwh39LzGL_jjD6RngHDTWu_swX5CLznageml31ixIYcOyFeHXNMPFGvbGJaZy-ESO0hbgbYVr-WfSman5WClTzx3ae3T0GUzbqPzutVnjUXrMwCzRWsoQloYyuNHkSSj63BKcCod8PXko4a0R2dRoj9pvWejSzryV_WzTxxF0yIO7zctMeGThwh6pWYO8-2g67wfPrKh3QldDb87HpwqFZVOjjOUTJeRb1C9PJ5FPMCfN_scvSakpWamQBQ-emoGMPWbHcTyCoziORnASB_2B-rkgj_8pLnTG1tervaNWRD_7yrfm-QEZrfGonQMAAA).

## Install

Install using the following dotnet command:

```
dotnet add package Apos.Shapes
```

You can find other ways to install it on the [NuGet page](https://www.nuget.org/packages/Apos.Shapes/).

The library ships with a precompiled shader that is embedded in its assembly. Nothing gets added to your content pipeline and no shader compiler (or Wine on Linux / macOS) is needed. The minimum supported MonoGame version is 3.8.4.

### FNA

With [FNA](https://github.com/FNA-XNA/FNA), install `Apos.Shapes.FNA` instead. Your project brings its own FNA, version 25.02 or newer. FNA only takes smaller shaders, so it can't draw:

* Palettes, ramps, and color ramps. That includes SVG gradients, unless they have two stops at the ends.
* Dashes on an ellipse or a path that has a gradient. That includes SVG strokes.

Drawing one of those throws an `InvalidOperationException` that names the features. `RectangleF` and `Matrix3x2` come with the package, in the `MonoGame.Extended` namespace.

## Setup

Import the library with:

```csharp
using Apos.Shapes;
```

In your game's constructor, set the `GraphicsProfile` to `HiDef`. (If you're using this library with [KNI](https://github.com/kniengine/kni), set it to `FL10_0` instead.) This enables the features that the shader will use. By default, MonoGame uses the `Reach` profile. `HiDef` works on Android, iOS, and in the browser too.

```csharp
public Game1() {
    _graphics = new GraphicsDeviceManager(this);

    _graphics.GraphicsProfile = GraphicsProfile.HiDef;
}
```

In your game's `LoadContent()`, create a `ShapeBatch` instance:

```csharp
protected override void LoadContent() {
    _sb = new ShapeBatch(GraphicsDevice);
}

ShapeBatch _sb;
```

The constructor warms up the shader, which gets the driver to compile it as early as possible instead of on the first frame that draws. It can present a black frame to do that, so if your game already has something on screen, you can turn it off and call `Warmup()` when you're ready:

```csharp
_sb = new ShapeBatch(GraphicsDevice, warmup: false);
```

The shader comes in smaller versions, each with some of the features in `ShapeFeatures`: dashes, gradients, text, ellipses and paths, clips, and ramps. Each one compiles the first time something draws with it. The smallest one, which is what the constructor warms up, draws every shape but ellipses and paths in flat colors. If your game draws text and gradients, you can warm up the version with those instead:

```csharp
_sb = new ShapeBatch(GraphicsDevice, ShapeFeatures.Text | ShapeFeatures.Gradients);
```

That's one compile rather than two. You don't have to guess which features to name. `UsedFeatures` has everything the batch has drawn with so far, so you can play through your game and print it on the way out:

```csharp
protected override void OnExiting(object sender, ExitingEventArgs args) {
    Console.WriteLine(_sb.UsedFeatures); // Gradients, Text

    base.OnExiting(sender, args);
}
```

`Warmup` takes the same features, for a version you only need later:

```csharp
_sb.Warmup(ShapeFeatures.Text | ShapeFeatures.Dashes);
```

A batch draws with the version that has everything in it, so name the features your game draws together. Once a version has compiled, every batch that needs less uses it instead of waiting on a smaller one.

When you publish your game, `PublishReadyToRun` makes it start faster. .NET then compiles the library ahead of time instead of the first time each shape draws:

```xml
<PublishReadyToRun>true</PublishReadyToRun>
```

In your game's draw loop, call `Begin` and `End` and do your drawing between those two calls:

```csharp
protected override void Draw(GameTime gameTime) {
    GraphicsDevice.Clear(Color.Black);

    _sb.Begin();

    _sb.FillCircle(new Vector2(200, 100), 50, Color.White);

    _sb.End();

    base.Draw(gameTime);
}
```

![A white circle on a black background](circle.png)

Everything that is drawn within the `Begin` and `End` calls will be batched together.

## Follow up

[Shapes](../shapes/README.md), a page that lists every shape that the `ShapeBatch` can draw.
