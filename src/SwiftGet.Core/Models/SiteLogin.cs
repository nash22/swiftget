using SwiftGet.Core.Storage;

namespace SwiftGet.Core.Models;

/// <summary>A user name and password for a download (HTTP Basic, FTP).</summary>
public sealed record Login(string User, string Password);

/// <summary>Options › Site logins: used for every download from <see cref="Site"/>.</summary>
public sealed class SiteLogin
{
    /// <summary>"example.com" (and its sub-domains), optionally with a folder: "example.com/files/".</summary>
    public string Site { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>Encrypted, see <see cref="Secret"/>.</summary>
    public string? Password { get; set; }

    /// <summary>"https://Example.com/files" → "example.com/files".</summary>
    public static string Normalize(string site)
    {
        var s = site.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var at = s.IndexOf('@');
        if (at >= 0 && !s[..at].Contains('/')) s = s[(at + 1)..];
        if (s.StartsWith("*.", StringComparison.Ordinal)) s = s[2..];
        var slash = s.IndexOf('/');
        return slash < 0 ? s.ToLowerInvariant() : s[..slash].ToLowerInvariant() + s[slash..].TrimEnd('/');
    }

    public bool Matches(Uri u)
    {
        var s = Normalize(Site);
        if (s.Length == 0) return false;
        var slash = s.IndexOf('/');
        var host = slash < 0 ? s : s[..slash];
        var path = slash < 0 ? "" : s[slash..];
        bool hostOk = host.Contains(':')
            ? $"{u.Host}:{u.Port}".Equals(host, StringComparison.OrdinalIgnoreCase)
            : u.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
        return hostOk && (path.Length == 0 || u.AbsolutePath == path || u.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal));
    }

    /// <summary>The most exact entry for an address (the longest site text wins).</summary>
    public static Login? Find(IEnumerable<SiteLogin> logins, Uri u)
        => logins.Where(l => l.User.Length > 0 && l.Matches(u)).MaxBy(l => Normalize(l.Site).Length) is { } hit
            ? new Login(hit.User, Secret.Reveal(hit.Password)) : null;
}
