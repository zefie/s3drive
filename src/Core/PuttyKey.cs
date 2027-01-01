using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace S3Drive.Core;

public sealed class PuttyKeyException(string message) : Exception(message);

/// <summary>Reads a PuTTY private key (.ppk, versions 2 and 3) and derives a drive's encryption password from it.</summary>
public sealed class PuttyKey
{
    /// <summary>OpenSSH-style fingerprint of the public key, for telling keys apart.</summary>
    public string Fingerprint { get; }
    public string Comment { get; }
    /// <summary>
    /// The rclone crypt password: HKDF-SHA256 over the key itself, not the file. Changing the key's
    /// passphrase, comment or file version therefore gives the same password.
    /// CHANGING THIS DERIVATION MAKES EXISTING ENCRYPTED FILES UNREADABLE.
    /// </summary>
    public string EncryptionPassword { get; }

    PuttyKey(string algorithm, string comment, byte[] pub, byte[] secret)
    {
        Comment = comment;
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(pub)).TrimEnd('=');
        var ikm = SshStrings(Encoding.ASCII.GetBytes(algorithm), pub, secret);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, info: "S3 Drive file encryption v1"u8.ToArray());
        CryptographicOperations.ZeroMemory(ikm);
        EncryptionPassword = Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static PuttyKey Load(string path, string passphrase)
    {
        byte[] raw;
        try
        {
            if (new FileInfo(path).Length > 256 * 1024) throw new PuttyKeyException("This isn't a PuTTY private key file (.ppk).");
            raw = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new PuttyKeyException("Can't read the key file: " + e.Message);
        }
        try { return Parse(raw, passphrase); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException or CryptographicException)
        {
            throw new PuttyKeyException("The key file is damaged.");
        }
    }

    static PuttyKey Parse(byte[] raw, string passphrase)
    {
        // Latin-1 keeps every byte as is, which the integrity check over the comment needs.
        var lines = Encoding.Latin1.GetString(raw).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        int at = 0;
        const string magic = "PuTTY-User-Key-File-";
        if (!lines[0].StartsWith(magic, StringComparison.Ordinal))
            throw new PuttyKeyException(lines[0].Contains("PRIVATE KEY")
                ? "This is an OpenSSH key. Open it in PuTTYgen (Conversions > Import key) and save it as a .ppk file."
                : "This isn't a PuTTY private key file (.ppk).");
        int version = lines[0][magic.Length..].Split(':')[0] switch
        {
            "2" => 2, "3" => 3,
            _ => throw new PuttyKeyException("This .ppk version isn't supported. Save the key again with a current PuTTYgen."),
        };

        string Field(string name)
        {
            var l = at < lines.Length ? lines[at++] : "";
            return l.StartsWith(name + ": ", StringComparison.Ordinal) ? l[(name.Length + 2)..] : throw new FormatException(name);
        }
        int Number(string name) => int.Parse(Field(name), NumberStyles.None, CultureInfo.InvariantCulture);
        byte[] Blob(string name)
        {
            int n = Number(name);
            if (n > lines.Length - at) throw new FormatException(name);
            var b = Convert.FromBase64String(string.Concat(lines.Skip(at).Take(n)));
            at += n;
            return b;
        }

        var algorithm = Field($"{magic}{version}");
        var encryption = Field("Encryption");
        var comment = Field("Comment");
        var pub = Blob("Public-Lines");
        bool locked = encryption switch
        {
            "none" => false,
            "aes256-cbc" => true,
            _ => throw new PuttyKeyException("This key file uses an encryption type that isn't supported."),
        };
        if (locked && passphrase == "") throw new PuttyKeyException("This key is protected. Enter its passphrase.");
        var pass = Encoding.UTF8.GetBytes(locked ? passphrase : "");

        byte[] key = [], iv = new byte[16], macKey = [];
        if (version == 3 && locked)
        {
            var kind = Field("Key-Derivation");
            int memory = Number("Argon2-Memory"), passes = Number("Argon2-Passes"), lanes = Number("Argon2-Parallelism");
            var salt = Convert.FromHexString(Field("Argon2-Salt"));
            if (memory is < 8 or > 2 * 1024 * 1024 || passes is < 1 or > 10_000 || lanes is < 1 or > 64) throw new FormatException("Argon2");
            Argon2 a = kind switch
            {
                "Argon2id" => new Argon2id(pass),
                "Argon2i" => new Argon2i(pass),
                "Argon2d" => new Argon2d(pass),
                _ => throw new FormatException(kind),
            };
            using (a)
            {
                (a.MemorySize, a.Iterations, a.DegreeOfParallelism, a.Salt) = (memory, passes, lanes, salt);
                var o = a.GetBytes(80);
                (key, iv, macKey) = (o[..32], o[32..48], o[48..]);
            }
        }
        else if (version == 2)
        {
            key = [.. SHA1.HashData([0, 0, 0, 0, .. pass]), .. SHA1.HashData([0, 0, 0, 1, .. pass])];
            key = key[..32];
            macKey = SHA1.HashData([.. "putty-private-key-file-mac-key"u8, .. pass]);
        }

        var priv = Blob("Private-Lines");
        if (locked)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            priv = aes.DecryptCbc(priv, iv, PaddingMode.None);
        }
        var signed = SshStrings(Encoding.Latin1.GetBytes(algorithm), Encoding.Latin1.GetBytes(encryption),
            Encoding.Latin1.GetBytes(comment), pub, priv);
        var mac = version == 3 ? HMACSHA256.HashData(macKey, signed) : HMACSHA1.HashData(macKey, signed);
        if (!CryptographicOperations.FixedTimeEquals(mac, Convert.FromHexString(Field("Private-MAC"))))
            throw new PuttyKeyException(locked ? "The passphrase is wrong." : "The key file is damaged.");

        // A protected file pads its private part; keep only the real fields so both forms give the same password.
        int fields = algorithm switch
        {
            "ssh-rsa" => 4,
            "ssh-dss" or "ssh-ed25519" or "ssh-ed448" => 1,
            _ when algorithm.StartsWith("ecdsa-sha2-", StringComparison.Ordinal) => 1,
            _ => throw new PuttyKeyException($"Keys of type {algorithm} aren't supported."),
        };
        int end = 0;
        for (int i = 0; i < fields; i++)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(priv.AsSpan(end, 4));
            if (len < 0 || len > priv.Length - end - 4) throw new FormatException("private key");
            end += 4 + len;
        }
        return new PuttyKey(algorithm, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(comment)), pub, priv[..end]);
    }

    static byte[] SshStrings(params byte[][] parts)
    {
        var o = new byte[parts.Sum(p => 4 + p.Length)];
        int at = 0;
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(o.AsSpan(at), p.Length);
            p.CopyTo(o, at + 4);
            at += 4 + p.Length;
        }
        return o;
    }
}
