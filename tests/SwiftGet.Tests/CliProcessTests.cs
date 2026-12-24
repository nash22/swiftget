using System.Diagnostics;
using System.Text.Json.Nodes;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;

namespace SwiftGet.Tests;

/// <summary>Runs the real swiftget-cli program as a separate process against a running API server.</summary>
public static class CliProcessTests
{
    /// <summary>A portable copy of the console tool: its data folder (and so api.json) is "data" beside it.</summary>
    private static TempDir PortableCli()
    {
        var dir = new TempDir();
        foreach (var f in new[] { "swiftget-cli.dll", "swiftget-cli.runtimeconfig.json", "swiftget-cli.deps.json", "SwiftGet.Core.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, f), dir.File(f));
        File.WriteAllText(dir.File("portable"), "");
        return dir;
    }

    private static Process Start(TempDir cli, params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!.EndsWith("dotnet") || Environment.ProcessPath.EndsWith("dotnet.exe")
            ? Environment.ProcessPath : "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.ArgumentList.Add(cli.File("swiftget-cli.dll"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    private static async Task<(int Code, string Out, string Err)> Run(TempDir cli, params string[] args)
    {
        using var p = Start(cli, args);
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, await o, await e);
    }

    [Test]
    public static async Task ConsoleToolAndMcpAsProcesses()
    {
        await using var srv = await TestServer.StartAsync();
        using var cli = PortableCli();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        mgr.Start();

        var notRunning = await Run(cli, "status");
        Assert.Equal(3, notRunning.Code, "exit 3 when SwiftGet is not running: " + notRunning.Err);

        await using var server = new LocalApiServer(new ApiService(mgr), cli.File("data"));
        server.Start();

        var add = await Run(cli, "add", srv.Url("/file/proc.bin?size=250000"), "-o", dir.File("elsewhere"));
        Assert.Equal(0, add.Code, add.Err);
        var item = mgr.Items.Single();
        Assert.Equal(dir.File("elsewhere"), item.Directory, "-o becomes the folder");
        var wait = await Run(cli, "wait", item.Id[..6], "--timeout", "30");
        Assert.Equal(0, wait.Code, wait.Err);
        Assert.Bytes(TestServer.Expected(250000), File.ReadAllBytes(item.FullPath));

        var list = await Run(cli, "list", "--json");
        Assert.Equal("completed", JsonNode.Parse(list.Out)![0]!["status"]!.GetValue<string>());

        // MCP over stdio, as an AI assistant would run it.
        using var mcp = Start(cli, "mcp");
        async Task<JsonNode> Ask(object id, string method, JsonObject? p = null)
        {
            var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonValue.Create(id), ["method"] = method };
            if (p is not null) msg["params"] = p;
            await mcp.StandardInput.WriteLineAsync(msg.ToJsonString());
            await mcp.StandardInput.FlushAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var line = await mcp.StandardOutput.ReadLineAsync(cts.Token);
            return JsonNode.Parse(line!)!;
        }
        var init = await Ask(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject() });
        Assert.Equal("swiftget", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        await mcp.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        var call = await Ask(2, "tools/call", new JsonObject { ["name"] = "list_downloads", ["arguments"] = new JsonObject() });
        var text = call["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal("proc.bin", JsonNode.Parse(text)![0]!["filename"]!.GetValue<string>());
        mcp.StandardInput.Close();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20))) await mcp.WaitForExitAsync(cts.Token);
        Assert.Equal(0, mcp.ExitCode, "mcp ends when its input closes");
    }
}
