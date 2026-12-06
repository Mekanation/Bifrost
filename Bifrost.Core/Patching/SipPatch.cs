using System.Buffers.Binary;
using System.Text;

namespace Bifrost.Core.Patching
{
    /// <summary>
    /// Makes and applies patches between two versions of a .sip archive (the Calligraphy data, for example).
    /// A patch lists the entries that changed (as small edits), the entries that were added and the ones that were removed.
    /// Applying it to the unmodified archive gives an archive with the same contents as the modified one.
    /// Nothing in a patch is executed.
    /// </summary>
    public static class SipPatch
    {
        private const int Version = 1;
        private const int HashWindow = 8;
        private const int MinCopy = 16;
        private const int MaxIndexedBytes = 1024 * 1024;
        private const int MaxCandidates = 16;
        private const int MaxNameBytes = 1024;

        private static readonly byte[] Magic = [(byte)'S', (byte)'I', (byte)'P', (byte)'D'];

        private sealed class Entry
        {
            public ulong Id;
            public byte[] NameBytes;
            public string Name;
            public int ModTime, Offset, CompressedSize, Size;
            public byte[] NewData;      // stored (compressed) bytes that replace the original's
        }

        private sealed class Archive
        {
            public byte[] Data;
            public int DataStart;
            public List<Entry> Entries = new();
            public Dictionary<string, Entry> ByName = new(StringComparer.Ordinal);

            public byte[] Raw(Entry entry) => PatchData.DecodeLz4(Stored(entry), entry.Size);
            public ReadOnlySpan<byte> Stored(Entry entry) => Data.AsSpan(DataStart + entry.Offset, entry.CompressedSize);
        }

        private static InvalidDataException Bad(string what = "This is not a valid .sip archive.") => new(what);

        private static Archive Read(byte[] data)
        {
            if (data == null || data.Length < 12)
                throw Bad();

            int count = PatchData.ReadInt(data, 8);
            if (count < 0 || count > (data.Length - 12) / 28)
                throw Bad();

            Archive archive = new() { Data = data };
            int p = 12;

            for (int i = 0; i < count; i++)
            {
                if (p + 12 > data.Length)
                    throw Bad();

                Entry entry = new() { Id = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p)) };
                int nameLength = PatchData.ReadInt(data, p + 8);
                p += 12;

                if (nameLength < 0 || nameLength > MaxNameBytes || p + nameLength + 16 > data.Length)
                    throw Bad();

                entry.NameBytes = data.AsSpan(p, nameLength).ToArray();
                entry.Name = Encoding.UTF8.GetString(entry.NameBytes);
                p += nameLength;
                entry.ModTime = PatchData.ReadInt(data, p);
                entry.Offset = PatchData.ReadInt(data, p + 4);
                entry.CompressedSize = PatchData.ReadInt(data, p + 8);
                entry.Size = PatchData.ReadInt(data, p + 12);
                p += 16;

                if (archive.ByName.TryAdd(entry.Name, entry) == false)
                    throw Bad("The .sip archive lists the same entry twice.");

                archive.Entries.Add(entry);
            }

            archive.DataStart = p;
            long dataLength = data.Length - p;
            foreach (Entry entry in archive.Entries)
            {
                if (entry.Offset < 0 || entry.CompressedSize < 0 || entry.Size < 0 || (long)entry.Offset + entry.CompressedSize > dataLength)
                    throw Bad();
            }

