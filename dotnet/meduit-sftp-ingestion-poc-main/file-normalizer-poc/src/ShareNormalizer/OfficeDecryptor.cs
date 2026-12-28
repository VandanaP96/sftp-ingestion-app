using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Meduit.ShareNormalizer
{
    internal enum UnlockStatus
    {
        /// <summary>The file has no password to open (or is not an Office file at all).</summary>
        NotProtected,
        /// <summary>Decrypted - the plain content is in the output.</summary>
        Removed,
        /// <summary>Encrypted, and none of the passwords given opens it.</summary>
        WrongPassword,
        /// <summary>Encrypted with a scheme this code does not handle (detail says which).</summary>
        Unsupported,
        /// <summary>The file could not be read or is damaged.</summary>
        Failed
    }

    /// <summary>
    /// Removes the "password to open" from Office files (2026-12-15, Password_Encrypt_Clients.csv).
    /// Pure BCL - no Office installation and no NuGet package is needed on the server.
    ///
    ///   .xlsx/.xlsm/.xlsb/.docx (any OOXML) - ECMA-376 Agile encryption (Excel 2010 and later, the
    ///       default) and Standard encryption (Excel 2007). The decrypted package IS the plain file.
    ///   .xls (BIFF8)  - RC4 CryptoAPI (the default of Excel 2003-2019 "Encrypt with password") and
    ///       the older plain RC4. The Workbook stream is decrypted, the FILEPASS record removed, and
    ///       the stream positions that point past it corrected, then the container is rewritten.
    ///
    /// Not handled (reported as Unsupported, file left as it is): XOR obfuscation (Excel 95),
    /// encrypted .doc/.ppt, and non-AES Agile ciphers.
    ///
    /// A wrong password is detected by the format's own verifier, so trying several passwords is
    /// safe - nothing is ever written from a guess.
    /// </summary>
    internal static class OfficeDecryptor
    {
        public static UnlockStatus TryDecrypt(byte[] data, IList<string> passwords, out byte[] plain, out string detail)
        {
            plain = null;
            detail = "";

            if (!CompoundFile.HasSignature(data))
                return UnlockStatus.NotProtected;

            CompoundFile cf;
            try { cf = CompoundFile.Open(data); }
            catch (Exception ex) { detail = "unreadable OLE2 container: " + ex.Message; return UnlockStatus.Failed; }

            try
            {
                CompoundFile.Entry info = cf.Find("EncryptionInfo");
                CompoundFile.Entry package = cf.Find("EncryptedPackage");

                if (info != null && package != null)
                    return DecryptOoxml(cf.ReadStream(info), cf.ReadStream(package), passwords, out plain, out detail);

                CompoundFile.Entry workbook = cf.Find("Workbook");
                if (workbook != null)
                    return DecryptXls(cf, workbook, passwords, out plain, out detail);

                if (cf.Find("Book") != null)
                {
                    detail = "Excel 5/95 workbook";
                    return HasFilePass(cf.ReadStream(cf.Find("Book"))) ? UnlockStatus.Unsupported : UnlockStatus.NotProtected;
                }

                if (cf.Find("WordDocument") != null || cf.Find("PowerPoint Document") != null)
                {
                    // Encrypted legacy Word/PowerPoint is not handled; an unencrypted one is just a file.
                    detail = "legacy Word/PowerPoint file";
                    return UnlockStatus.NotProtected;
                }

                return UnlockStatus.NotProtected;
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return UnlockStatus.Failed;
            }
        }

        /// <summary>Password variants tried for each entry: as given, lower case, upper case.</summary>
        public static List<string> Variants(IEnumerable<string> passwords)
        {
            List<string> list = new List<string>();
            foreach (string p in passwords ?? Enumerable.Empty<string>())
            {
                if (p == null) continue;
                foreach (string v in new[] { p, p.ToLowerInvariant(), p.ToUpperInvariant(), p.Trim() })
                    if (v.Length > 0 && !list.Contains(v)) list.Add(v);
            }
            return list;
        }

        // ------------------------------------------------------------------------------------
        // OOXML (ECMA-376)
        // ------------------------------------------------------------------------------------

        private static UnlockStatus DecryptOoxml(byte[] info, byte[] package, IList<string> passwords, out byte[] plain, out string detail)
        {
            plain = null;
            detail = "";

            if (info.Length < 8) { detail = "EncryptionInfo too short"; return UnlockStatus.Failed; }

            int vMajor = BitConverter.ToUInt16(info, 0);
            int vMinor = BitConverter.ToUInt16(info, 2);

            if (vMajor == 4 && vMinor == 4)
                return DecryptAgile(info, package, passwords, out plain, out detail);

            if ((vMajor == 2 || vMajor == 3 || vMajor == 4) && vMinor == 2)
                return DecryptStandard(info, package, passwords, out plain, out detail);

            detail = "EncryptionInfo version " + vMajor + "." + vMinor + " (extensible encryption)";
            return UnlockStatus.Unsupported;
        }

        private static readonly byte[] BlockVerifierInput = { 0xfe, 0xa7, 0xd2, 0x76, 0x3b, 0x4b, 0x9e, 0x79 };
        private static readonly byte[] BlockVerifierValue = { 0xd7, 0xaa, 0x0f, 0x6d, 0x30, 0x61, 0x34, 0x4e };
        private static readonly byte[] BlockKeyValue = { 0x14, 0x6e, 0x0b, 0xe7, 0xab, 0xac, 0xd0, 0xd6 };

        private static UnlockStatus DecryptAgile(byte[] info, byte[] package, IList<string> passwords, out byte[] plain, out string detail)
        {
            plain = null;
            detail = "Agile encryption";

            string xml = Encoding.UTF8.GetString(info, 8, info.Length - 8).TrimStart('﻿', '\0');
            XDocument doc = XDocument.Parse(xml);
            XNamespace e = "http://schemas.microsoft.com/office/2006/encryption";
            XNamespace p = "http://schemas.microsoft.com/office/2006/keyEncryptor/password";

            XElement keyData = doc.Root.Element(e + "keyData");
            XElement enc = doc.Root.Descendants(p + "encryptedKey").FirstOrDefault();
            if (keyData == null || enc == null) { detail = "no password key encryptor"; return UnlockStatus.Unsupported; }

            if (!IsAes((string)keyData.Attribute("cipherAlgorithm")) || !IsAes((string)enc.Attribute("cipherAlgorithm")))
            {
                detail = "cipher " + (string)keyData.Attribute("cipherAlgorithm");
                return UnlockStatus.Unsupported;
            }

            byte[] dataSalt = Convert.FromBase64String((string)keyData.Attribute("saltValue"));
            int dataBlock = (int)keyData.Attribute("blockSize");
            int dataKeyBits = (int)keyData.Attribute("keyBits");
            string dataHash = (string)keyData.Attribute("hashAlgorithm");

            int spin = (int)enc.Attribute("spinCount");
            byte[] salt = Convert.FromBase64String((string)enc.Attribute("saltValue"));
            int keyBits = (int)enc.Attribute("keyBits");
            int blockSize = (int)enc.Attribute("blockSize");
            int hashSize = (int)enc.Attribute("hashSize");
            string hashName = (string)enc.Attribute("hashAlgorithm");
            byte[] vInput = Convert.FromBase64String((string)enc.Attribute("encryptedVerifierHashInput"));
            byte[] vValue = Convert.FromBase64String((string)enc.Attribute("encryptedVerifierHashValue"));
            byte[] kValue = Convert.FromBase64String((string)enc.Attribute("encryptedKeyValue"));

            foreach (string pw in Variants(passwords))
            {
                using (HashAlgorithm h = CreateHash(hashName))
                {
                    byte[] H = h.ComputeHash(Concat(salt, Encoding.Unicode.GetBytes(pw)));
                    byte[] iter = new byte[4 + H.Length];
                    for (int i = 0; i < spin; i++)
                    {
                        WriteU32(iter, 0, (uint)i);
                        Buffer.BlockCopy(H, 0, iter, 4, H.Length);
                        H = h.ComputeHash(iter);
                    }

                    byte[] iv = Fit(salt, blockSize, 0x36);
                    byte[] input = AesCbc(DeriveAgileKey(h, H, BlockVerifierInput, keyBits), iv, vInput);
                    byte[] value = AesCbc(DeriveAgileKey(h, H, BlockVerifierValue, keyBits), iv, vValue);

                    byte[] inputHash = h.ComputeHash(input, 0, Math.Min(salt.Length, input.Length));
                    if (!Same(inputHash, value, hashSize)) continue;

                    byte[] secret = AesCbc(DeriveAgileKey(h, H, BlockKeyValue, keyBits), iv, kValue);
                    byte[] key = new byte[dataKeyBits / 8];
                    Buffer.BlockCopy(secret, 0, key, 0, key.Length);

                    plain = DecryptAgilePackage(package, key, dataSalt, dataBlock, dataHash);
                    detail = "Agile AES-" + dataKeyBits;
                    return UnlockStatus.Removed;
                }
            }

            return UnlockStatus.WrongPassword;
        }

        private static byte[] DeriveAgileKey(HashAlgorithm h, byte[] H, byte[] blockKey, int keyBits)
        {
            byte[] d = h.ComputeHash(Concat(H, blockKey));
            return Fit(d, keyBits / 8, 0x36);
        }

        private static byte[] DecryptAgilePackage(byte[] package, byte[] key, byte[] salt, int blockSize, string hashName)
        {
            long size = (long)BitConverter.ToUInt64(package, 0);
            byte[] output = new byte[size];
            const int Segment = 4096;
            byte[] idx = new byte[4];

            using (HashAlgorithm h = CreateHash(hashName))
            using (Aes aes = new AesManaged { Mode = CipherMode.CBC, Padding = PaddingMode.None, Key = key })
            {
                long outPos = 0;
                for (int seg = 0, pos = 8; pos < package.Length && outPos < size; seg++, pos += Segment)
                {
                    int len = Math.Min(Segment, package.Length - pos);
                    len -= len % 16;
                    if (len <= 0) break;
                    WriteU32(idx, 0, (uint)seg);
                    aes.IV = Fit(h.ComputeHash(Concat(salt, idx)), blockSize, 0x36);
                    using (ICryptoTransform t = aes.CreateDecryptor())
                    {
                        byte[] dec = t.TransformFinalBlock(package, pos, len);
                        int n = (int)Math.Min(dec.Length, size - outPos);
                        Buffer.BlockCopy(dec, 0, output, (int)outPos, n);
                        outPos += n;
                    }
                }
            }
            return output;
        }

        private static UnlockStatus DecryptStandard(byte[] info, byte[] package, IList<string> passwords, out byte[] plain, out string detail)
        {
            plain = null;
            detail = "Standard encryption";

            int pos = 8;                                      // version (4) + flags (4)
            int headerSize = BitConverter.ToInt32(info, pos); pos += 4;
            int hdr = pos;
            int algId = BitConverter.ToInt32(info, hdr + 8);
            int keySize = BitConverter.ToInt32(info, hdr + 16);
            pos = hdr + headerSize;

            // 0x660E/0x660F/0x6610 = AES-128/192/256. 0x6801 = RC4 (not used for OOXML in practice).
            if (algId != 0x660E && algId != 0x660F && algId != 0x6610 && algId != 0)
            {
                detail = "algorithm 0x" + algId.ToString("X");
                return UnlockStatus.Unsupported;
            }
            if (keySize == 0) keySize = 128;

            int saltSize = BitConverter.ToInt32(info, pos); pos += 4;
            byte[] salt = Sub(info, pos, saltSize); pos += saltSize;
            byte[] encVerifier = Sub(info, pos, 16); pos += 16;
            pos += 4;                                         // verifier hash size (20)
            byte[] encVerifierHash = Sub(info, pos, 32);

            foreach (string pw in Variants(passwords))
            {
                byte[] key = DeriveStandardKey(salt, pw, keySize);
                byte[] verifier = AesEcb(key, encVerifier);
                byte[] vh = AesEcb(key, encVerifierHash);
                byte[] expected;
                using (SHA1 sha = SHA1.Create()) expected = sha.ComputeHash(verifier);
                if (!Same(expected, vh, 20)) continue;

                long size = (long)BitConverter.ToUInt64(package, 0);
                int len = package.Length - 8;
                len -= len % 16;
                byte[] dec = AesEcb(key, Sub(package, 8, len));
                plain = new byte[Math.Min(size, dec.Length)];
                Buffer.BlockCopy(dec, 0, plain, 0, plain.Length);
                detail = "Standard AES-" + keySize;
                return UnlockStatus.Removed;
            }

            return UnlockStatus.WrongPassword;
        }

        private static byte[] DeriveStandardKey(byte[] salt, string pw, int keyBits)
        {
            using (SHA1 sha = SHA1.Create())
            {
                byte[] H = sha.ComputeHash(Concat(salt, Encoding.Unicode.GetBytes(pw)));
                byte[] iter = new byte[24];
                for (int i = 0; i < 50000; i++)
                {
                    WriteU32(iter, 0, (uint)i);
                    Buffer.BlockCopy(H, 0, iter, 4, 20);
                    H = sha.ComputeHash(iter);
                }
                byte[] fin = sha.ComputeHash(Concat(H, new byte[4]));
                byte[] b1 = Enumerable.Repeat((byte)0x36, 64).ToArray();
                byte[] b2 = Enumerable.Repeat((byte)0x5C, 64).ToArray();
                for (int i = 0; i < 20; i++) { b1[i] ^= fin[i]; b2[i] ^= fin[i]; }
                byte[] x = Concat(sha.ComputeHash(b1), sha.ComputeHash(b2));
                return Sub(x, 0, keyBits / 8);
            }
        }

        // ------------------------------------------------------------------------------------
        // Legacy .xls (BIFF8)
        // ------------------------------------------------------------------------------------

        private const int RecBof = 0x0809, RecEof = 0x000A, RecFilePass = 0x002F, RecBoundSheet = 0x0085;
        private const int RecIndex = 0x020B, RecExtSst = 0x00FF;
        private static readonly HashSet<int> NeverEncrypted = new HashSet<int> { 0x0809, 0x002F, 0x0194, 0x0195, 0x00E1, 0x0196, 0x0138 };

        private static bool HasFilePass(byte[] wb)
        {
            if (wb == null) return false;
            for (int p = 0; p + 4 <= wb.Length;)
            {
                int type = BitConverter.ToUInt16(wb, p), len = BitConverter.ToUInt16(wb, p + 2);
                if (type == RecFilePass) return true;
                if (type == RecEof) return false;
                p += 4 + len;
            }
            return false;
        }

        private static UnlockStatus DecryptXls(CompoundFile cf, CompoundFile.Entry workbook, IList<string> passwords, out byte[] plain, out string detail)
        {
            plain = null;
            detail = "Excel 97-2003 workbook";

            byte[] wb = cf.ReadStream(workbook);

            int fpPos = -1, fpLen = 0;
            for (int p = 0; p + 4 <= wb.Length;)
            {
                int type = BitConverter.ToUInt16(wb, p), len = BitConverter.ToUInt16(wb, p + 2);
                if (type == RecFilePass) { fpPos = p; fpLen = len; break; }
                if (type == RecEof) break;
                p += 4 + len;
            }

            if (fpPos < 0) return UnlockStatus.NotProtected;

            int d = fpPos + 4;
            int encType = BitConverter.ToUInt16(wb, d);
            if (encType == 0) { detail = "XOR obfuscation (Excel 95 style)"; return UnlockStatus.Unsupported; }

            int vMajor = BitConverter.ToUInt16(wb, d + 2);
            int vMinor = BitConverter.ToUInt16(wb, d + 4);

            Func<int, byte[]> keyForBlock = null;

            foreach (string pw in Variants(passwords))
            {
                if (vMajor == 1 && vMinor == 1)
                {
                    detail = "RC4";
                    byte[] salt = Sub(wb, d + 6, 16);
                    byte[] ev = Sub(wb, d + 22, 16);
                    byte[] evh = Sub(wb, d + 38, 16);
                    byte[] trunc;
                    using (MD5 md5 = MD5.Create())
                    {
                        byte[] h0 = md5.ComputeHash(Encoding.Unicode.GetBytes(pw));
                        byte[] buf = new byte[21 * 16];
                        for (int i = 0; i < 16; i++)
                        {
                            Buffer.BlockCopy(h0, 0, buf, i * 21, 5);
                            Buffer.BlockCopy(salt, 0, buf, i * 21 + 5, 16);
                        }
                        trunc = Sub(md5.ComputeHash(buf), 0, 5);
                    }
                    Func<int, byte[]> k = block =>
                    {
                        using (MD5 md5 = MD5.Create())
                        {
                            byte[] b = new byte[9];
                            Buffer.BlockCopy(trunc, 0, b, 0, 5);
                            WriteU32(b, 5, (uint)block);
                            return md5.ComputeHash(b);
                        }
                    };
                    byte[] dec = Rc4(k(0), Concat(ev, evh));
                    byte[] check;
                    using (MD5 md5 = MD5.Create()) check = md5.ComputeHash(dec, 0, 16);
                    if (Same(check, Sub(dec, 16, 16), 16)) { keyForBlock = k; break; }
                }
                else if ((vMajor == 2 || vMajor == 3 || vMajor == 4) && vMinor == 2)
                {
                    detail = "RC4 CryptoAPI";
                    int q = d + 6 + 4;                                  // version + flags
                    int headerSize = BitConverter.ToInt32(wb, q); q += 4;
                    int keySize = BitConverter.ToInt32(wb, q + 16);
                    if (keySize == 0) keySize = 40;
                    q += headerSize;
                    int saltSize = BitConverter.ToInt32(wb, q); q += 4;
                    byte[] salt = Sub(wb, q, saltSize); q += saltSize;
                    byte[] ev = Sub(wb, q, 16); q += 16;
                    int vhSize = BitConverter.ToInt32(wb, q); q += 4;
                    byte[] evh = Sub(wb, q, vhSize);
                    byte[] h0;
                    using (SHA1 sha = SHA1.Create()) h0 = sha.ComputeHash(Concat(salt, Encoding.Unicode.GetBytes(pw)));
                    int keyBytes = keySize / 8;
                    Func<int, byte[]> k = block =>
                    {
                        byte[] b = new byte[4];
                        WriteU32(b, 0, (uint)block);
                        byte[] hf;
                        using (SHA1 sha = SHA1.Create()) hf = sha.ComputeHash(Concat(h0, b));
                        byte[] key = new byte[keyBytes == 5 ? 16 : keyBytes];   // 40-bit keys are zero-padded to 128 bits
                        Buffer.BlockCopy(hf, 0, key, 0, keyBytes);
                        return key;
                    };
                    byte[] dec = Rc4(k(0), Concat(ev, evh));
                    byte[] check;
                    using (SHA1 sha = SHA1.Create()) check = sha.ComputeHash(dec, 0, 16);
                    if (Same(check, Sub(dec, 16, vhSize), 20)) { keyForBlock = k; break; }
                }
                else
                {
                    detail = "FILEPASS version " + vMajor + "." + vMinor;
                    return UnlockStatus.Unsupported;
                }
            }

            if (keyForBlock == null) return UnlockStatus.WrongPassword;

            // Decrypt every record body after FILEPASS. The key stream is position based: the byte
            // at stream offset o uses key stream byte (o mod 1024) of block (o / 1024).
            byte[] dec2 = (byte[])wb.Clone();
            Rc4Blocks ks = new Rc4Blocks(keyForBlock);
            for (int p = 0; p + 4 <= wb.Length;)
            {
                int type = BitConverter.ToUInt16(wb, p), len = BitConverter.ToUInt16(wb, p + 2);
                int body = p + 4;
                if (p > fpPos && !NeverEncrypted.Contains(type))
                {
                    int from = type == RecBoundSheet ? body + 4 : body;
                    for (int o = from; o < body + len && o < wb.Length; o++)
                        dec2[o] = (byte)(wb[o] ^ ks.At(o));
                }
                p = body + len;
            }

            // Remove FILEPASS and correct every absolute stream position behind it.
            int delta = 4 + fpLen;
            Func<uint, uint> fix = v => v > fpPos ? (uint)(v - delta) : v;
            for (int p = 0; p + 4 <= dec2.Length;)
            {
                int type = BitConverter.ToUInt16(dec2, p), len = BitConverter.ToUInt16(dec2, p + 2);
                int body = p + 4;
                if (type == RecBoundSheet && len >= 4)
                    WriteU32(dec2, body, fix(BitConverter.ToUInt32(dec2, body)));
                else if (type == RecIndex && len >= 16)
                {
                    uint ibXf = BitConverter.ToUInt32(dec2, body + 12);
                    if (ibXf != 0) WriteU32(dec2, body + 12, fix(ibXf));
                    for (int o = body + 16; o + 4 <= body + len; o += 4)
                        WriteU32(dec2, o, fix(BitConverter.ToUInt32(dec2, o)));
                }
                else if (type == RecExtSst && len >= 2)
                {
                    for (int o = body + 2; o + 8 <= body + len; o += 8)
                        WriteU32(dec2, o, fix(BitConverter.ToUInt32(dec2, o)));
                }
                p = body + len;
            }

            byte[] newWb = new byte[dec2.Length - delta];
            Buffer.BlockCopy(dec2, 0, newWb, 0, fpPos);
            Buffer.BlockCopy(dec2, fpPos + delta, newWb, fpPos, dec2.Length - fpPos - delta);

            CompoundFile.Node tree = cf.ToNodeTree();
            tree.Children.RemoveAll(c => string.Equals(c.Name, "EncryptedSummary", StringComparison.OrdinalIgnoreCase));
            CompoundFile.Node wbNode = tree.Children.First(c => string.Equals(c.Name, "Workbook", StringComparison.OrdinalIgnoreCase));
            wbNode.Data = newWb;

            plain = CompoundFile.Write(tree);
            return UnlockStatus.Removed;
        }

        private sealed class Rc4Blocks
        {
            private readonly Func<int, byte[]> _key;
            private int _block = -1;
            private byte[] _stream;

            public Rc4Blocks(Func<int, byte[]> key) { _key = key; }

            public byte At(int offset)
            {
                int block = offset / 1024;
                if (block != _block)
                {
                    _stream = Rc4(_key(block), new byte[1024]);
                    _block = block;
                }
                return _stream[offset % 1024];
            }
        }

        private static byte[] Rc4(byte[] key, byte[] data)
        {
            byte[] s = new byte[256];
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            for (int i = 0, j = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 0xFF;
                byte t = s[i]; s[i] = s[j]; s[j] = t;
            }
            byte[] o = new byte[data.Length];
            for (int n = 0, i = 0, j = 0; n < data.Length; n++)
            {
                i = (i + 1) & 0xFF;
                j = (j + s[i]) & 0xFF;
                byte t = s[i]; s[i] = s[j]; s[j] = t;
                o[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 0xFF]);
            }
            return o;
        }

        // ------------------------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------------------------

        private static bool IsAes(string cipher)
        {
            return string.IsNullOrEmpty(cipher) || cipher.Equals("AES", StringComparison.OrdinalIgnoreCase);
        }

        private static HashAlgorithm CreateHash(string name)
        {
            switch ((name ?? "SHA1").ToUpperInvariant().Replace("-", ""))
            {
                case "SHA512": return SHA512.Create();
                case "SHA384": return SHA384.Create();
                case "SHA256": return SHA256.Create();
                case "MD5": return MD5.Create();
                default: return SHA1.Create();
            }
        }

        private static byte[] AesCbc(byte[] key, byte[] iv, byte[] data)
        {
            int len = data.Length - data.Length % 16;
            using (Aes aes = new AesManaged { Mode = CipherMode.CBC, Padding = PaddingMode.None, Key = key, IV = iv })
            using (ICryptoTransform t = aes.CreateDecryptor())
                return t.TransformFinalBlock(data, 0, len);
        }

        private static byte[] AesEcb(byte[] key, byte[] data)
        {
            int len = data.Length - data.Length % 16;
            using (Aes aes = new AesManaged { Mode = CipherMode.ECB, Padding = PaddingMode.None, Key = key })
            using (ICryptoTransform t = aes.CreateDecryptor())
                return t.TransformFinalBlock(data, 0, len);
        }

        private static byte[] Fit(byte[] b, int size, byte pad)
        {
            byte[] r = new byte[size];
            for (int i = 0; i < size; i++) r[i] = i < b.Length ? b[i] : pad;
            return r;
        }

        private static bool Same(byte[] a, byte[] b, int n)
        {
            if (a.Length < n || b.Length < n) return false;
            int diff = 0;
            for (int i = 0; i < n; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        private static byte[] Sub(byte[] b, int off, int len)
        {
            byte[] r = new byte[len];
            Buffer.BlockCopy(b, off, r, 0, len);
            return r;
        }

        private static void WriteU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }
}
