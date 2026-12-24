using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwiftGet.Core.Integration;

/// <summary>
/// The browsers' native messaging format: each message is a 4-byte little-endian length, then that many
/// bytes of UTF-8 JSON. Browsers send at most 4 GB to the host and accept at most 1 MB back.
/// </summary>
public static class NativeMessaging
{
    public const int MaxIncoming = 64 * 1024 * 1024;
    public const int MaxOutgoing = 1024 * 1024;

    /// <summary>The next message, or null at the end of the input (the browser closed the pipe) or on bad input.</summary>
    public static async Task<JsonObject?> ReadAsync(Stream input, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEndAsync(input, header, ct).ConfigureAwait(false)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxIncoming) return null;
        var body = new byte[length];
        if (!await ReadExactlyOrEndAsync(input, body, ct).ConfigureAwait(false)) return null;
        try { return JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static async Task WriteAsync(Stream output, JsonObject message, CancellationToken ct = default)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        if (body.Length > MaxOutgoing)
            body = Encoding.UTF8.GetBytes(new JsonObject { ["ok"] = false, ["error"] = "answer too large" }.ToJsonString());
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await output.WriteAsync(header, ct).ConfigureAwait(false);
        await output.WriteAsync(body, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int got = 0;
        while (got < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(got), ct).ConfigureAwait(false);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }
}
