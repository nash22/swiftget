using System.Security.Cryptography;

namespace SwiftGet.Core.Engine;

public static class Checksum
{
    /// <summary>
    /// Parses "sha256:ab12…", "md5=…", or a bare hex string (the algorithm is taken from its length:
    /// 32 = MD5, 40 = SHA-1, 64 = SHA-256, 96 = SHA-384, 128 = SHA-512).
    /// </summary>
    public static (HashAlgorithmName Algorithm, string Hex) Parse(string spec)
    {
        var s = spec.Trim();
        string? name = null;
        int sep = s.IndexOfAny([':', '=']);
        if (sep > 0)
        {
            name = s[..sep].Trim().ToLowerInvariant().Replace("-", "");
            s = s[(sep + 1)..].Trim();
        }
        s = s.Replace(" ", "").ToLowerInvariant();
        if (s.Length == 0 || !s.All(Uri.IsHexDigit)) throw new FormatException("The checksum must be hexadecimal");
        var alg = name switch
        {
            "md5" => HashAlgorithmName.MD5,
            "sha1" => HashAlgorithmName.SHA1,
            "sha256" => HashAlgorithmName.SHA256,
            "sha384" => HashAlgorithmName.SHA384,
            "sha512" => HashAlgorithmName.SHA512,
            null => s.Length switch
            {
                32 => HashAlgorithmName.MD5,
                40 => HashAlgorithmName.SHA1,
                64 => HashAlgorithmName.SHA256,
                96 => HashAlgorithmName.SHA384,
                128 => HashAlgorithmName.SHA512,
                _ => throw new FormatException("Unknown checksum length; write it as sha256:… or md5:…"),
            },
            _ => throw new FormatException($"Unknown checksum type \"{name}\""),
        };
        return (alg, s);
    }

    public static async Task<string> ComputeAsync(string path, HashAlgorithmName alg, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(alg);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var buf = new byte[1 << 20];
        int n;
        while ((n = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0) hash.AppendData(buf, 0, n);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static async Task<bool> VerifyAsync(string path, string spec, CancellationToken ct)
    {
        var (alg, hex) = Parse(spec);
        return await ComputeAsync(path, alg, ct).ConfigureAwait(false) == hex;
    }
}
