using Gargantuan.Mcp.Contracts;
using Gargantuan.Mcp.Mock;
using Gargantuan.Mcp.Server;
using Gargantuan.Mcp.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

bool AllowStudioLocalWrite = args.Contains("--allow-studio-local-write", StringComparer.Ordinal);
bool AllowProjectWrite = args.Contains("--allow-project-write", StringComparer.Ordinal);
bool AllowDestructiveWrite = args.Contains("--allow-destructive-write", StringComparer.Ordinal);
bool AllowCreatorWrite = args.Contains("--allow-creator-write", StringComparer.Ordinal);
bool AllowScriptWrite = args.Contains("--allow-script-write", StringComparer.Ordinal);
if (AllowScriptWrite && !AllowProjectWrite)
{
    Console.Error.WriteLine("[MCP:Startup] --allow-script-write requires --allow-project-write.");
    Environment.ExitCode = 2;
    return;
}
string? StudioBridgeDescriptorPath;
try
{
    StudioBridgeDescriptorPath = GetSingleOption(args, "--studio-bridge-descriptor");
}
catch (ArgumentException Exception)
{
    Console.Error.WriteLine($"[MCP:Startup] {Exception.Message}");
    Environment.ExitCode = 2;
    return;
}

if (AllowCreatorWrite && (!AllowProjectWrite || StudioBridgeDescriptorPath is null))
{
    Console.Error.WriteLine("[MCP:Startup] --allow-creator-write requires --allow-project-write and --studio-bridge-descriptor.");
    Environment.ExitCode = 2;
    return;
}

StudioSessionClient? StudioClient = null;
IGargantuanAdapter Adapter;
try
{
    if (StudioBridgeDescriptorPath is null)
    {
        Adapter = new MockGargantuanAdapter();
    }
    else
    {
        StudioClient = await StudioSessionClient.CreateAsync(StudioBridgeDescriptorPath);
        Adapter = await StudioGargantuanAdapter.CreateAsync(StudioClient);
    }
}
catch (StudioBridgeException Exception)
{
    if (StudioClient is not null) await StudioClient.DisposeAsync();
    Console.Error.WriteLine($"[MCP:StudioBridge] {Exception.SafeMessage}");
    Environment.ExitCode = 2;
    return;
}
catch (GargantuanAdapterException Exception)
{
    if (StudioClient is not null) await StudioClient.DisposeAsync();
    Console.Error.WriteLine($"[MCP:StudioBridge] {Exception.SafeMessage}");
    Environment.ExitCode = 2;
    return;
}

HostApplicationBuilder Builder = Host.CreateApplicationBuilder(args);
Builder.Logging.ClearProviders();
Builder.Logging.AddConsole(Options => Options.LogToStandardErrorThreshold = LogLevel.Trace);
LocalToolPolicy Policy = new(
    AllowStudioLocalWrite,
    AllowProjectWrite,
    AllowDestructiveWrite,
    AllowScriptWrite,
    AllowCreatorWrite);
Builder.Services.AddSingleton<IGargantuanAdapter>(Adapter);
Builder.Services.AddSingleton(Policy);
Builder.Services.AddSingleton<ToolExecutor>();
Builder.Services.AddSingleton<ReadTools>();
Builder.Services.AddSingleton<StudioTools>();
Builder.Services.AddSingleton<ProjectWriteTools>();
Builder.Services.AddSingleton<ScriptReadTools>();

IMcpServerBuilder McpBuilder = Builder.Services.AddMcpServer(Options => Options.ProtocolVersion = "2026-07-28")
    .WithStdioServerTransport();

// Register only the intersection of explicitly offered methods, capabilities and local grants.
void Register<T>(string Method) where T : class
{
    if (ToolRegistrationPolicy.CanAdvertiseMethod(Adapter.Descriptor, Policy, Method))
        McpBuilder.WithTools<T>();
}

Register<McpGetProjectInfoTool>("GetProjectInfo");
Register<McpListInstancesTool>("ListInstances");
Register<McpGetInstanceTool>("GetInstance");
Register<McpGetChildrenTool>("GetChildren");
Register<McpListClassesTool>("ListClasses");
Register<McpGetClassTool>("GetClass");
Register<McpGetSelectionTool>("GetSelection");
Register<McpSetSelectionTool>("SetSelection");
Register<McpCreateInstanceTool>("CreateInstance");
Register<McpDuplicateInstanceTool>("DuplicateInstance");
Register<McpReparentInstanceTool>("ReparentInstance");
Register<McpSetPropertyTool>("SetProperty");
Register<McpSaveProjectTool>("SaveProject");
Register<McpUndoTool>("Undo");
Register<McpRedoTool>("Redo");
Register<McpGetScriptSourceTool>("GetScriptSource");
Register<McpCreateScriptTool>("CreateScript");
Register<McpSetScriptSourceTool>("SetScriptSource");
Register<McpDeleteInstanceTool>("DeleteInstance");
Register<McpCreatorActionTool>("CreatorAction");

McpBuilder.WithRequestFilters(Filters => Filters.AddCallToolFilter(Next => async (Context, CancellationToken) =>
{
    if (Context.Params is { Name: "creator.action", Arguments: { } Arguments } &&
        Arguments.Keys.Any(Key => Key is not ("Operation" or "Document" or "ExpectedRevision" or "Key" or "X" or "Y" or "Z")))
        return ToolExecutor.ToMcpResult(ToolResponse<CreatorActionResult>.Fail(
            GargantuanErrorCode.InvalidArgument, "The creator request contains an unsupported field."));
    return await Next(Context, CancellationToken);
}));

IHost ServerHost = Builder.Build();
try
{
    await ServerHost.RunAsync();
}
finally
{
    if (StudioClient is not null) await StudioClient.DisposeAsync();
}

static string? GetSingleOption(IReadOnlyList<string> Arguments, string Name)
{
    string? Value = null;
    for (int Index = 0; Index < Arguments.Count; Index++)
    {
        if (!string.Equals(Arguments[Index], Name, StringComparison.Ordinal)) continue;
        if (Value is not null || Index + 1 >= Arguments.Count || string.IsNullOrWhiteSpace(Arguments[Index + 1]) ||
            Arguments[Index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{Name} requires exactly one descriptor path.");
        Value = Arguments[++Index];
    }
    return Value;
}
