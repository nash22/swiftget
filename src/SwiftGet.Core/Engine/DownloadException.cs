using System.Net;
using System.Net.Sockets;
using SwiftGet.Core.Storage;

namespace SwiftGet.Core.Engine;

/// <summary>
/// A download failed. <see cref="Transient"/> errors (network drops, timeouts, server overload)
/// are worth trying again later; the others (404, disk full, file changed on the server) are not.
/// </summary>
public sealed class DownloadException(string message, bool transient, Exception? inner = null, int? statusCode = null)
    : Exception(message, inner)
{
    public bool Transient { get; } = transient;
    public int? StatusCode { get; } = statusCode;

    public static DownloadException FromStatus(HttpStatusCode code, string? reason)
    {
        int c = (int)code;
        var text = c switch
        {
            401 => "Login required (401)",
            403 => "Access denied by the server (403)",
            404 => "File not found on the server (404)",
            410 => "File no longer available (410)",
            416 => "The server refused the requested range (416)",
            429 => "Too many requests; the server asked to slow down (429)",
            >= 500 => $"Server error ({c}{(string.IsNullOrEmpty(reason) ? "" : " " + reason)})",
            _ => $"HTTP error {c}{(string.IsNullOrEmpty(reason) ? "" : " " + reason)}",
        };
        bool transient = c is 408 or 425 or 429 or >= 500;
        return new DownloadException(text, transient, null, c);
    }

    /// <summary>Turns whatever an HTTP read or a file write threw into a DownloadException with a short, readable message.</summary>
    public static DownloadException From(Exception e) => e switch
    {
        DownloadException d => d,
        HttpRequestException h when h.StatusCode is { } sc => FromStatus(sc, null),
        HttpRequestException h when h.InnerException is SocketException se => new(SocketText(se), true, e),
        HttpRequestException h when h.InnerException is IOException => new("Connection was reset", true, e),
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException
            => new("Secure connection failed (certificate or TLS error)", false, e),
        HttpRequestException => new("Connection failed", true, e),
        TimeoutException => new(e.Message.Length > 0 && e.Message != new TimeoutException().Message ? e.Message : "Connection timed out", true, e),
        SocketException se => new(SocketText(se), true, e),
        IOException io when AtomicFile.IsDiskFull(io) => new("Not enough disk space", false, e),
        IOException io when io.InnerException is SocketException se => new(SocketText(se), true, e),
        // Reading the response body: a reset or an aborted connection surfaces as a plain IOException.
        IOException io when io.Source?.Contains("Net", StringComparison.Ordinal) == true
                            || io.Message.Contains("connection", StringComparison.OrdinalIgnoreCase)
                            || io.Message.Contains("response ended", StringComparison.OrdinalIgnoreCase)
            => new("Connection was reset", true, e),
        UnauthorizedAccessException => new("Cannot write to the folder (access denied)", false, e),
        IOException => new("Disk error: " + e.Message, false, e),
        _ => new(e.Message, false, e),
    };

    private static string SocketText(SocketException se) => se.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "Server name could not be found",
        SocketError.ConnectionRefused => "Connection refused by the server",
        SocketError.TimedOut => "Connection timed out",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "Network is unreachable",
        _ => "Connection was reset",
    };
}
