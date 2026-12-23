using System;
using System.Buffers.Binary;

namespace Apos.Shapes {
    // Checks that what stb_truetype reads out of a font lies inside the file, since stb follows
    // every offset without checking it. Extents are held against the end of the file rather than
    // the length a table claims, which some fonts that work everywhere get wrong.
    internal static class FontFile {
        // Zeros kept after the file. A glyph's points and flags are counted in 16 bits, so one
        // with damaged counts reads less than this past its start.
        internal const int Slack = 512 * 1024;

        internal static bool IsReadable(ReadOnlySpan<byte> f) {
            if (f.Length < 12) return false;
            uint tag = U32(f, 0);
            if (tag != 0x00010000 && tag != 0x74727565 && tag != 0x4F54544F) return false; // 1.0, "true", "OTTO"
            if (12L + U16(f, 4) * 16L > f.Length) return false;

            int head = Table(f, "head"u8), hhea = Table(f, "hhea"u8), hmtx = Table(f, "hmtx"u8), maxp = Table(f, "maxp"u8);
            if (!Fits(f, head, 54) || !Fits(f, hhea, 36) || !Fits(f, maxp, 6)) return false;
            int glyphs = U16(f, maxp + 4);
            int metrics = U16(f, hhea + 34);
            if (metrics == 0 || !Fits(f, hmtx, metrics * 4L + Math.Max(0, glyphs - metrics) * 2L)) return false;
            if (!CharacterMapFits(f, Table(f, "cmap"u8))) return false;
            foreach (int optional in stackalloc[] { Table(f, "kern"u8), Table(f, "GPOS"u8), Table(f, "CFF "u8) }) {
                if (optional >= 0 && !Fits(f, optional, 4)) return false;
            }

            int glyf = Table(f, "glyf"u8);
            return glyf < 0 || GlyphsFit(f, glyf, Table(f, "loca"u8), glyphs, U16(f, head + 50));
        }

        // Where a table starts, or -1 when the file has none by that name. An offset no int holds
        // comes back as one no file reaches.
        internal static int Table(ReadOnlySpan<byte> f, ReadOnlySpan<byte> tag) {
            int count = U16(f, 4);
            for (int i = 0; i < count; i++) {
                int at = 12 + i * 16;
                if (f.Slice(at, 4).SequenceEqual(tag)) return (int)Math.Min(U32(f, at + 8), int.MaxValue);
            }
            return -1;
        }

        private static bool CharacterMapFits(ReadOnlySpan<byte> f, int cmap) {
            if (!Fits(f, cmap, 4)) return false;
            int count = U16(f, cmap + 2);
            if (!Fits(f, cmap, 4 + count * 8L)) return false;
            for (int i = 0; i < count; i++) {
                long at = cmap + (long)U32(f, cmap + 8 + i * 8);
                if (at + 2 > f.Length) return false;
                // How far stb reads, in the formats it reads. The lengths written in the file can't
                // be used, since the 16 bit ones overflow in fonts with a lot of characters.
                int format = U16(f, (int)at);
                if (format is not (0 or 4 or 6 or 12 or 13)) continue;
                if (at + 16 > f.Length) return false;
                long length = format switch {
                    0 => 262,
                    4 => 16 + U16(f, (int)at + 6) * 4L,
                    6 => 10 + U16(f, (int)at + 8) * 2L,
                    _ => 16 + U32(f, (int)at + 12) * 12L,
                };
                if (at + length > f.Length) return false;
            }
            return true;
        }

        private static bool GlyphsFit(ReadOnlySpan<byte> f, int glyf, int loca, int glyphs, int format) {
            int size = format == 0 ? 2 : 4;
            if (!Fits(f, loca, (glyphs + 1L) * size)) return false;
            long Offset(ReadOnlySpan<byte> file, int i) => size == 2 ? U16(file, loca + i * 2) * 2L : U32(file, loca + i * 4);
            long start = Offset(f, 0);
            for (int i = 0; i < glyphs; i++) {
                long end = Offset(f, i + 1);
                // An empty glyph never gets read, and any other starts with a 10 byte header.
                if (start != end && glyf + start + 10 > f.Length) return false;
                start = end;
            }
            return true;
        }

        private static bool Fits(ReadOnlySpan<byte> f, int at, long length) => at >= 0 && at + length <= f.Length;
        private static int U16(ReadOnlySpan<byte> f, int at) => BinaryPrimitives.ReadUInt16BigEndian(f[at..]);
        private static uint U32(ReadOnlySpan<byte> f, int at) => BinaryPrimitives.ReadUInt32BigEndian(f[at..]);
    }
}
