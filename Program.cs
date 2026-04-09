using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text;
using System.Text.Json;

var jsonOptions = new JsonSerializerOptions { WriteIndented = true };

// Raw JSON-RPC initialize request
const string InitRequest =
    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"TestClient","version":"1.0.0"}}}""";

// ── SECTION 1: initialize response capabilities ───────────────────────────────
PrintHeader("SECTION 1 — initialize response capabilities");

await CheckCapabilities("STATELESS (Stateless = true)", stateless: true);
await CheckCapabilities("STATEFUL  (Stateless = false)", stateless: false);

Console.WriteLine("  Expected:");
Console.WriteLine("    STATELESS → tools/prompts/resources have NO listChanged key");
Console.WriteLine("    STATEFUL  → tools/prompts/resources have listChanged: true");
Console.WriteLine();

// ── SECTION 2: live tool list change notification ─────────────────────────────
PrintHeader("SECTION 2 — tool list change notification");

await TestNotification("STATEFUL  (Stateless = false)", stateless: false);
await TestNotification("STATELESS (Stateless = true)", stateless: true);

Console.WriteLine("  Expected:");
Console.WriteLine("    STATEFUL  → notification IS received (persistent SSE connection)");
Console.WriteLine("    STATELESS → notification NOT received (no persistent connection)");

// ─────────────────────────────────────────────────────────────────────────────

void PrintHeader(string title)
{
    Console.WriteLine($"╔{new string('═', title.Length + 4)}╗");
    Console.WriteLine($"║  {title}  ║");
    Console.WriteLine($"╚{new string('═', title.Length + 4)}╝");
    Console.WriteLine();
}

async Task CheckCapabilities(string label, bool stateless)
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://localhost:5199");

    builder.Services.AddMcpServer()
        .WithHttpTransport(o => o.Stateless = stateless)
        .WithTools([McpServerTool.Create(() => "ok", new() { Name = "myTool" })])
        .WithPrompts([McpServerPrompt.Create(() => new GetPromptResult(), new() { Name = "myPrompt" })])
        .WithResources([McpServerResource.Create(() => new ReadResourceResult(), new() { UriTemplate = "resource://test" })]);

    var app = builder.Build();
    app.MapMcp();
    await app.StartAsync();

    using var http = new HttpClient();
    var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:5199/")
    {
        Content = new StringContent(InitRequest, Encoding.UTF8, "application/json"),
    };
    request.Headers.Accept.ParseAdd("application/json");
    request.Headers.Accept.ParseAdd("text/event-stream");

    var response = await http.SendAsync(request);
    var raw = await response.Content.ReadAsStringAsync();

    // The server returns SSE for stateful and plain JSON for stateless.
    // SSE wraps the payload as:  data: { ...json... }
    var jsonRpc = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
        ? raw.Split('\n').FirstOrDefault(l => l.StartsWith("data: "))?.Substring("data: ".Length).Trim() ?? raw
        : raw;

    var doc = JsonDocument.Parse(jsonRpc);
    var capabilities = doc.RootElement.GetProperty("result").GetProperty("capabilities");

    Console.WriteLine($"┌─ {label}");
    foreach (var line in JsonSerializer.Serialize(capabilities, jsonOptions).Split('\n'))
        Console.WriteLine($"│  {line}");
    Console.WriteLine("└" + new string('─', 65));
    Console.WriteLine();

    await app.StopAsync();
    await app.DisposeAsync();
}

async Task TestNotification(string label, bool stateless)
{
    Console.WriteLine($"┌─ {label}");

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://localhost:5199");

    builder.Services.AddMcpServer()
        .WithHttpTransport(o => o.Stateless = stateless)
        .WithTools([McpServerTool.Create(() => "v1", new() { Name = "initialTool" })]);

    var app = builder.Build();
    app.MapMcp();
    await app.StartAsync();

    // Get the live singleton tool collection the server watches for changes
    var serverOptions = app.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
    var toolCollection = serverOptions.ToolCollection!;

    // Connect an MCP client
    var httpClient = new HttpClient();
    var transport = new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = new Uri("http://localhost:5199/"),
        TransportMode = HttpTransportMode.StreamableHttp,
    }, httpClient);

    var client = await McpClient.CreateAsync(transport);

    // List tools first — acts as a connection barrier to ensure the SSE
    // GET stream (stateful) or session (stateless) is fully established.
    var toolsBefore = await client.ListToolsAsync();
    Console.WriteLine($"│  Tools before mutation : [{string.Join(", ", toolsBefore.Select(t => t.Name))}]");

    // Register notification handler BEFORE mutating the collection
    var notificationReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var _ = client.RegisterNotificationHandler(
        NotificationMethods.ToolListChangedNotification,
        (notification, ct) =>
        {
            notificationReceived.TrySetResult(true);
            return ValueTask.CompletedTask;
        });

    // Mutate the live collection — in stateful mode the server fires
    // a notifications/tools/list_changed to the connected client.
    // In stateless mode the Changed event has no handler, so nothing is sent.
    Console.WriteLine($"│  Adding 'newTool' to the server collection...");
    toolCollection.Add(McpServerTool.Create(() => "v2", new() { Name = "newTool" }));

    // Wait up to 2 seconds for the notification to arrive
    var arrived = await Task.WhenAny(notificationReceived.Task, Task.Delay(2000)) == notificationReceived.Task;

    if (arrived)
    {
        Console.WriteLine($"│  notifications/tools/list_changed → RECEIVED ✅");
        var toolsAfter = await client.ListToolsAsync();
        Console.WriteLine($"│  Tools after  mutation : [{string.Join(", ", toolsAfter.Select(t => t.Name))}]");
    }
    else
    {
        Console.WriteLine($"│  notifications/tools/list_changed → NOT received ✅");
        Console.WriteLine($"│  (No persistent SSE stream in stateless mode — server cannot push)");
    }

    Console.WriteLine("└" + new string('─', 65));
    Console.WriteLine();

    await client.DisposeAsync();
    await app.StopAsync();
    await app.DisposeAsync();
}
