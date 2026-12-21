using ModelContextProtocol.Client;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Security.Cryptography;
using System.Buffers.Binary;

namespace Gargantuan.Mcp.ContractTests;

public sealed class StdioProtocolTests
{
    [Fact]
    public async Task ActualServerSupportsDiscoveryInvocationAndCleanShutdown()
    {
        for (int Attempt = 0; Attempt < 3; Attempt++)
        {
            await using McpClient Client = await StartClientAsync([]);
            Assert.Equal("2026-07-28", Client.NegotiatedProtocolVersion);
            IList<McpClientTool> Tools = await Client.ListToolsAsync();
            string[] Names = Tools.Select(Tool => Tool.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal([
                "instance.get", "instance.get_children", "project.get_info", "project.list_instances",
                "schema.get_class", "schema.list_classes", "studio.get_selection"
            ], Names);
            Assert.DoesNotContain("studio.set_selection", Names);

            var Result = await Client.CallToolAsync("project.get_info", new Dictionary<string, object?>());
            Assert.NotEmpty(Result.Content);
            Assert.NotEqual(true, Result.IsError);
            await Assert.ThrowsAnyAsync<Exception>(() => Client.CallToolAsync("unknown.tool", new Dictionary<string, object?>()).AsTask());
            var InvalidResult = await Client.CallToolAsync("schema.list_classes", new Dictionary<string, object?> { ["PageSize"] = 201 });
            Assert.True(InvalidResult.IsError);
            Assert.NotNull(InvalidResult.StructuredContent);
        }
    }

    [Fact]
    public async Task ClosingStdinExitsPromptlyWithoutPollutingStdout()
    {
        string ServerAssembly = Path.Combine(AppContext.BaseDirectory, "Gargantuan.Mcp.dll");
        for (int Attempt = 0; Attempt < 3; Attempt++)
        {
            ProcessStartInfo StartInfo = new(DotNetHost())
            {
                ArgumentList = { ServerAssembly },
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using Process Process = Process.Start(StartInfo)!;
            Process.StandardInput.Close();
            using CancellationTokenSource Timeout = new(TimeSpan.FromSeconds(3));
            await Process.WaitForExitAsync(Timeout.Token);
            Assert.Equal(0, Process.ExitCode);
            Assert.Equal(string.Empty, await Process.StandardOutput.ReadToEndAsync(Timeout.Token));
        }
    }

    [Fact]
    public async Task ExplicitLocalPolicyAdvertisesStudioWrite()
    {
        await using McpClient Client = await StartClientAsync(["--allow-studio-local-write"]);
        IList<McpClientTool> Tools = await Client.ListToolsAsync();
        Assert.Contains(Tools, Tool => Tool.Name == "studio.set_selection");
        var Result = await Client.CallToolAsync("studio.set_selection", new Dictionary<string, object?>
        {
            ["ObjectIds"] = new[] { "gtn_workspace" },
        });
        Assert.NotEqual(true, Result.IsError);
    }

    // Exercises the actual MCP process against a synthetic partial bridge, not a Studio qualification.
    [Fact]
    public async Task PartialBridgeOnlyAdvertisesNegotiatedToolsAndForwardsClosedCreatorRequests()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string SessionId = "gtn-studio-session-test";
        const string Document = "gtn-studio-project-0123456789abcdef0123456789abcdef";
        string PipeName = "GargantuanStudio.Mcp." + Guid.NewGuid().ToString("N");
        string Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string Descriptor = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            PipeName + ".json");
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var Cancellation = Deadline.Token;
        async Task Respond(string Method, object Result)
        {
            await using var Pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await Pipe.WaitForConnectionAsync(Cancellation);
            byte[] Header = new byte[4];
            await Pipe.ReadExactlyAsync(Header, Cancellation);
            int Size = BinaryPrimitives.ReadInt32LittleEndian(Header);
            Assert.InRange(Size, 1, 4096);
            byte[] Body = new byte[Size];
            await Pipe.ReadExactlyAsync(Body, Cancellation);
            var Request = JsonSerializer.Deserialize<JsonElement>(Body);
            Assert.Equal(SessionId, Request.GetProperty("SessionId").GetString());
            Assert.True(Request.GetProperty("Token").GetString() == Token);
            Assert.Equal(Method, Request.GetProperty("Method").GetString());
            if (Method == "CreatorAction")
            {
                var Parameters = Request.GetProperty("Parameters");
                Assert.Single(Parameters.EnumerateObject());
                Assert.Equal("Discover", Parameters.GetProperty("Operation").GetString());
            }
            byte[] Reply = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 2, RequestId = Request.GetProperty("RequestId").GetString(), Ok = true, Result,
            });
            BinaryPrimitives.WriteInt32LittleEndian(Header, Reply.Length);
            await Pipe.WriteAsync(Header, Cancellation);
            await Pipe.WriteAsync(Reply, Cancellation);
            await Pipe.FlushAsync(Cancellation);
        }

        await using var Handle = new FileStream(Descriptor, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        await Handle.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 2, Transport = "windows-named-pipe", PipeName, SessionId, Token, ProcessId = Environment.ProcessId,
        }), Cancellation);
        await Handle.FlushAsync(Cancellation);
        Task Describe = Respond("DescribeSession", new
        {
            SessionId, Name = "SyntheticLimitedSession", Version = "2",
            Capabilities = new[] { "ProjectInspection", "ProjectWrite", "CreatorWrite" },
            SupportedMethods = new[] { "GetProjectInfo", "CreateInstance", "CreatorAction" },
        });
        await using var Client = await StartClientAsync(["--studio-bridge-descriptor", Descriptor,
            "--allow-project-write", "--allow-creator-write"]);
        var Tools = await Client.ListToolsAsync();
        await Describe;
        Assert.Equal(["creator.action", "instance.create", "project.get_info"],
            Tools.Select(Tool => Tool.Name).Order(StringComparer.Ordinal).ToArray());
        Task Receipt = Respond("CreatorAction", new
        {
            Document, Revision = 1, Operation = "Discover", Data = new { Ready = true },
        });
        var Result = await Client.CallToolAsync("creator.action", new Dictionary<string, object?>
        {
            ["Operation"] = "Discover",
        });
        await Receipt;
        Assert.NotEqual(true, Result.IsError);
        Assert.Equal(Document, Result.StructuredContent!.Value.GetProperty("Result").GetProperty("Document").GetString());
        var Invalid = await Client.CallToolAsync("creator.action", new Dictionary<string, object?>
        {
            ["Operation"] = "Discover", ["Path"] = "forbidden",
        });
        Assert.True(Invalid.IsError);
        var Denied = await Client.CallToolAsync("creator.action", new Dictionary<string, object?>
        {
            ["Operation"] = "Remove", ["Document"] = Document, ["ExpectedRevision"] = 1,
        });
        Assert.True(Denied.IsError);
        Assert.Equal("PermissionDenied", Denied.StructuredContent!.Value.GetProperty("Error").GetProperty("Code").GetString());
    }

    // Resolve the running test framework's host before launching the SDK transport.
    // A bare command may invoke Windows shell resolution with a different PATH.
    private static string DotNetHost()
    {
        string Host = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string Runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        string HostPath = Path.GetFullPath(Path.Combine(Runtime, "..", "..", "..", Host));
        if (File.Exists(HostPath)) return HostPath;
        string Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant();
        foreach (string Key in new[] { $"DOTNET_ROOT_{Architecture}", "DOTNET_ROOT" })
        {
            string? Root = Environment.GetEnvironmentVariable(Key);
            if (!string.IsNullOrEmpty(Root) && Path.IsPathFullyQualified(Root))
            {
                HostPath = Path.Combine(Root, Host);
                if (File.Exists(HostPath)) return HostPath;
            }
        }
        throw new FileNotFoundException("Could not locate the dotnet host for the contract test runtime.");
    }

    private static Task<McpClient> StartClientAsync(IList<string> ServerArguments)
    {
        string ServerAssembly = Path.Combine(AppContext.BaseDirectory, "Gargantuan.Mcp.dll");
        Assert.True(File.Exists(ServerAssembly), $"Server assembly missing: {ServerAssembly}");
        List<string> Arguments = [ServerAssembly, .. ServerArguments];
        StdioClientTransport Transport = new(new StdioClientTransportOptions
        {
            Name = "Gargantuan MCP contract server",
            Command = DotNetHost(),
            Arguments = Arguments,
            ShutdownTimeout = TimeSpan.FromSeconds(1),
        });
        return McpClient.CreateAsync(Transport);
    }
}
