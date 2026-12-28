using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Minimal reader and writer for the OLE2 / Compound File Binary format (MS-CFB) - the container
    /// a password-protected Office file is stored in: an encrypted .xlsx/.xlsm/.docx is a CFB holding
    /// "EncryptionInfo" + "EncryptedPackage", and a legacy .xls is a CFB holding a "Workbook" stream.
    /// Added 2026-12-15 for password removal (see OfficeDecryptor). Pure BCL, no dependency.
    ///
    /// The reader loads the whole file into memory (Office files of a few MB). The writer always
    /// produces a version-3 file (512-byte sectors) with a proper mini stream and a balanced,
    /// correctly coloured directory tree.
    /// </summary>
    internal sealed class CompoundFile
    {
        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSect = 0xFFFFFFFF;
        private const uint FatSect = 0xFFFFFFFD;
        private const uint DifSect = 0xFFFFFFFC;
        private const uint NoStream = 0xFFFFFFFF;

        private static readonly byte[] Magic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        internal sealed class Entry
        {
            public string Name;
            public byte Type;              // 1 storage, 2 stream, 5 root
            public uint Left = NoStream, Right = NoStream, Child = NoStream;
            public uint StartSector;
            public long Size;
            public byte[] Clsid = new byte[16];
            public readonly List<Entry> Children = new List<Entry>();

            public bool IsStorage { get { return Type == 1 || Type == 5; } }
            public bool IsStream { get { return Type == 2; } }
        }

        private byte[] _data;
        private int _sectorSize;
        private uint _miniCutoff;
        private List<uint> _fat;
        private List<uint> _miniFat;
        private byte[] _miniStream;
        private List<Entry> _entries;

        public Entry Root { get; private set; }

        public static bool HasSignature(byte[] head)
        {
            if (head == null || head.Length < 8) return false;
            for (int i = 0; i < 8; i++) if (head[i] != Magic[i]) return false;
            return true;
        }

        public static bool FileHasSignature(string path)
        {
            try
            {
                byte[] head = new byte[8];
                using (FileStream fs = new FileStream(LongPath.ToLongPathSafe(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Read(head, 0, 8) != 8) return false;
                }
                return HasSignature(head);
            }
            catch { return false; }
        }

        public static CompoundFile Open(byte[] data)
        {
            CompoundFile cf = new CompoundFile();
            cf.Load(data);
            return cf;
        }

        /// <summary>A direct child of the root (or of <paramref name="parent"/>), name compared case-insensitively.</summary>
        public Entry Find(string name, Entry parent = null)
        {
            Entry p = parent ?? Root;
            return p.Children.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        public byte[] ReadStream(Entry e)
        {
            if (e == null || !e.IsStream) return null;
            if (e.Size == 0) return new byte[0];

            if (e.Size < _miniCutoff)
            {
                byte[] buf = new byte[e.Size];
                int pos = 0;
                uint sector = e.StartSector;
                int guard = 0;
                while (sector != EndOfChain && pos < buf.Length)
                {
                    if (sector >= _miniFat.Count || ++guard > _miniFat.Count + 1)
                        throw new InvalidDataException("corrupt mini FAT chain");
                    int off = (int)sector * 64;
                    int n = Math.Min(64, buf.Length - pos);
                    if (off + n > _miniStream.Length) throw new InvalidDataException("mini stream too short");
                    Buffer.BlockCopy(_miniStream, off, buf, pos, n);
                    pos += n;
                    sector = _miniFat[(int)sector];
                }
                return buf;
            }

            byte[] all = ReadChain(e.StartSector, e.Size);
            return all;
        }

        private void Load(byte[] data)
        {
            if (!HasSignature(data) || data.Length < 512)
                throw new InvalidDataException("not a compound file");

            _data = data;
            int shift = BitConverter.ToUInt16(data, 0x1E);
            if (shift != 9 && shift != 12) throw new InvalidDataException("unsupported sector size");
            _sectorSize = 1 << shift;
            _miniCutoff = BitConverter.ToUInt32(data, 0x38);
            if (_miniCutoff == 0) _miniCutoff = 4096;

            uint fatCount = BitConverter.ToUInt32(data, 0x2C);
            uint firstDir = BitConverter.ToUInt32(data, 0x30);
            uint firstMiniFat = BitConverter.ToUInt32(data, 0x3C);
            uint miniFatCount = BitConverter.ToUInt32(data, 0x40);
            uint firstDifat = BitConverter.ToUInt32(data, 0x44);
            uint difatCount = BitConverter.ToUInt32(data, 0x48);

            // DIFAT: 109 entries in the header, the rest in a chain of DIFAT sectors.
            List<uint> fatSectors = new List<uint>();
            for (int i = 0; i < 109; i++)
            {
                uint s = BitConverter.ToUInt32(data, 0x4C + i * 4);
                if (s != FreeSect && s != EndOfChain) fatSectors.Add(s);
            }

            uint d = firstDifat;
            int perDifat = _sectorSize / 4 - 1;
            for (uint k = 0; k < difatCount && d != EndOfChain && d != FreeSect; k++)
            {
                int off = SectorOffset(d);
                for (int i = 0; i < perDifat; i++)
                {
                    uint s = BitConverter.ToUInt32(data, off + i * 4);
                    if (s != FreeSect && s != EndOfChain) fatSectors.Add(s);
                }
                d = BitConverter.ToUInt32(data, off + perDifat * 4);
            }

            if (fatSectors.Count > fatCount && fatCount > 0)
                fatSectors = fatSectors.Take((int)fatCount).ToList();

            _fat = new List<uint>(fatSectors.Count * (_sectorSize / 4));
            foreach (uint s in fatSectors)
            {
                int off = SectorOffset(s);
                for (int i = 0; i < _sectorSize / 4; i++)
                    _fat.Add(off + i * 4 + 4 <= data.Length ? BitConverter.ToUInt32(data, off + i * 4) : FreeSect);
            }

            // Directory.
            byte[] dir = ReadChain(firstDir, -1);
            _entries = new List<Entry>();
            for (int off = 0; off + 128 <= dir.Length; off += 128)
            {
                Entry e = new Entry();
                int nameLen = BitConverter.ToUInt16(dir, off + 64);
                nameLen = Math.Max(0, Math.Min(64, nameLen) - 2);
                e.Name = Encoding.Unicode.GetString(dir, off, nameLen);
                e.Type = dir[off + 66];
                e.Left = BitConverter.ToUInt32(dir, off + 68);
                e.Right = BitConverter.ToUInt32(dir, off + 72);
                e.Child = BitConverter.ToUInt32(dir, off + 76);
                Buffer.BlockCopy(dir, off + 80, e.Clsid, 0, 16);
                e.StartSector = BitConverter.ToUInt32(dir, off + 116);
                e.Size = _sectorSize == 512
                    ? BitConverter.ToUInt32(dir, off + 120)
                    : (long)BitConverter.ToUInt64(dir, off + 120);
                _entries.Add(e);
            }

            if (_entries.Count == 0 || _entries[0].Type != 5)
                throw new InvalidDataException("no root entry");

            Root = _entries[0];

            // Mini stream + mini FAT.
            _miniStream = Root.Size > 0 ? ReadChain(Root.StartSector, Root.Size) : new byte[0];
            _miniFat = new List<uint>();
            if (miniFatCount > 0 && firstMiniFat != EndOfChain)
            {
                byte[] mf = ReadChain(firstMiniFat, -1);
                for (int i = 0; i + 4 <= mf.Length; i += 4)
                    _miniFat.Add(BitConverter.ToUInt32(mf, i));
            }

            HashSet<uint> seen = new HashSet<uint>();
            BuildChildren(Root, seen);
        }

        private void BuildChildren(Entry storage, HashSet<uint> seen)
        {
            if (storage.Child == NoStream) return;
            Stack<uint> stack = new Stack<uint>();
            stack.Push(storage.Child);
            while (stack.Count > 0)
            {
                uint id = stack.Pop();
                if (id == NoStream || id >= _entries.Count || !seen.Add(id)) continue;
                Entry e = _entries[(int)id];
                storage.Children.Add(e);
                stack.Push(e.Left);
                stack.Push(e.Right);
                if (e.IsStorage) BuildChildren(e, seen);
            }
        }

        private int SectorOffset(uint sector)
        {
            long off = ((long)sector + 1) * _sectorSize;
            if (off < 0 || off > _data.Length) throw new InvalidDataException("sector out of range");
            return (int)off;
        }

        private byte[] ReadChain(uint start, long size)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                uint s = start;
                int guard = 0;
                while (s != EndOfChain && s != FreeSect)
                {
                    if (s >= _fat.Count || ++guard > _fat.Count + 1)
                        throw new InvalidDataException("corrupt FAT chain");
                    int off = SectorOffset(s);
                    int n = Math.Min(_sectorSize, _data.Length - off);
                    ms.Write(_data, off, n);
                    if (size >= 0 && ms.Length >= size) break;
                    s = _fat[(int)s];
                }
                byte[] all = ms.ToArray();
                if (size >= 0 && all.Length > size)
                {
                    byte[] cut = new byte[size];
                    Buffer.BlockCopy(all, 0, cut, 0, (int)size);
                    return cut;
                }
                if (size >= 0 && all.Length < size)
                    throw new InvalidDataException("stream shorter than its declared size");
                return all;
            }
        }

        // ------------------------------------------------------------------------------------
        // Writer
        // ------------------------------------------------------------------------------------

        internal sealed class Node
        {
            public string Name;
            public bool IsStorage;
            public byte[] Data;
            public byte[] Clsid;
            public List<Node> Children = new List<Node>();
        }

        /// <summary>Copies every storage and stream of this file into a writable tree.</summary>
        public Node ToNodeTree()
        {
            return ToNode(Root);
        }

        private Node ToNode(Entry e)
        {
            Node n = new Node { Name = e.Name, IsStorage = e.IsStorage, Clsid = (byte[])e.Clsid.Clone() };
            if (e.IsStorage)
                foreach (Entry c in e.Children) n.Children.Add(ToNode(c));
            else
                n.Data = ReadStream(e);
            return n;
        }

        private static int CompareNames(string a, string b)
        {
            if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
            return string.CompareOrdinal(a.ToUpperInvariant(), b.ToUpperInvariant());
        }

        private sealed class DirRec
        {
            public Node Node;
            public byte Type;
            public uint Left = NoStream, Right = NoStream, Child = NoStream;
            public byte Color = 1;      // 1 black, 0 red
            public uint Start = EndOfChain;
            public long Size;
        }

        public static byte[] Write(Node root)
        {
            const int SS = 512;
            List<DirRec> recs = new List<DirRec>();
            recs.Add(new DirRec { Node = root, Type = 5 });

            // Assign directory indices and build each storage's balanced child tree.
            Queue<int> pending = new Queue<int>();
            pending.Enqueue(0);
            while (pending.Count > 0)
            {
                int idx = pending.Dequeue();
                DirRec parent = recs[idx];
                if (!parent.Node.IsStorage || parent.Node.Children.Count == 0) continue;

                List<Node> kids = parent.Node.Children.ToList();
                kids.Sort((x, y) => CompareNames(x.Name, y.Name));

                int baseIndex = recs.Count;
                foreach (Node k in kids)
                {
                    recs.Add(new DirRec { Node = k, Type = (byte)(k.IsStorage ? 1 : 2) });
                    if (k.IsStorage) pending.Enqueue(recs.Count - 1);
                }

                int[] depth = new int[kids.Count];
                parent.Child = (uint)(baseIndex + BuildBalanced(recs, baseIndex, 0, kids.Count - 1, 0, depth));
                int maxDepth = depth.Length == 0 ? 0 : depth.Max();
                bool perfect = kids.Count == (1 << (maxDepth + 1)) - 1;
                for (int i = 0; i < kids.Count; i++)
                    recs[baseIndex + i].Color = (byte)(!perfect && maxDepth > 0 && depth[i] == maxDepth ? 0 : 1);
            }

            // Streams: small ones into the mini stream, the rest into regular sectors.
            MemoryStream mini = new MemoryStream();
            List<uint> miniFat = new List<uint>();
            List<DirRec> big = new List<DirRec>();
            foreach (DirRec r in recs)
            {
                if (r.Type != 2) continue;
                byte[] d = r.Node.Data ?? new byte[0];
                r.Size = d.Length;
                if (d.Length == 0) { r.Start = EndOfChain; continue; }
                if (d.Length < 4096)
                {
                    int first = miniFat.Count;
                    int count = (d.Length + 63) / 64;
                    for (int i = 0; i < count; i++)
                        miniFat.Add(i == count - 1 ? EndOfChain : (uint)(first + i + 1));
                    mini.Write(d, 0, d.Length);
                    int pad = count * 64 - d.Length;
                    if (pad > 0) mini.Write(new byte[pad], 0, pad);
                    r.Start = (uint)first;
                }
                else
                {
                    big.Add(r);
                }
            }

            byte[] miniBytes = mini.ToArray();
            int dirSectors = (recs.Count + 3) / 4;
            int miniFatSectors = (miniFat.Count + 127) / 128;
            int miniStreamSectors = (miniBytes.Length + SS - 1) / SS;
            int bigSectors = big.Sum(r => (int)((r.Size + SS - 1) / SS));
            int n = dirSectors + miniFatSectors + miniStreamSectors + bigSectors;

            int f = 1, dif = 0;
            while (true)
            {
                dif = f > 109 ? (f - 109 + 126) / 127 : 0;
                if ((long)f * 128 >= n + f + dif) break;
                f++;
            }

            uint total = (uint)(f + dif + n);
            uint[] fat = new uint[f * 128];
            for (int i = 0; i < fat.Length; i++) fat[i] = FreeSect;

            uint next = 0;
            uint[] fatSecs = new uint[f];
            for (int i = 0; i < f; i++) { fatSecs[i] = next; fat[next++] = FatSect; }
            uint[] difSecs = new uint[dif];
            for (int i = 0; i < dif; i++) { difSecs[i] = next; fat[next++] = DifSect; }

            Func<int, uint> chain = count =>
            {
                if (count == 0) return EndOfChain;
                uint start = next;
                for (int i = 0; i < count; i++)
                {
                    fat[next] = i == count - 1 ? EndOfChain : next + 1;
                    next++;
                }
                return start;
            };

            uint dirStart = chain(dirSectors);
            uint miniFatStart = chain(miniFatSectors);
            uint miniStreamStart = chain(miniStreamSectors);
            foreach (DirRec r in big) r.Start = chain((int)((r.Size + SS - 1) / SS));

            recs[0].Start = miniBytes.Length > 0 ? miniStreamStart : EndOfChain;
            recs[0].Size = miniBytes.Length;

            byte[] output = new byte[(total + 1) * SS];

            // Header.
            Buffer.BlockCopy(Magic, 0, output, 0, 8);
            PutU16(output, 0x18, 0x003E);
            PutU16(output, 0x1A, 0x0003);
            PutU16(output, 0x1C, 0xFFFE);
            PutU16(output, 0x1E, 9);
            PutU16(output, 0x20, 6);
            PutU32(output, 0x2C, (uint)f);
            PutU32(output, 0x30, dirStart);
            PutU32(output, 0x38, 4096);
            PutU32(output, 0x3C, miniFatSectors > 0 ? miniFatStart : EndOfChain);
            PutU32(output, 0x40, (uint)miniFatSectors);
            PutU32(output, 0x44, dif > 0 ? difSecs[0] : EndOfChain);
            PutU32(output, 0x48, (uint)dif);
            for (int i = 0; i < 109; i++)
                PutU32(output, 0x4C + i * 4, i < f ? fatSecs[i] : FreeSect);

            // DIFAT sectors.
            for (int k = 0; k < dif; k++)
            {
                int off = (int)(difSecs[k] + 1) * SS;
                for (int i = 0; i < 127; i++)
                {
                    int fi = 109 + k * 127 + i;
                    PutU32(output, off + i * 4, fi < f ? fatSecs[fi] : FreeSect);
                }
                PutU32(output, off + 127 * 4, k == dif - 1 ? EndOfChain : difSecs[k + 1]);
            }

            // FAT sectors.
            for (int k = 0; k < f; k++)
            {
                int off = (int)(fatSecs[k] + 1) * SS;
                for (int i = 0; i < 128; i++) PutU32(output, off + i * 4, fat[k * 128 + i]);
            }

            // Directory.
            byte[] dirBytes = new byte[dirSectors * SS];
            for (int i = 0; i < dirSectors * 4; i++)
            {
                int off = i * 128;
                if (i >= recs.Count)
                {
                    PutU32(dirBytes, off + 68, NoStream);
                    PutU32(dirBytes, off + 72, NoStream);
                    PutU32(dirBytes, off + 76, NoStream);
                    continue;
                }
                DirRec r = recs[i];
                string name = r.Type == 5 ? "Root Entry" : (r.Node.Name ?? "");
                if (name.Length > 31) name = name.Substring(0, 31);
                byte[] nb = Encoding.Unicode.GetBytes(name);
                Buffer.BlockCopy(nb, 0, dirBytes, off, nb.Length);
                PutU16(dirBytes, off + 64, (ushort)(nb.Length + 2));
                dirBytes[off + 66] = r.Type;
                dirBytes[off + 67] = r.Type == 5 ? (byte)1 : r.Color;
                PutU32(dirBytes, off + 68, r.Left);
                PutU32(dirBytes, off + 72, r.Right);
                PutU32(dirBytes, off + 76, r.Child);
                if (r.Node.Clsid != null && r.Node.Clsid.Length == 16 && r.Type != 2)
                    Buffer.BlockCopy(r.Node.Clsid, 0, dirBytes, off + 80, 16);
                PutU32(dirBytes, off + 116, r.Type == 1 ? 0 : r.Start);
                PutU32(dirBytes, off + 120, r.Type == 1 ? 0 : (uint)r.Size);
            }
            WriteSectors(output, dirStart, dirBytes, SS);

            // Mini FAT.
            if (miniFatSectors > 0)
            {
                byte[] mf = new byte[miniFatSectors * SS];
                for (int i = 0; i < miniFatSectors * 128; i++)
                    PutU32(mf, i * 4, i < miniFat.Count ? miniFat[i] : FreeSect);
                WriteSectors(output, miniFatStart, mf, SS);
            }

            if (miniBytes.Length > 0) WriteSectors(output, miniStreamStart, miniBytes, SS);
            foreach (DirRec r in big) WriteSectors(output, r.Start, r.Node.Data, SS);

            return output;
        }

        private static int BuildBalanced(List<DirRec> recs, int baseIndex, int lo, int hi, int depth, int[] depths)
        {
            if (lo > hi) return -1;
            int mid = (lo + hi) / 2;
            depths[mid] = depth;
            int l = BuildBalanced(recs, baseIndex, lo, mid - 1, depth + 1, depths);
            int r = BuildBalanced(recs, baseIndex, mid + 1, hi, depth + 1, depths);
            DirRec me = recs[baseIndex + mid];
            me.Left = l < 0 ? NoStream : (uint)(baseIndex + l);
            me.Right = r < 0 ? NoStream : (uint)(baseIndex + r);
            return mid;
        }

        private static void WriteSectors(byte[] output, uint start, byte[] data, int ss)
        {
            for (int pos = 0, s = (int)start; pos < data.Length; pos += ss, s++)
                Buffer.BlockCopy(data, pos, output, (s + 1) * ss, Math.Min(ss, data.Length - pos));
        }

        private static void PutU16(byte[] b, int off, int v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); }

        private static void PutU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }
}