            return archive;
        }

        // Writes an archive. The header (magic and version) comes from the source archive.
        private static byte[] Assemble(byte[] source, Archive sourceArchive, List<Entry> table, List<Entry> dataOrder)
        {
            static int StoredLength(Entry entry) => entry.NewData?.Length ?? entry.CompressedSize;

            Dictionary<Entry, int> offsets = new(table.Count);
            long position = 0;
            foreach (Entry entry in dataOrder)
            {
                offsets[entry] = checked((int)position);
                position += StoredLength(entry);
                if (position > int.MaxValue)
                    throw new InvalidDataException("The patched archive would be too large.");
            }

            using MemoryStream output = new();
            using BinaryWriter writer = new(output);
            writer.Write(source, 0, 8);
            writer.Write(table.Count);

            foreach (Entry entry in table)
            {
                writer.Write(entry.Id);
                writer.Write(entry.NameBytes.Length);
                writer.Write(entry.NameBytes);
                writer.Write(entry.ModTime);
                writer.Write(offsets[entry]);
                writer.Write(StoredLength(entry));
                writer.Write(entry.Size);
            }

            foreach (Entry entry in dataOrder)
            {
                if (entry.NewData != null)
                    writer.Write(entry.NewData);
                else
                    writer.Write(sourceArchive.Data, sourceArchive.DataStart + entry.Offset, entry.CompressedSize);
            }

            writer.Flush();
            return output.ToArray();
        }

        /// <summary>
        /// Compares an unmodified archive with a modified one and returns the patch that turns the first into the second.
        /// </summary>
        public static (byte[] Patch, int Changed, int Added, int Removed) Create(byte[] original, byte[] modified)
        {
            Archive a = Read(original);
            Archive b = Read(modified);

            using MemoryStream changes = new();
            using BinaryWriter changeWriter = new(changes);
            int changed = 0;
            List<Entry> added = new();
            List<Entry> removed = new();

            foreach (Entry m in b.Entries)
            {
                if (a.ByName.TryGetValue(m.Name, out Entry o) == false || o.Id != m.Id)
                {
                    added.Add(m);
                    continue;
                }

                // Same stored bytes means the same content, so most entries are never decoded
                if (o.Size == m.Size && a.Stored(o).SequenceEqual(b.Stored(m)))
                    continue;

                byte[] oldData = a.Raw(o);
                byte[] newData = b.Raw(m);
                if (oldData.AsSpan().SequenceEqual(newData))
                    continue;

                byte[] delta = MakeDelta(oldData, newData);
                changeWriter.Write(m.NameBytes.Length);
                changeWriter.Write(m.NameBytes);
                changeWriter.Write(newData.Length);
                changeWriter.Write(delta.Length);
                changeWriter.Write(delta);
                changed++;
            }

            foreach (Entry o in a.Entries)
            {
                if (b.ByName.TryGetValue(o.Name, out Entry m) == false || m.Id != o.Id)
                    removed.Add(o);
            }

            changeWriter.Flush();

            using MemoryStream patch = new();
            using BinaryWriter writer = new(patch);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(changed);
            writer.Write(changes.ToArray());

            writer.Write(added.Count);
            foreach (Entry entry in added)
            {
                byte[] data = b.Raw(entry);
                writer.Write(entry.Id);
                writer.Write(entry.NameBytes.Length);
                writer.Write(entry.NameBytes);
                writer.Write(entry.ModTime);
                writer.Write(data.Length);
                writer.Write(data);
            }

            writer.Write(removed.Count);
            foreach (Entry entry in removed)
            {
                writer.Write(entry.NameBytes.Length);
                writer.Write(entry.NameBytes);
            }

            writer.Flush();
            return (patch.ToArray(), changed, added.Count, removed.Count);
        }

        /// <summary>
        /// Applies a patch to the unmodified archive. Anything that does not fit is an error and nothing is returned.
        /// </summary>
        public static byte[] Apply(byte[] original, byte[] patch)
        {
            Archive a = Read(original);
            PatchReader reader = new(patch);

            if (reader.Bytes(4).SequenceEqual(Magic) == false || reader.Int() != Version)
                throw Bad("This launcher does not understand the .sip patch.");

            int changeCount = reader.Count();
            for (int c = 0; c < changeCount; c++)
            {
                string name = Encoding.UTF8.GetString(reader.Name());
                int size = reader.Int();
                int deltaLength = reader.Count();
                byte[] delta = reader.Bytes(deltaLength).ToArray();

                if (a.ByName.TryGetValue(name, out Entry entry) == false || entry.NewData != null)
                    throw Bad($"The patch does not fit this game file: {name}");

                byte[] result = PatchData.Apply(a.Raw(entry), delta);
                if (result.Length != size)
                    throw Bad($"Edit did not fit: {name}");

                entry.NewData = PatchData.StoreLz4(result);
                entry.Size = size;
            }

            int addCount = reader.Count();
            List<Entry> added = new(addCount);
            for (int c = 0; c < addCount; c++)
            {
                Entry entry = new() { Id = reader.ULong(), NameBytes = reader.Name() };
                entry.Name = Encoding.UTF8.GetString(entry.NameBytes);
                entry.ModTime = reader.Int();
                entry.Size = reader.Count();
                entry.NewData = PatchData.StoreLz4(reader.Bytes(entry.Size).ToArray());
                added.Add(entry);
            }

            int removeCount = reader.Count();
            HashSet<string> removed = new(StringComparer.Ordinal);
            for (int c = 0; c < removeCount; c++)
            {
                string name = Encoding.UTF8.GetString(reader.Name());
                if (a.ByName.ContainsKey(name) == false || removed.Add(name) == false)
                    throw Bad($"The patch does not fit this game file: {name}");
            }

            if (reader.AtEnd == false)
                throw Bad("The .sip patch has extra data.");

            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (Entry entry in a.Entries)
            {
                if (removed.Contains(entry.Name) == false)
                    names.Add(entry.Name);
            }

            foreach (Entry entry in added)
            {
                if (names.Add(entry.Name) == false)
                    throw Bad($"The patch adds something the game file already has: {entry.Name}");
            }

            List<Entry> kept = [.. a.Entries.Where(entry => removed.Contains(entry.Name) == false)];
            List<Entry> table = [.. kept, .. added];
            List<Entry> dataOrder = [.. kept.OrderBy(entry => entry.Offset), .. added];
            return Assemble(original, a, table, dataOrder);
        }

        /// <summary>
        /// True when both archives hold the same entries with the same contents (how they are compressed does not matter).
        /// </summary>
        public static bool SameContent(byte[] first, byte[] second)
        {
            Archive a = Read(first);
            Archive b = Read(second);
            if (a.Entries.Count != b.Entries.Count)
                return false;

            foreach (Entry x in a.Entries)
            {
                if (b.ByName.TryGetValue(x.Name, out Entry y) == false || x.Id != y.Id || x.Size != y.Size)
                    return false;

                if (a.Stored(x).SequenceEqual(b.Stored(y)))
                    continue;

                if (a.Raw(x).AsSpan().SequenceEqual(b.Raw(y)) == false)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// For tests: makes a changed copy of an archive (edits some entries, removes some, adds one).
        /// </summary>
        public static byte[] MakeTestArchive(byte[] original)
        {
            Archive a = Read(original);
            List<Entry> table = new();
            int index = 0;

            foreach (Entry entry in a.Entries)
            {
                index++;
                if (index % 2500 == 7)
                    continue;

                byte[] data = a.Raw(entry);
                if (index % 2000 == 3 && data.Length > 10)
                {
                    int third = data.Length / 3;
                    byte[] edited = new byte[data.Length + 4];
                    Array.Copy(data, 0, edited, 0, third);
                    Encoding.ASCII.GetBytes("EDIT").CopyTo(edited, third);
                    Array.Copy(data, third, edited, third + 4, data.Length - third);
                    data = edited;
                }

                table.Add(new() { Id = entry.Id, Name = entry.Name, NameBytes = entry.NameBytes, ModTime = entry.ModTime, Size = data.Length, NewData = PatchData.StoreLz4(data) });
            }

            byte[] name = Encoding.UTF8.GetBytes("Calligraphy/Test/NewThing.prototype");
            byte[] added = Encoding.ASCII.GetBytes("hello new");
            table.Add(new() { Id = 123456789UL, Name = Encoding.UTF8.GetString(name), NameBytes = name, ModTime = 1, Size = added.Length, NewData = PatchData.StoreLz4(added) });

            return Assemble(original, a, table, table);
        }

        // Edit instructions in the format PatchData.Apply understands: copy from the original, or new bytes
        internal static byte[] MakeDelta(byte[] source, byte[] target)
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);

            int limit = Math.Min(source.Length, target.Length);
            int prefix = 0;
            while (prefix < limit && source[prefix] == target[prefix])
                prefix++;

            int suffix = 0;
            while (suffix < limit - prefix && source[source.Length - 1 - suffix] == target[target.Length - 1 - suffix])
                suffix++;

            int end = target.Length - suffix;

            if (prefix > 0)
                WriteCopy(writer, 0, prefix);

            Dictionary<ulong, List<int>> index = null;
            if (prefix < end && source.Length <= MaxIndexedBytes && source.Length >= HashWindow)
            {
                index = new();
                for (int i = 0; i + HashWindow <= source.Length; i++)
                {
                    ulong key = BinaryPrimitives.ReadUInt64LittleEndian(source.AsSpan(i));
                    if (index.TryGetValue(key, out List<int> list) == false)
                        index[key] = list = new();

                    if (list.Count < MaxCandidates)
                        list.Add(i);
                }
            }

            int position = prefix;
            int literalStart = prefix;
            int lastEnd = prefix;

            while (position < end)
            {
                int bestSource = -1, bestLength = 0;

                void Try(int candidate)
                {
                    int n = 0;
                    while (position + n < end && candidate + n < source.Length && source[candidate + n] == target[position + n])
                        n++;

                    if (n > bestLength)
                    {
                        bestLength = n;
                        bestSource = candidate;
                    }
                }

                // Carrying on from the previous match is the common case
                Try(lastEnd);

                if (index != null && position + HashWindow <= target.Length &&
                    index.TryGetValue(BinaryPrimitives.ReadUInt64LittleEndian(target.AsSpan(position)), out List<int> candidates))
                {
                    foreach (int candidate in candidates)
                        Try(candidate);
                }

                if (bestLength >= MinCopy)
                {
                    WriteLiteral(writer, target, literalStart, position - literalStart);
                    WriteCopy(writer, bestSource, bestLength);
                    position += bestLength;
                    literalStart = position;
                    lastEnd = bestSource + bestLength;
                }
                else
                {
                    position++;
                }
            }

            WriteLiteral(writer, target, literalStart, end - literalStart);

            if (suffix > 0)
                WriteCopy(writer, source.Length - suffix, suffix);

            writer.Flush();
            return stream.ToArray();
        }

        private static void WriteCopy(BinaryWriter writer, int offset, int length)
        {
            writer.Write((byte)0);
            writer.Write(offset);
            writer.Write(length);
        }

        private static void WriteLiteral(BinaryWriter writer, byte[] data, int start, int length)
        {
            if (length <= 0)
                return;

            writer.Write((byte)1);
            writer.Write(length);
            writer.Write(data, start, length);
        }

        private sealed class PatchReader(byte[] data)
        {
            private int _position;

            public bool AtEnd => _position == data.Length;

            public int Int()
            {
                if (_position + 4 > data.Length)
                    throw Bad("The .sip patch is cut short.");

                int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(_position));
                _position += 4;
                return value;
            }

            public int Count()
            {
                int value = Int();
                if (value < 0 || value > data.Length)
                    throw Bad("The .sip patch is damaged.");

                return value;
            }

            public ulong ULong()
            {
                if (_position + 8 > data.Length)
                    throw Bad("The .sip patch is cut short.");

                ulong value = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(_position));
                _position += 8;
                return value;
            }

            public ReadOnlySpan<byte> Bytes(int length)
            {
                if (length < 0 || _position + length > data.Length)
                    throw Bad("The .sip patch is cut short.");

                ReadOnlySpan<byte> span = data.AsSpan(_position, length);
                _position += length;
                return span;
            }

            public byte[] Name()
            {
                int length = Int();
                if (length < 0 || length > MaxNameBytes)
                    throw Bad("The .sip patch is damaged.");

                return Bytes(length).ToArray();
            }
        }
    }
}
