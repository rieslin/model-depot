#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AppBase.Kit
{
    // The update signature (04 section 2): <manifest URL>.sig signs the manifest's exact bytes with RSA PKCS#1 v1.5 and
    // SHA-256. The file is JSON: {"contract": 1, "alg": "rsa-pkcs1-sha256", "key": "<key id>", "sig": "<base64>"}; the key id
    // is the first 16 hex digits of the sha256 of the key's SubjectPublicKeyInfo DER. The trusted keys are compiled in
    // (contract/kernel.json update_keys); no configuration layer adds or replaces one. Needs only KitJson and KitData.
    static class KitSignature
    {
        public const string Alg = "rsa-pkcs1-sha256";
        public const string Suffix = ".sig";
        const int MinBits = 2048;
        static readonly byte[] RsaOid = { 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x01, 0x01 };
        static string[] trusted = KitData.UpdateKeys;

        // base64 SubjectPublicKeyInfo DER. Code compiled with the kernel (its tests) may replace the list.
        internal static string[] TrustedKeys
        {
            get => (string[])trusted.Clone();
            set => trusted = value == null ? new string[0] : (string[])value.Clone();
        }

        // Null when signatureFile is a valid signature of data by one of the trusted keys, else what is wrong.
        public static string Check(byte[] data, byte[] signatureFile) => Check(data, signatureFile, trusted);

        public static string Check(byte[] data, byte[] signatureFile, IEnumerable<string> keys)
        {
            KitJsonObject sig;
            try { sig = KitJson.ParseObject(KitJson.DecodeFile(signatureFile)); }
            catch (Exception e) when (e is FormatException || e is ArgumentException) { return "the signature file is not JSON"; }
            if (!(sig.TryGetValue("contract", out var c) && c is long cl && cl == 1 && sig.TryGetValue("alg", out var a) && a as string == Alg))
                return "the signature file is not contract 1 with alg " + Alg;
            if (!(sig.TryGetValue("key", out var k) && k is string id && sig.TryGetValue("sig", out var s) && s is string text))
                return "the signature file lacks key or sig";
            byte[] raw;
            try { raw = Convert.FromBase64String(text); }
            catch (FormatException) { return "sig is not base64"; }
            var known = false;
            foreach (var key in keys)
            {
                byte[] der;
                try { der = Convert.FromBase64String(key); }
                catch (FormatException) { continue; }
                if (!string.Equals(KeyId(der), id, StringComparison.OrdinalIgnoreCase)) continue;
                known = true;
                try { if (Verify(data, raw, ReadPublicKey(der))) return null; }
                catch (Exception e) when (e is FormatException || e is CryptographicException) { return "trusted key " + id + " cannot be read: " + e.Message; }
            }
            return known ? "the signature does not match the manifest" : "signed by key " + id + ", which is not trusted";
        }

        public static string KeyId(byte[] spki)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(spki);
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return hex.ToString();
            }
        }

        static bool Verify(byte[] data, byte[] signature, RSAParameters key)
        {
            if (signature.Length != key.Modulus.Length) return false;
            using (var rsa = RSA.Create())
            {
                rsa.ImportParameters(key);
                try { return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); }
                catch (CryptographicException) { return false; }
            }
        }

        // ---- SubjectPublicKeyInfo DER: SEQUENCE { SEQUENCE { OID rsaEncryption, NULL }, BIT STRING { SEQUENCE { n, e } } } --
        internal static RSAParameters ReadPublicKey(byte[] der)
        {
            int pos = 0;
            var top = Element(der, ref pos, der.Length, 0x30);
            if (pos != der.Length) throw new FormatException("bytes after the key");
            int inTop = top.Start;
            var alg = Element(der, ref inTop, top.End, 0x30);
            int inAlg = alg.Start;
            var oid = Element(der, ref inAlg, alg.End, 0x06);
            if (!Same(der, oid.Start, oid.End - oid.Start, RsaOid)) throw new FormatException("not an RSA key");
            var bits = Element(der, ref inTop, top.End, 0x03);
            if (inTop != top.End) throw new FormatException("not a SubjectPublicKeyInfo");
            if (bits.End - bits.Start < 1 || der[bits.Start] != 0) throw new FormatException("unused bits in the key's bit string");
            int inBits = bits.Start + 1;
            var rsa = Element(der, ref inBits, bits.End, 0x30);
            if (inBits != bits.End) throw new FormatException("bytes after the RSA key");
            int inRsa = rsa.Start;
            var n = Unsigned(der, Element(der, ref inRsa, rsa.End, 0x02));
            var e = Unsigned(der, Element(der, ref inRsa, rsa.End, 0x02));
            if (inRsa != rsa.End) throw new FormatException("not an RSA public key");
            if (n.Length * 8 < MinBits || (n[0] & 0x80) == 0 && n.Length * 8 - 8 < MinBits) throw new FormatException("RSA key below " + MinBits + " bits");
            if (e.Length == 0 || e.Length > 8 || e.Length == 1 && e[0] < 3) throw new FormatException("unusual RSA exponent");
            return new RSAParameters { Modulus = n, Exponent = e };
        }

        struct Part
        {
            public int Start, End;
        }

        static Part Element(byte[] d, ref int pos, int end, byte tag)
        {
            if (pos + 2 > end || d[pos] != tag) throw new FormatException("unexpected DER element");
            int first = d[pos + 1];
            pos += 2;
            long length;
            if (first < 0x80) length = first;
            else
            {
                int count = first & 0x7f;
                if (count == 0 || count > 4 || pos + count > end) throw new FormatException("DER length not supported");
                length = 0;
                for (int i = 0; i < count; i++) length = length << 8 | d[pos + i];
                pos += count;
            }
            if (length > end - pos) throw new FormatException("DER ends early");
            var found = new Part { Start = pos, End = pos + (int)length };
            pos = found.End;
            return found;
        }

        // A positive DER integer without its leading zero bytes.
        static byte[] Unsigned(byte[] d, Part s)
        {
            if (s.End == s.Start || (d[s.Start] & 0x80) != 0) throw new FormatException("not a positive integer");
            int start = s.Start;
            while (start < s.End - 1 && d[start] == 0) start++;
            var value = new byte[s.End - start];
            Array.Copy(d, start, value, 0, value.Length);
            return value;
        }

        static bool Same(byte[] d, int start, int length, byte[] expected)
        {
            if (length != expected.Length) return false;
            for (int i = 0; i < length; i++) if (d[start + i] != expected[i]) return false;
            return true;
        }
    }
}
