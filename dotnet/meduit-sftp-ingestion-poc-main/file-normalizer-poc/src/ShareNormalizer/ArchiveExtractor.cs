using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Meduit.ShareNormalizer
{
    internal enum ArchiveStatus { Ok, WrongPassword, Unsupported, Failed }

    /// <summary>One file taken out of an archive, written to a temp file.</summary>
    internal sealed class ExtractedMember
    {
        /// <summary>The member's own file name (folders inside the archive are dropped).</summary>
        public string FileName;
        /// <summary>Where it sat inside the archive, e.g. "outer.zip/sub/inner.txt" - for the log only.</summary>
        public string InnerPath;
        public string TempPath;
        public long Length;
        public DateTime? Modified;
    }

    internal sealed class ArchiveResult : IDisposable
    {
        public ArchiveStatus Status = ArchiveStatus.Ok;
        public string Error = "";
        public bool WasEncrypted;
        public readonly List<ExtractedMember> Members = new List<ExtractedMember>();
        /// <summary>Junk / folder entries that were left out (macOS resource forks, Thumbs.db, ...).</summary>
        public int IgnoredEntries;
        public string TempFolder;

        public void Dispose()
        {
            if (string.IsNullOrEmpty(TempFolder)) return;
            try { if (Directory.Exists(TempFolder)) Directory.Delete(TempFolder, true); } catch { }
        }
    }

    /// <summary>
    /// Takes the files out of a .zip / .gz / .tgz / .tar (2026-12-15). Pure BCL.
    ///
    /// Zip: stored and deflate entries, zip64, UTF-8 and CP437 names, the classic ZipCrypto password
    /// and WinZip AES (128/192/256) passwords. Every entry is checked (CRC32, or the AES
    /// authentication code), so a wrong password can never produce a damaged file.
    /// Gzip: one compressed file; its inner name comes from the gzip header, else the archive name
    /// without ".gz". A .tar inside is opened too. Archives inside archives are opened up to
    /// <see cref="MaxDepth"/> levels.
    ///
    /// The result is all-or-nothing: if any entry cannot be read the status says why and the caller
    /// places nothing, so a half-extracted archive is never filed.
    /// </summary>
    internal static class ArchiveExtractor
    {
        public const int MaxDepth = 3;
        private const long MaxTotalBytes = 50L * 1024 * 1024 * 1024;
        private const int MaxMembers = 200000;

        public static bool HasArchiveExtension(string fileName, IEnumerable<string> archiveExtensions)
        {
            string lower = (fileName ?? "").ToLowerInvariant();
            if (lower.EndsWith(".tar.gz")) return archiveExtensions.Any(e => e == ".gz" || e == ".tgz");
            string ext = Path.GetExtension(lower);
            return archiveExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>True for entries nobody wants placed: folders, macOS metadata, Windows thumbnails.</summary>
        public static bool IsJunkEntry(string innerPath)
        {
            string p = (innerPath ?? "").Replace('\\', '/');
            if (p.Length == 0 || p.EndsWith("/")) return true;
            if (p.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || p.IndexOf("/__MACOSX/", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            string name = p.Substring(p.LastIndexOf('/') + 1);
            if (name.Length == 0 || name.StartsWith("._")) return true;
            return name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);
        }

        public static ArchiveResult Extract(string archivePath, IList<string> passwords, IList<string> archiveExtensions, string tempRoot)
        {
            ArchiveResult r = new ArchiveResult();
            string root = string.IsNullOrWhiteSpace(tempRoot) ? Path.Combine(Path.GetTempPath(), "ShareNormalizer-archives") : tempRoot;
            r.TempFolder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(r.TempFolder);

            List<string> exts = (archiveExtensions ?? new List<string>()).Select(e => e.ToLowerInvariant()).ToList();
            if (!exts.Contains(".tar")) exts.Add(".tar");

            long total = 0;
            try
            {
                ExtractInto(r, LongPath.ToLongPathSafe(archivePath), Path.GetFileName(archivePath), passwords ?? new List<string>(), exts, 0, ref total);
            }
            catch (ArchiveException ex)
            {
                r.Status = ex.Status;
                r.Error = ex.Message;
            }
            catch (Exception ex)
            {
                r.Status = ArchiveStatus.Failed;
                r.Error = ex.Message;
            }

            if (r.Status != ArchiveStatus.Ok)
            {
                r.Members.Clear();
                return r;
            }

            // Give every member its real file name (one folder each, so two members with the same
            // name in different archive folders do not collide), so a FileInfo of it reads correctly.
            try
            {
                char[] bad = Path.GetInvalidFileNameChars();
                for (int i = 0; i < r.Members.Count; i++)
                {
                    ExtractedMember m = r.Members[i];
                    string name = new string(m.FileName.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim();
                    if (name.Length == 0 || name == "." || name == "..") name = "file_" + i;
                    m.FileName = name;
                    string dir = Path.Combine(r.TempFolder, "m" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(dir);
                    string target = Path.Combine(dir, name);
                    DateTime? mod = m.Modified;
                    File.Move(m.TempPath, LongPath.ToLongPathSafe(target));
                    if (mod.HasValue) try { File.SetLastWriteTime(LongPath.ToLongPathSafe(target), mod.Value); } catch { }
                    m.TempPath = target;
                }
            }
            catch (Exception ex)
            {
                r.Status = ArchiveStatus.Failed;
                r.Error = "could not prepare the extracted files: " + ex.Message;
                r.Members.Clear();
            }

            return r;
        }

        private sealed class ArchiveException : Exception
        {
            public readonly ArchiveStatus Status;
            public ArchiveException(ArchiveStatus status, string message) : base(message) { Status = status; }
        }

        private static void ExtractInto(ArchiveResult r, string path, string displayName, IList<string> passwords, List<string> exts, int depth, ref long total)
        {
            if (depth > MaxDepth)
                throw new ArchiveException(ArchiveStatus.Unsupported, "archives nested more than " + MaxDepth + " levels deep: " + displayName);

            string lower = displayName.ToLowerInvariant();
            List<ExtractedMember> found = new List<ExtractedMember>();

            if (lower.EndsWith(".zip"))
                ReadZip(r, path, displayName, passwords, found, ref total);
            else if (lower.EndsWith(".gz") || lower.EndsWith(".tgz"))
                ReadGzip(r, path, displayName, found, ref total);
            else if (lower.EndsWith(".tar"))
                ReadTar(r, path, displayName, found, ref total);
            else
                throw new ArchiveException(ArchiveStatus.Unsupported, "not a supported archive: " + displayName);

            foreach (ExtractedMember m in found)
            {
                if (HasArchiveExtension(m.FileName, exts) || m.FileName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractInto(r, m.TempPath, m.FileName, passwords, exts, depth + 1, ref total);
                    try { File.Delete(m.TempPath); } catch { }
                    continue;
                }
                m.InnerPath = displayName + "/" + m.InnerPath;
                r.Members.Add(m);
                if (r.Members.Count > MaxMembers)
                    throw new ArchiveException(ArchiveStatus.Unsupported, "more than " + MaxMembers + " files in " + displayName);
            }
        }

        private static string NewTempFile(ArchiveResult r)
        {
            return Path.Combine(r.TempFolder, Guid.NewGuid().ToString("N") + ".part");
        }

        // ------------------------------------------------------------------------------------
        // zip
        // ------------------------------------------------------------------------------------

        private sealed class ZipEntry
        {
            public string Name;
            public int Flags, Method, DosTime, DosDate;
            public uint Crc;
            public long CompressedSize, Size, LocalOffset;
            public int AesStrength, AesVersion, AesMethod;
        }

        private static void ReadZip(ArchiveResult r, string path, string displayName, IList<string> passwords, List<ExtractedMember> found, ref long total)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                List<ZipEntry> entries = ReadCentralDirectory(fs, displayName);
                foreach (ZipEntry e in entries)
                {
                    if (IsJunkEntry(e.Name)) { r.IgnoredEntries++; continue; }

                    string temp = NewTempFile(r);
                    ExtractZipEntry(r, fs, e, passwords, temp, displayName);
                    long len = new FileInfo(temp).Length;
                    total += len;
                    if (total > MaxTotalBytes)
                        throw new ArchiveException(ArchiveStatus.Unsupported, "more than " + (MaxTotalBytes >> 30) + " GB inside " + displayName);

                    DateTime? mod = DosToDate(e.DosDate, e.DosTime);
                    if (mod.HasValue) try { File.SetLastWriteTime(temp, mod.Value); } catch { }
                    string name = e.Name.Replace('\\', '/');
                    found.Add(new ExtractedMember
                    {
                        FileName = name.Substring(name.LastIndexOf('/') + 1),
                        InnerPath = name,
                        TempPath = temp,
                        Length = len,
                        Modified = mod
                    });
                }
            }
        }

        private static List<ZipEntry> ReadCentralDirectory(FileStream fs, string displayName)
        {
            long len = fs.Length;
            int tail = (int)Math.Min(len, 65557);
            byte[] buf = new byte[tail];
            fs.Seek(len - tail, SeekOrigin.Begin);
            ReadFull(fs, buf, 0, tail);

            int eocd = -1;
            for (int i = tail - 22; i >= 0; i--)
                if (buf[i] == 0x50 && buf[i + 1] == 0x4b && buf[i + 2] == 0x05 && buf[i + 3] == 0x06) { eocd = i; break; }
            if (eocd < 0) throw new ArchiveException(ArchiveStatus.Failed, "not a zip file (no end of central directory): " + displayName);

            long count = BitConverter.ToUInt16(buf, eocd + 10);
            long cdSize = BitConverter.ToUInt32(buf, eocd + 12);
            long cdOffset = BitConverter.ToUInt32(buf, eocd + 16);

            if (count == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
            {
                int loc = eocd - 20;
                if (loc >= 0 && BitConverter.ToUInt32(buf, loc) == 0x07064b50)
                {
                    long eocd64 = (long)BitConverter.ToUInt64(buf, loc + 8);
                    byte[] z = new byte[56];
                    fs.Seek(eocd64, SeekOrigin.Begin);
                    ReadFull(fs, z, 0, 56);
                    if (BitConverter.ToUInt32(z, 0) != 0x06064b50) throw new ArchiveException(ArchiveStatus.Failed, "damaged zip64 directory: " + displayName);
                    count = (long)BitConverter.ToUInt64(z, 32);
                    cdSize = (long)BitConverter.ToUInt64(z, 40);
                    cdOffset = (long)BitConverter.ToUInt64(z, 48);
                }
            }

            if (cdOffset + cdSize > len) throw new ArchiveException(ArchiveStatus.Failed, "damaged zip directory: " + displayName);
            byte[] cd = new byte[cdSize];
            fs.Seek(cdOffset, SeekOrigin.Begin);
            ReadFull(fs, cd, 0, (int)cdSize);

            List<ZipEntry> list = new List<ZipEntry>();
            Encoding cp437 = GetCp437();
            int p = 0;
            for (long n = 0; n < count && p + 46 <= cd.Length; n++)
            {
                if (BitConverter.ToUInt32(cd, p) != 0x02014b50) throw new ArchiveException(ArchiveStatus.Failed, "damaged zip directory entry: " + displayName);
                ZipEntry e = new ZipEntry
                {
                    Flags = BitConverter.ToUInt16(cd, p + 8),
                    Method = BitConverter.ToUInt16(cd, p + 10),
                    DosTime = BitConverter.ToUInt16(cd, p + 12),
                    DosDate = BitConverter.ToUInt16(cd, p + 14),
                    Crc = BitConverter.ToUInt32(cd, p + 16),
                    CompressedSize = BitConverter.ToUInt32(cd, p + 20),
                    Size = BitConverter.ToUInt32(cd, p + 24),
                    LocalOffset = BitConverter.ToUInt32(cd, p + 42)
                };
                int nameLen = BitConverter.ToUInt16(cd, p + 28), extraLen = BitConverter.ToUInt16(cd, p + 30), commentLen = BitConverter.ToUInt16(cd, p + 32);
                e.Name = ((e.Flags & 0x800) != 0 ? Encoding.UTF8 : cp437).GetString(cd, p + 46, nameLen);

                int x = p + 46 + nameLen, xEnd = x + extraLen;
                while (x + 4 <= xEnd)
                {
                    int id = BitConverter.ToUInt16(cd, x), size = BitConverter.ToUInt16(cd, x + 2);
                    int d = x + 4;
                    if (id == 0x0001)
                    {
                        if (e.Size == 0xFFFFFFFF && d + 8 <= x + 4 + size) { e.Size = (long)BitConverter.ToUInt64(cd, d); d += 8; }
                        if (e.CompressedSize == 0xFFFFFFFF && d + 8 <= x + 4 + size) { e.CompressedSize = (long)BitConverter.ToUInt64(cd, d); d += 8; }
                        if (e.LocalOffset == 0xFFFFFFFF && d + 8 <= x + 4 + size) { e.LocalOffset = (long)BitConverter.ToUInt64(cd, d); }
                    }
                    else if (id == 0x9901 && size >= 7)
                    {
                        e.AesVersion = BitConverter.ToUInt16(cd, d);
                        e.AesStrength = cd[d + 4];
                        e.AesMethod = BitConverter.ToUInt16(cd, d + 5);
                    }
                    x += 4 + size;
                }

                list.Add(e);
                p += 46 + nameLen + extraLen + commentLen;
            }
            return list;
        }

        private static void ExtractZipEntry(ArchiveResult r, FileStream fs, ZipEntry e, IList<string> passwords, string temp, string displayName)
        {
            byte[] lh = new byte[30];
            fs.Seek(e.LocalOffset, SeekOrigin.Begin);
            ReadFull(fs, lh, 0, 30);
            if (BitConverter.ToUInt32(lh, 0) != 0x04034b50) throw new ArchiveException(ArchiveStatus.Failed, "damaged zip entry '" + e.Name + "' in " + displayName);
            long dataStart = e.LocalOffset + 30 + BitConverter.ToUInt16(lh, 26) + BitConverter.ToUInt16(lh, 28);

            bool encrypted = (e.Flags & 1) != 0;
            int method = e.Method == 99 ? e.AesMethod : e.Method;
            if (method != 0 && method != 8)
                throw new ArchiveException(ArchiveStatus.Unsupported, "compression method " + method + " for '" + e.Name + "' in " + displayName + " (only stored and deflate are supported)");
            if (encrypted && (e.Flags & 0x40) != 0)
                throw new ArchiveException(ArchiveStatus.Unsupported, "PKWARE strong encryption for '" + e.Name + "' in " + displayName);

            if (!encrypted)
            {
                WriteEntry(fs, dataStart, e.CompressedSize, method, null, temp);
                if (CrcOf(temp) != e.Crc) throw new ArchiveException(ArchiveStatus.Failed, "CRC mismatch for '" + e.Name + "' in " + displayName + " (damaged archive)");
                return;
            }

            r.WasEncrypted = true;
            List<string> tries = OfficeDecryptor.Variants(passwords);
            if (tries.Count == 0)
                throw new ArchiveException(ArchiveStatus.WrongPassword, "'" + e.Name + "' in " + displayName + " is password protected and no password is listed for this client");

            foreach (string pw in tries)
            {
                if (e.Method == 99)
                {
                    if (TryAesEntry(fs, e, dataStart, pw, method, temp)) return;
                    continue;
                }

                foreach (byte[] pwBytes in PasswordEncodings(pw))
                {
                    ZipCryptoKeys keys = new ZipCryptoKeys(pwBytes);
                    byte[] header = new byte[12];
                    fs.Seek(dataStart, SeekOrigin.Begin);
                    ReadFull(fs, header, 0, 12);
                    for (int i = 0; i < 12; i++) header[i] = keys.Decrypt(header[i]);
                    byte check = (e.Flags & 8) != 0 ? (byte)(e.DosTime >> 8) : (byte)(e.Crc >> 24);
                    if (header[11] != check) continue;

                    WriteEntry(fs, dataStart + 12, e.CompressedSize - 12, method, s => new ZipCryptoStream(s, keys), temp);
                    if (CrcOf(temp) == e.Crc) return;
                }
            }

            throw new ArchiveException(ArchiveStatus.WrongPassword, "none of the listed passwords opens '" + e.Name + "' in " + displayName);
        }

        private static bool TryAesEntry(FileStream fs, ZipEntry e, long dataStart, string pw, int method, string temp)
        {
            int saltLen = e.AesStrength == 1 ? 8 : e.AesStrength == 2 ? 12 : 16;
            int keyLen = saltLen * 2;
            byte[] salt = new byte[saltLen], verifier = new byte[2];
            fs.Seek(dataStart, SeekOrigin.Begin);
            ReadFull(fs, salt, 0, saltLen);
            ReadFull(fs, verifier, 0, 2);

            byte[] derived;
            using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(pw), salt, 1000))
                derived = kdf.GetBytes(keyLen * 2 + 2);
            if (derived[keyLen * 2] != verifier[0] || derived[keyLen * 2 + 1] != verifier[1]) return false;

            byte[] encKey = new byte[keyLen], macKey = new byte[keyLen];
            Buffer.BlockCopy(derived, 0, encKey, 0, keyLen);
            Buffer.BlockCopy(derived, keyLen, macKey, 0, keyLen);

            long payload = e.CompressedSize - saltLen - 2 - 10;
            if (payload < 0) throw new ArchiveException(ArchiveStatus.Failed, "damaged AES entry '" + e.Name + "'");

            using (HMACSHA1 mac = new HMACSHA1(macKey))
            {
                WriteEntry(fs, dataStart + saltLen + 2, payload, method, s => new AesCtrStream(s, encKey, mac), temp);
                mac.TransformFinalBlock(new byte[0], 0, 0);
                byte[] stored = new byte[10];
                fs.Seek(dataStart + saltLen + 2 + payload, SeekOrigin.Begin);
                ReadFull(fs, stored, 0, 10);
                for (int i = 0; i < 10; i++)
                    if (mac.Hash[i] != stored[i]) return false;
            }

            if (e.AesVersion == 1 && CrcOf(temp) != e.Crc) return false;
            return true;
        }

        private static void WriteEntry(FileStream fs, long start, long length, int method, Func<Stream, Stream> decrypt, string temp)
        {
            fs.Seek(start, SeekOrigin.Begin);
            Stream s = new RangeStream(fs, length);
            if (decrypt != null) s = decrypt(s);
            if (method == 8) s = new DeflateStream(s, CompressionMode.Decompress, false);
            using (s)
            using (FileStream o = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                try { s.CopyTo(o, 1 << 16); }
                catch (InvalidDataException ex) { throw new ArchiveException(ArchiveStatus.Failed, "damaged compressed data: " + ex.Message); }
            }
        }

        private static IEnumerable<byte[]> PasswordEncodings(string pw)
        {
            byte[] a = GetCp437().GetBytes(pw);
            yield return a;
            byte[] b = Encoding.UTF8.GetBytes(pw);
            if (!b.SequenceEqual(a)) yield return b;
            byte[] c = Encoding.Default.GetBytes(pw);
            if (!c.SequenceEqual(a) && !c.SequenceEqual(b)) yield return c;
        }

        private sealed class ZipCryptoKeys
        {
            private uint _k0 = 0x12345678, _k1 = 0x23456789, _k2 = 0x34567890;

            public ZipCryptoKeys(byte[] password) { foreach (byte b in password) Update(b); }

            private void Update(byte b)
            {
                _k0 = Crc32.Update(_k0, b);
                _k1 = (_k1 + (_k0 & 0xFF)) * 134775813 + 1;
                _k2 = Crc32.Update(_k2, (byte)(_k1 >> 24));
            }

            public byte Decrypt(byte c)
            {
                uint t = (_k2 | 2) & 0xFFFF;
                byte p = (byte)(c ^ (byte)((t * (t ^ 1)) >> 8));
                Update(p);
                return p;
            }
        }

        private sealed class ZipCryptoStream : ReadOnlyStream
        {
            private readonly ZipCryptoKeys _keys;
            public ZipCryptoStream(Stream inner, ZipCryptoKeys keys) : base(inner) { _keys = keys; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Inner.Read(buffer, offset, count);
                for (int i = 0; i < n; i++) buffer[offset + i] = _keys.Decrypt(buffer[offset + i]);
                return n;
            }
        }

        private sealed class AesCtrStream : ReadOnlyStream
        {
            private readonly ICryptoTransform _ecb;
            private readonly Aes _aes;
            private readonly HMACSHA1 _mac;
            private readonly byte[] _counter = new byte[16];
            private readonly byte[] _block = new byte[16];
            private int _used = 16;

            public AesCtrStream(Stream inner, byte[] key, HMACSHA1 mac) : base(inner)
            {
                _aes = new AesManaged { Mode = CipherMode.ECB, Padding = PaddingMode.None, Key = key };
                _ecb = _aes.CreateEncryptor();
                _mac = mac;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Inner.Read(buffer, offset, count);
                if (n > 0) _mac.TransformBlock(buffer, offset, n, null, 0);
                for (int i = 0; i < n; i++)
                {
                    if (_used == 16)
                    {
                        for (int j = 0; j < 16; j++) if (++_counter[j] != 0) break;   // little-endian counter, starts at 1
                        _ecb.TransformBlock(_counter, 0, 16, _block, 0);
                        _used = 0;
                    }
                    buffer[offset + i] ^= _block[_used++];
                }
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { _ecb.Dispose(); _aes.Dispose(); }
                base.Dispose(disposing);
            }
        }

        // ------------------------------------------------------------------------------------
        // gzip / tar
        // ------------------------------------------------------------------------------------

        private static void ReadGzip(ArchiveResult r, string path, string displayName, List<ExtractedMember> found, ref long total)
        {
            string innerName = null;
            DateTime? mod = null;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] h = new byte[10];
                if (fs.Read(h, 0, 10) < 10 || h[0] != 0x1f || h[1] != 0x8b || h[2] != 8)
                    throw new ArchiveException(ArchiveStatus.Failed, "not a gzip file: " + displayName);
                int flags = h[3];
                uint mtime = BitConverter.ToUInt32(h, 4);
                if (mtime > 0) mod = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(mtime).ToLocalTime();
                if ((flags & 4) != 0) { int xlen = fs.ReadByte() | (fs.ReadByte() << 8); fs.Seek(xlen, SeekOrigin.Current); }
                if ((flags & 8) != 0)
                {
                    List<byte> nb = new List<byte>();
                    int b;
                    while ((b = fs.ReadByte()) > 0) nb.Add((byte)b);
                    innerName = Encoding.GetEncoding(28591).GetString(nb.ToArray());
                }
            }

            if (!string.IsNullOrWhiteSpace(innerName))
                innerName = innerName.Replace('\\', '/').Substring(innerName.Replace('\\', '/').LastIndexOf('/') + 1);
            if (string.IsNullOrWhiteSpace(innerName))
            {
                string lower = displayName.ToLowerInvariant();
                innerName = lower.EndsWith(".tgz") ? displayName.Substring(0, displayName.Length - 4) + ".tar"
                          : lower.EndsWith(".gz") ? displayName.Substring(0, displayName.Length - 3)
                          : displayName + ".out";
            }

            string temp = NewTempFile(r);
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Decompress))
            using (FileStream o = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                try { gz.CopyTo(o, 1 << 16); }
                catch (InvalidDataException ex) { throw new ArchiveException(ArchiveStatus.Failed, "damaged gzip data in " + displayName + ": " + ex.Message); }
            }

            long len = new FileInfo(temp).Length;
            total += len;
            if (total > MaxTotalBytes) throw new ArchiveException(ArchiveStatus.Unsupported, "more than " + (MaxTotalBytes >> 30) + " GB inside " + displayName);
            if (mod.HasValue) try { File.SetLastWriteTime(temp, mod.Value); } catch { }

            // A gzip without a .tar name can still hold a tar (some tools drop the inner name).
            if (!innerName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) && LooksLikeTar(temp))
                innerName += ".tar";

            found.Add(new ExtractedMember { FileName = innerName, InnerPath = innerName, TempPath = temp, Length = len, Modified = mod });
        }

        private static bool LooksLikeTar(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 512) return false;
                    byte[] b = new byte[512];
                    ReadFull(fs, b, 0, 512);
                    return Encoding.ASCII.GetString(b, 257, 5) == "ustar";
                }
            }
            catch { return false; }
        }

        private static void ReadTar(ArchiveResult r, string path, string displayName, List<ExtractedMember> found, ref long total)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                byte[] h = new byte[512];
                string longName = null;
                while (fs.Position + 512 <= fs.Length)
                {
                    ReadFull(fs, h, 0, 512);
                    if (h.All(b => b == 0)) break;

                    string name = CString(h, 0, 100);
                    long size = Octal(h, 124, 12);
                    char type = (char)h[156];
                    string prefix = Encoding.ASCII.GetString(h, 257, 5) == "ustar" ? CString(h, 345, 155) : "";
                    if (prefix.Length > 0) name = prefix + "/" + name;
                    long next = fs.Position + ((size + 511) / 512) * 512;

                    if (type == 'L' || type == 'x')
                    {
                        byte[] data = new byte[size];
                        ReadFull(fs, data, 0, (int)size);
                        string text = Encoding.UTF8.GetString(data).TrimEnd('\0');
                        if (type == 'L') longName = text;
                        else
                        {
                            foreach (string line in text.Split('\n'))
                            {
                                int sp = line.IndexOf(' '), eq = line.IndexOf('=');
                                if (sp > 0 && eq > sp && line.Substring(sp + 1, eq - sp - 1) == "path") longName = line.Substring(eq + 1);
                            }
                        }
                        fs.Seek(next, SeekOrigin.Begin);
                        continue;
                    }

                    if (longName != null) { name = longName; longName = null; }

                    if ((type == '0' || type == '\0' || type == '7') && !IsJunkEntry(name))
                    {
                        string temp = NewTempFile(r);
                        using (FileStream o = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                            new RangeStream(fs, size).CopyTo(o, 1 << 16);
                        total += size;
                        if (total > MaxTotalBytes) throw new ArchiveException(ArchiveStatus.Unsupported, "more than " + (MaxTotalBytes >> 30) + " GB inside " + displayName);
                        long mtime = Octal(h, 136, 12);
                        DateTime? mod = mtime > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(mtime).ToLocalTime() : (DateTime?)null;
                        if (mod.HasValue) try { File.SetLastWriteTime(temp, mod.Value); } catch { }
                        string n = name.Replace('\\', '/');
                        found.Add(new ExtractedMember { FileName = n.Substring(n.LastIndexOf('/') + 1), InnerPath = n, TempPath = temp, Length = size, Modified = mod });
                    }
                    else if (type != '5') r.IgnoredEntries++;

                    fs.Seek(next, SeekOrigin.Begin);
                }
            }
        }

        private static string CString(byte[] b, int off, int len)
        {
            int end = off;
            while (end < off + len && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, off, end - off);
        }

        private static long Octal(byte[] b, int off, int len)
        {
            if ((b[off] & 0x80) != 0)
            {
                long v = 0;
                for (int i = off + 1; i < off + len; i++) v = (v << 8) | b[i];
                return v;
            }
            string s = Encoding.ASCII.GetString(b, off, len).Trim('\0', ' ');
            return s.Length == 0 ? 0 : Convert.ToInt64(s, 8);
        }

        // ------------------------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------------------------

        private static Encoding GetCp437()
        {
            try { return Encoding.GetEncoding(437); } catch { return Encoding.GetEncoding(28591); }
        }

        private static DateTime? DosToDate(int date, int time)
        {
            try
            {
                int y = 1980 + (date >> 9), mo = (date >> 5) & 15, d = date & 31;
                int h = time >> 11, mi = (time >> 5) & 63, s = (time & 31) * 2;
                if (mo < 1 || mo > 12 || d < 1) return null;
                return new DateTime(y, mo, d, Math.Min(h, 23), Math.Min(mi, 59), Math.Min(s, 59));
            }
            catch { return null; }
        }

        private static void ReadFull(Stream s, byte[] b, int off, int len)
        {
            while (len > 0)
            {
                int n = s.Read(b, off, len);
                if (n <= 0) throw new ArchiveException(ArchiveStatus.Failed, "unexpected end of archive");
                off += n; len -= n;
            }
        }

        private static uint CrcOf(string path)
        {
            uint crc = 0xFFFFFFFF;
            byte[] buf = new byte[1 << 16];
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    for (int i = 0; i < n; i++) crc = Crc32.Table[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
            }
            return ~crc;
        }

        private static class Crc32
        {
            public static readonly uint[] Table = Build();

            private static uint[] Build()
            {
                uint[] t = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    uint c = i;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                    t[i] = c;
                }
                return t;
            }

            public static uint Update(uint crc, byte b) { return Table[(crc ^ b) & 0xFF] ^ (crc >> 8); }
        }

        private abstract class ReadOnlyStream : Stream
        {
            protected readonly Stream Inner;
            protected ReadOnlyStream(Stream inner) { Inner = inner; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        /// <summary>Reads at most <c>length</c> bytes from the current position; never closes the inner stream.</summary>
        private sealed class RangeStream : ReadOnlyStream
        {
            private long _left;
            public RangeStream(Stream inner, long length) : base(inner) { _left = length; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_left <= 0) return 0;
                int n = Inner.Read(buffer, offset, (int)Math.Min(count, _left));
                if (n > 0) _left -= n;
                return n;
            }
        }
    }
}
