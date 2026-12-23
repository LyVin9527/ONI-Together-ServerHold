#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Is a .sav whole? A write that failed half way (disk full, a crash, a copy of a file still being written) leaves the
    /// header, the KSerialization directory or the zlib body cut off; the body carries an Adler-32 of its content. The
    /// colony itself is not parsed, so a file can pass and still be refused by the game. Reads the file once and
    /// inflates through one small buffer.
    /// </summary>
    public static class SaveFileVerifier
    {
        private const int FixedHeaderBytes = 16; // build version, header size, header version, compression
        private const int MaxHeaderBytes = 16 * 1024 * 1024;
        private const int BufferBytes = 64 * 1024;

        public static bool VerifySaveFile(string? path, out string error)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    error = "file not found";
                    return false;
                }
                using var fs = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes);
                return VerifySaveStream(fs, out error);
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        public static bool VerifySaveBytes(byte[]? data, out string error)
        {
            if (data == null)
            {
                error = "no data";
                return false;
            }
            using var ms = new MemoryStream(data, writable: false);
            return VerifySaveStream(ms, out error);
        }

        /// <summary>The whole stream is one save. Never throws for damaged content.</summary>
        public static bool VerifySaveStream(Stream stream, out string error)
        {
            try
            {
                error = Check(stream);
                return error.Length == 0;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        private static string Check(Stream s)
        {
            long length = s.Length;
            if (length <= FixedHeaderBytes)
                return $"only {length} bytes";

            using var r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
            r.ReadUInt32();
            int headerSize = r.ReadInt32();
            r.ReadUInt32();
            int compression = r.ReadInt32();
            if (headerSize <= 0 || headerSize > MaxHeaderBytes || FixedHeaderBytes + (long)headerSize >= length)
                return $"header of {headerSize} bytes in a file of {length}";
            s.Position = FixedHeaderBytes + (long)headerSize;

            SingleWorldSaveSplicer.ReadKSerializationDirectory(r); // throws when it is cut off or not a directory
            long bodyStart = s.Position;
            long bodyLength = length - bodyStart;
            if (bodyLength <= 0)
                return "no colony data after the header";
            if (compression != 0)
                return CheckZlibBody(s, bodyStart, bodyLength);

            // U60 SaveLoader.Save(BinaryWriter) starts with WriteKleiString("world").
            // A damaged compression flag must not let a zlib body bypass all checks.
            if (bodyLength < 9 + SimSaveSection.HeaderSize + 16 || r.ReadInt32() != 5 ||
                Encoding.UTF8.GetString(r.ReadBytes(5)) != "world")
                return "invalid uncompressed colony header";
            return string.Empty; // Raw saves have no checksum.
        }

        private static string CheckZlibBody(Stream s, long start, long length)
        {
            if (length < 7) // 2 header bytes, some deflate data, 4 checksum bytes
                return $"zlib body of {length} bytes";
            s.Position = start;
            int cmf = s.ReadByte();
            int flg = s.ReadByte();
            if ((cmf & 0x0F) != 8 || ((cmf << 8) + flg) % 31 != 0)
                return $"no zlib header (0x{cmf:X2} 0x{flg:X2})";
            int zlibHeader = (flg & 0x20) != 0 ? 6 : 2;

            s.Position = start + length - 4;
            uint expected = 0;
            for (int i = 0; i < 4; i++)
                expected = (expected << 8) | (uint)(s.ReadByte() & 0xFF);

            s.Position = start + zlibHeader;
            var buffer = new byte[BufferBytes];
            uint a = 1, b = 0;
            long total = 0;
            using (var inflate = new DeflateStream(s, CompressionMode.Decompress, leaveOpen: true))
            {
                int read;
                while ((read = inflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    AppendAdler32(ref a, ref b, buffer, read);
                    total += read;
                }
            }
            if (total == 0)
                return "empty zlib body";
            uint actual = (b << 16) | a;
            return actual == expected ? string.Empty : $"checksum 0x{actual:X8} instead of 0x{expected:X8} after {total} bytes";
        }

        /// <summary>RFC 1950 Adler-32 in blocks: 5552 bytes is the most that cannot overflow 32 bits before the modulo.</summary>
        private static void AppendAdler32(ref uint a, ref uint b, byte[] data, int count)
        {
            const uint Mod = 65521;
            uint x = a, y = b;
            int i = 0;
            while (i < count)
            {
                int end = Math.Min(i + 5552, count);
                for (; i < end; i++)
                {
                    x += data[i];
                    y += x;
                }
                x %= Mod;
                y %= Mod;
            }
            a = x;
            b = y;
        }
    }
}
