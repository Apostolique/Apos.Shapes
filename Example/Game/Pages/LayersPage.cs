using System;
using Apos.Shapes;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoGame.Extended;

namespace GameProject {
    public class LayersPage : Page {
        public LayersPage(ShapeBatch sb, ShapeFont font) : base(sb, font) { }

        public override string Name => "Layers";
        public override string Description => "A layer draws a group of shapes as one image, so an opacity, a blur or a blend state applies to all of it at once.";

        protected override void DrawPage(float t, Vector2 mouse) {
            Vector2 c = Card(0, "Group opacity", "Fading each shape shows what's\nunder it. A layer fades as one.");
            float fade = 0.15f + 0.85f * Wave(t, 5f);
            Stripes(c);
            Badge(c + new Vector2(-66, -5), fade);
            Sb.PushLayer(fade);
            Badge(c + new Vector2(66, -5), 1f);
            Sb.PopLayer();
            Label(c + new Vector2(-66, 75), "Each shape", 13f, TWColor.Gray300);
            Label(c + new Vector2(66, 75), "Layer", 13f, TWColor.Gray300);
            EndCard();

            c = Card(1, "Text shadow", "The same text drawn first in a\nblurred layer.");
            Sb.FillRectangle(Panel(c), new Gradient(c + new Vector2(0, -95), TWColor.Amber300, c + new Vector2(0, 100), TWColor.Rose400), 10f);
            float lift = Wave(t, 3f);
            Sb.PushLayer(0.7f, 2f + 5f * lift);
            Label(c + new Vector2(0, 4 + 10 * lift), "Shadow", 58f, TWColor.Black);
            Sb.PopLayer();
            Label(c + new Vector2(0, -4 * lift), "Shadow", 58f, TWColor.White);
            EndCard();

            c = Card(2, "Glow", "A blurred layer that adds to\nwhat's behind it.");
            float buzz = 0.75f + 0.25f * MathF.Sin(t * 3f) * MathF.Sin(t * 7.3f);
            Sb.PushLayer(buzz, 9f, BlendState.Additive);
            Neon(c, TWColor.Fuchsia500, TWColor.Cyan400, 5f);
            Sb.PopLayer();
            Neon(c, TWColor.Pink100, TWColor.Cyan100, 2f);
            EndCard();

            c = Card(3, "Soft paths", "Any shape can blur, even a\npath with many joints.");
            Span<Vector2> wave = stackalloc Vector2[48];
            for (int i = 0; i < wave.Length; i++) {
                float x = i / (wave.Length - 1f);
                wave[i] = c + new Vector2(-105 + 210 * x, 5 + 50 * MathF.Sin(x * 9f + t * 1.5f) * MathF.Sin(x * MathF.PI));
            }
            Sb.PushLayer(blur: 8f);
            Sb.FillPath(wave, 11f, TWColor.Emerald400);
            Sb.PopLayer();
            Sb.FillPath(wave, 2f, TWColor.Emerald100);
            EndCard();

            c = Card(4, "Dialog", "The menu goes out of focus\nbehind the dialog.");
            float open = MathHelper.SmoothStep(0f, 1f, MathHelper.Clamp(Wave(t, 6f) * 2f - 0.5f, 0f, 1f));
            Sb.PushLayer(1f - 0.5f * open, 5f * open);
            for (int i = 0; i < 4; i++) {
                var row = new RectangleF(c.X - 110, c.Y - 85 + i * 44, 220, 36);
                Sb.DrawRectangle(row, TWColor.Gray800, i == 1 ? TWColor.Sky400 : TWColor.Gray600, 2f, 8f);
                Label(new Vector2(c.X, row.Y + 18), _menu[i], 17f, TWColor.Gray100);
            }
            Sb.PopLayer();
            Sb.PushLayer(open);
            var dialog = new RectangleF(c.X - 85, c.Y - 45 + 14 * (1f - open), 170, 90);
            Sb.DrawRectangle(dialog, TWColor.Slate100, TWColor.White, 2f, 12f);
            Label(new Vector2(c.X, dialog.Y + 28), "Quit the game?", 16f, TWColor.Slate800);
            Sb.FillRectangle(new RectangleF(c.X - 60, dialog.Y + 50, 120, 26), TWColor.Rose500, 6f);
            Label(new Vector2(c.X, dialog.Y + 63), "Quit", 15f, TWColor.White);
            Sb.PopLayer();
            EndCard();

            c = Card(5, "Even borders", "A see-through text border stays\none color inside a layer.");
            Stripes(c);
            Sb.PushLayer(0.55f);
            Vector2 half = Font.MeasureString("Score", 64f) * 0.5f;
            Sb.DrawString(Font, "Score", c, 64f, TWColor.White, TWColor.Indigo500, 7f, 0.08f * MathF.Sin(t * 1.3f), half);
            Sb.PopLayer();
            EndCard();

            c = Card(6, "Clips", "A clip around a layer cuts its\nblur. One inside gets blurred.");
            Vector2 ball = new(70 * MathF.Sin(t * 1.4f), 0f);
            var top = new RectangleF(c.X - 60, c.Y - 85, 120, 70);
            var bottom = new RectangleF(c.X - 60, c.Y + 10, 120, 70);
            Sb.PushClip(top, 10f);
            Sb.PushLayer(blur: 7f);
            Sb.FillCircle(c + ball + new Vector2(0, -50), 28, TWColor.Lime400);
            Sb.PopLayer();
            Sb.PopClip();
            Sb.PushLayer(blur: 7f);
            Sb.PushClip(bottom, 10f);
            Sb.FillCircle(c + ball + new Vector2(0, 45), 28, TWColor.Lime400);
            Sb.PopClip();
            Sb.PopLayer();
            Sb.BorderRectangle(top, TWColor.Gray500, 1f, 10f);
            Sb.BorderRectangle(bottom, TWColor.Gray500, 1f, 10f);
            EndCard();

            c = Card(7, "Nesting", "Each layer applies to the ones\ninside it.");
            Sb.PushLayer(0.4f + 0.6f * Wave(t, 4f));
            Sb.FillRectangle(new RectangleF(c.X - 100, c.Y - 75, 200, 150), TWColor.Indigo500, 16f);
            Sb.PushLayer(blur: 6f, blend: BlendState.Additive);
            for (int i = 0; i < 5; i++) Sb.FillCircle(c + Polar(t + i * MathF.Tau / 5f, 48), 14, TWColor.Amber400);
            Sb.PopLayer();
            for (int i = 0; i < 5; i++) Sb.FillCircle(c + Polar(t + i * MathF.Tau / 5f, 48), 9, TWColor.Amber100);
            Sb.PopLayer();
            EndCard();
        }

        private void Stripes(Vector2 c) {
            for (int i = 0; i < 9; i++) {
                Sb.FillLine(c + new Vector2(-130 + i * 32, 90), c + new Vector2(-90 + i * 32, -85), 5f, TWColor.Gray700);
            }
        }
        private void Badge(Vector2 c, float alpha) {
            Sb.DrawRectangle(new RectangleF(c.X - 52, c.Y - 60, 104, 120), WithAlpha(TWColor.Sky500, alpha), WithAlpha(TWColor.Sky200, alpha), 4f, 14f);
            Sb.FillCircle(c + new Vector2(-14, -14), 28, WithAlpha(TWColor.Rose500, alpha));
            Sb.FillCircle(c + new Vector2(16, 10), 28, WithAlpha(TWColor.Amber300, alpha));
        }
        private void Neon(Vector2 c, Color sign, Color text, float thickness) {
            Sb.BorderRectangle(new RectangleF(c.X - 105, c.Y - 50, 210, 100), sign, thickness, 24f);
            Label(c, "ARCADE", 46f, text);
        }

        private static readonly string[] _menu = ["Continue", "Options", "Credits", "Quit"];
    }
}
