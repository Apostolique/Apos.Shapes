using System;

namespace Apos.Shapes {
    // Two integers in one float, laid out the way the shader's Unpack11 reads them back: the high
    // one times 4096, then the low one 1024 up inside its slot. Interpolation can hand the value
    // back a little off, and that room keeps it from carrying into the high one, which comes
    // back exact. The low one can come back off by a bit, so anything that has to be exact,
    // like whether a code is there at all, rides in the high one. A high one under 4096 keeps
    // the value an exact integer in a float.
    internal static class PackedPair {
        internal static float Pack(float hi, float lo) {
            return hi * 4096f + lo + 1024f;
        }
        // Two [0, 1] values as 11 bit integers, like the vertex shader's Pack11 does for colors.
        internal static float Pack11(float a, float b) {
            return Pack(MathF.Floor(Math.Clamp(a, 0f, 1f) * 2047f + 0.5f), MathF.Floor(Math.Clamp(b, 0f, 1f) * 2047f + 0.5f));
        }
    }
}
