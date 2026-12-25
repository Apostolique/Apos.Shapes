#if FNA
using System;
using Microsoft.Xna.Framework;

// MonoGame.Extended has no package for FNA, so these are the parts of it this library uses, under
// the same names so that code moves between the two.
namespace MonoGame.Extended {
    /// <summary>A rectangle with floating point coordinates.</summary>
    public struct RectangleF {
        /// <summary>A rectangle with no size at the origin.</summary>
        public static readonly RectangleF Empty;

        /// <summary>The x of the left edge.</summary>
        public float X;
        /// <summary>The y of the top edge.</summary>
        public float Y;
        /// <summary>How wide it is.</summary>
        public float Width;
        /// <summary>How tall it is.</summary>
        public float Height;

        /// <summary>Creates a rectangle from its top left corner and its size.</summary>
        public RectangleF(float x, float y, float width, float height) {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        /// <summary>The x of the left edge.</summary>
        public readonly float Left => X;
        /// <summary>The y of the top edge.</summary>
        public readonly float Top => Y;
        /// <summary>The x of the right edge.</summary>
        public readonly float Right => X + Width;
        /// <summary>The y of the bottom edge.</summary>
        public readonly float Bottom => Y + Height;
        /// <summary>The top left corner.</summary>
        public readonly Vector2 Position => new(X, Y);
        /// <summary>The point in the middle.</summary>
        public readonly Vector2 Center => new(X + Width * 0.5f, Y + Height * 0.5f);

        /// <summary>The same rectangle with floating point coordinates.</summary>
        public static implicit operator RectangleF(Rectangle r) => new(r.X, r.Y, r.Width, r.Height);
    }

    /// <summary>A 2D transform. Vectors are rows, so the left side of a product applies first.</summary>
    public struct Matrix3x2 {
        /// <summary>How much of x goes to x.</summary>
        public float M11;
        /// <summary>How much of x goes to y.</summary>
        public float M12;
        /// <summary>How much of y goes to x.</summary>
        public float M21;
        /// <summary>How much of y goes to y.</summary>
        public float M22;
        /// <summary>The translation along x.</summary>
        public float M31;
        /// <summary>The translation along y.</summary>
        public float M32;

        /// <summary>Creates a transform from its values.</summary>
        public Matrix3x2(float m11, float m12, float m21, float m22, float m31, float m32) {
            M11 = m11;
            M12 = m12;
            M21 = m21;
            M22 = m22;
            M31 = m31;
            M32 = m32;
        }

        /// <summary>Scales both axes.</summary>
        public static Matrix3x2 CreateScale(float scale) => CreateScale(scale, scale);
        /// <summary>Scales each axis.</summary>
        public static Matrix3x2 CreateScale(Vector2 scale) => CreateScale(scale.X, scale.Y);
        /// <summary>Scales each axis.</summary>
        public static Matrix3x2 CreateScale(float xScale, float yScale) => new(xScale, 0f, 0f, yScale, 0f, 0f);
        /// <summary>Turns around the origin, in radians.</summary>
        public static Matrix3x2 CreateRotationZ(float radians) {
            (float sin, float cos) = MathF.SinCos(radians);
            return new(cos, sin, -sin, cos, 0f, 0f);
        }
        /// <summary>Moves.</summary>
        public static Matrix3x2 CreateTranslation(Vector2 vector) => CreateTranslation(vector.X, vector.Y);
        /// <summary>Moves.</summary>
        public static Matrix3x2 CreateTranslation(float x, float y) => new(1f, 0f, 0f, 1f, x, y);

        /// <summary>Applies the left transform, then the right one.</summary>
        public static Matrix3x2 operator *(Matrix3x2 a, Matrix3x2 b) => new(
            a.M11 * b.M11 + a.M12 * b.M21, a.M11 * b.M12 + a.M12 * b.M22,
            a.M21 * b.M11 + a.M22 * b.M21, a.M21 * b.M12 + a.M22 * b.M22,
            a.M31 * b.M11 + a.M32 * b.M21 + b.M31, a.M31 * b.M12 + a.M32 * b.M22 + b.M32);

        /// <summary>The same transform as a 4x4 matrix.</summary>
        public static implicit operator Matrix(Matrix3x2 m) => new(
            m.M11, m.M12, 0f, 0f,
            m.M21, m.M22, 0f, 0f,
            0f, 0f, 1f, 0f,
            m.M31, m.M32, 0f, 1f);
    }
}
#endif
