using System;
using System.Runtime.Versioning;
using GameProject;
using MonoGame.Runtime.Browser.WebGL2;

[assembly: SupportedOSPlatform("browser")]

// A sleep would block the page, and the game can lose focus while it's still on screen.
await BrowserGame.RunAsync(new GameRoot { InactiveSleepTime = TimeSpan.Zero });
