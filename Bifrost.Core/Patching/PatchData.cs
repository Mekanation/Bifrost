using System.Buffers.Binary;
using System.Text;

namespace Bifrost.Core.Patching
{
    /// <summary>
    /// Applies edit instructions to the player's own files. Nothing here executes downloaded content.
    /// </summary>
    internal static class PatchData
    {
        private const int MaxOutput = 256 * 1024 * 1024;

        // Records: 0, i32 offset, i32 length (copy from source) | 1, i32 length, bytes (new data)
        public static byte[] Apply(ReadOnlySpan<byte> source, ReadOnlySpan<byte> delta)
        {
            using MemoryStream output = new();
            int i = 0;
            while (i < delta.Length)
            {
                byte type = delta[i++];
                if (type == 0)
                {
                    int offset = ReadInt(delta, i);
                    int length = ReadInt(delta, i + 4);
                    i += 8;
                    output.Write(source.Slice(offset, length));
                }
                else if (type == 1)
                {
                    int length = ReadInt(delta, i);
                    i += 4;
                    output.Write(delta.Slice(i, length));
                    i += length;
                }
                else
                {
                    throw new InvalidDataException("Unknown patch record.");
                }

                if (output.Length > MaxOutput)
                    throw new InvalidDataException("Patch output is too large.");
            }

            return output.ToArray();
        }

        private sealed class Entry
        {
            public ulong Id;
            public byte[] Name;
            public int ModTime, Offset, CompressedSize, Size;
            public byte[] Replacement;
        }

        // Rebuilds a .sip archive, replacing only the entries listed in the edits.
        public static byte[] ApplyPak(byte[] pak, byte[] edits)
        {
            int count = ReadInt(pak, 8);
            int p = 12;
            List<Entry> entries = new(count);
            Dictionary<string, Entry> byName = new(count, StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                Entry entry = new() { Id = BinaryPrimitives.ReadUInt64LittleEndian(pak.AsSpan(p)) };
                int nameLength = ReadInt(pak, p + 8);
                p += 12;
                entry.Name = pak.AsSpan(p, nameLength).ToArray();
                p += nameLength;
                entry.ModTime = ReadInt(pak, p);
                entry.Offset = ReadInt(pak, p + 4);
                entry.CompressedSize = ReadInt(pak, p + 8);
                entry.Size = ReadInt(pak, p + 12);
                p += 16;
                entries.Add(entry);
                byName[Encoding.UTF8.GetString(entry.Name)] = entry;
            }

            int dataStart = p;
            int q = 4;
            int changes = ReadInt(edits, 0);

            for (int c = 0; c < changes; c++)
            {
                int nameLength = ReadInt(edits, q);
                q += 4;
                string name = Encoding.UTF8.GetString(edits, q, nameLength);
                q += nameLength;
                int size = ReadInt(edits, q);
                int deltaLength = ReadInt(edits, q + 4);
                q += 8;

                Entry entry = byName[name];
                byte[] original = DecodeLz4(pak.AsSpan(dataStart + entry.Offset, entry.CompressedSize), entry.Size);
                byte[] result = Apply(original, edits.AsSpan(q, deltaLength));
                q += deltaLength;

                if (result.Length != size)
                    throw new InvalidDataException($"Edit did not fit: {name}");

                entry.Replacement = StoreLz4(result);
                entry.Size = size;
            }

            // Data keeps its original order; the table keeps its original order
            List<Entry> dataOrder = [.. entries.OrderBy(entry => entry.Offset)];
            Dictionary<Entry, int> newOffsets = new(count);
            int position = 0;
            foreach (Entry entry in dataOrder)
            {
                newOffsets[entry] = position;
                position += entry.Replacement?.Length ?? entry.CompressedSize;
            }

            using MemoryStream output = new(dataStart + position);
            using BinaryWriter writer = new(output);
            writer.Write(pak, 0, 12);

            foreach (Entry entry in entries)
            {
                writer.Write(entry.Id);
                writer.Write(entry.Name.Length);
                writer.Write(entry.Name);
                writer.Write(entry.ModTime);
                writer.Write(newOffsets[entry]);
                writer.Write(entry.Replacement?.Length ?? entry.CompressedSize);
                writer.Write(entry.Size);
            }

            foreach (Entry entry in dataOrder)
            {
                if (entry.Replacement != null)
                    writer.Write(entry.Replacement);
                else
                    writer.Write(pak, dataStart + entry.Offset, entry.CompressedSize);
            }

            writer.Flush();
            return output.ToArray();
        }

        internal static int ReadInt(ReadOnlySpan<byte> data, int offset)
        {
            return BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        }

        internal static byte[] DecodeLz4(ReadOnlySpan<byte> source, int size)
        {
            byte[] output = new byte[size];
            int i = 0, p = 0;

            while (i < source.Length)
            {
                int token = source[i++];
                int literals = token >> 4;
                if (literals == 15)
                {
                    int b;
                    do { b = source[i++]; literals += b; } while (b == 255);
                }

                source.Slice(i, literals).CopyTo(output.AsSpan(p));
                i += literals;
                p += literals;
                if (i >= source.Length)
                    break;

                int offset = source[i] | (source[i + 1] << 8);
                i += 2;
                int match = token & 15;
                if (match == 15)
                {
                    int b;
                    do { b = source[i++]; match += b; } while (b == 255);
                }
                match += 4;

                for (int k = 0; k < match; k++, p++)
                    output[p] = output[p - offset];
            }

            if (p != size)
                throw new InvalidDataException("Bad data in the game archive.");

            return output;
        }

        internal static byte[] StoreLz4(byte[] data)     // an LZ4 block made of literals only
        {
            using MemoryStream output = new();
            int length = data.Length;
            output.WriteByte((byte)(Math.Min(length, 15) << 4));

            if (length >= 15)
            {
                int remaining = length - 15;
                while (remaining >= 255)
                {
                    output.WriteByte(255);
                    remaining -= 255;
                }
                output.WriteByte((byte)remaining);
            }

            output.Write(data, 0, length);
            return output.ToArray();
        }
    }
}
