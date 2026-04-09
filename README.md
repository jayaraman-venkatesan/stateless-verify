# SdkTestApp — Stateless `listChanged` Capability Fix

Verification app for the bug fix that prevents `listChanged: true` from being
advertised in the `initialize` response when the MCP server is configured in
stateless HTTP mode.

Issue - [#1486](https://github.com/modelcontextprotocol/csharp-sdk/issues/1486)

---

## The Bug

When configuring an MCP server with `Stateless = true`:

```csharp
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<MyTools>()
    .WithResources<MyResources>()
    .WithPrompts<MyPrompts>();
```

The `initialize` response incorrectly advertised `listChanged: true` for all
three capability types:

```json
{
  "capabilities": {
    "prompts": { "listChanged": true },
    "resources": { "listChanged": true },
    "tools": { "listChanged": true }
  }
}
```

### Why this is wrong

`listChanged: true` is a promise to the client that the server **will send**
`notifications/tools/list_changed`, `notifications/prompts/list_changed`, and
`notifications/resources/list_changed` during the session when its primitive
lists change.

In stateless mode, each HTTP request creates a brand-new server instance that
is torn down after the response. There is no persistent session and no
persistent SSE connection — so the server is **physically incapable** of
sending unsolicited notifications to the client. Advertising `listChanged: true`
is a lie the client will arm itself to listen for and never hear.

The expected response is:

```json
{
  "capabilities": {
    "prompts": {},
    "resources": {},
    "tools": {}
  }
}
```

The capability objects themselves remain — the server still supports
tools/prompts/resources — but the `listChanged` key is omitted, signalling that
change notifications will never be sent.

---

## Root Cause

In `McpServerImpl.cs`, each `Configure*` method unconditionally sets
`listChanged = true` whenever a primitive collection is provided:

```csharp
// ConfigureTools (same pattern in ConfigurePrompts, ConfigureResources)
var listChanged = toolsCapability?.ListChanged;

if (tools is not null)
{
    // ... wires up handlers ...
    listChanged = true;  // ← runs unconditionally, even in stateless mode
}

ServerCapabilities.Tools.ListChanged = listChanged;
```

The existing stateless guard at line ~102 only skips **wiring up the event
handlers** that would fire notifications — it never went back to correct the
capability flag that was already set to `true`.

---

## The Fix

**File:** `src/ModelContextProtocol.Core/Server/McpServerImpl.cs`

A single block added in the constructor, right before the existing stateless
notification-registration guard:

```csharp
// In stateless mode, the server cannot send unsolicited notifications,
// so listChanged should not be advertised.
if (transport is StreamableHttpServerTransport { Stateless: true })
{
    if (ServerCapabilities.Tools is not null)
        ServerCapabilities.Tools.ListChanged = null;
    if (ServerCapabilities.Prompts is not null)
        ServerCapabilities.Prompts.ListChanged = null;
    if (ServerCapabilities.Resources is not null)
        ServerCapabilities.Resources.ListChanged = null;
}

// Now that everything has been configured, subscribe to any necessary notifications.
if (transport is not StreamableHttpServerTransport streamableHttpTransport || streamableHttpTransport.Stateless is false)
{
    Register(ServerOptions.ToolCollection, NotificationMethods.ToolListChangedNotification);
    Register(ServerOptions.PromptCollection, NotificationMethods.PromptListChangedNotification);
    Register(ServerOptions.ResourceCollection, NotificationMethods.ResourceListChangedNotification);
    ...
}
```

Setting `ListChanged = null` (not `false`) is intentional. The serializer is
configured with `DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull`,
so `null` omits the key entirely from the JSON — producing `"tools": {}` rather
than `"tools": { "listChanged": false }`.

---

## Why Not Fix Inside Each `Configure*` Method?

The alternative approach would have been to guard the `listChanged = true`
assignment inside each of the three methods:

```csharp
// In ConfigureTools, ConfigurePrompts, ConfigureResources — three places
if (tools is not null && _sessionTransport is not StreamableHttpServerTransport { Stateless: true })
{
    listChanged = true;
}
```

This was deliberately rejected for the following reasons:

### 1. The existing stateless logic is already co-located in the constructor

The constructor already has a single block (line ~102) that handles **all**
stateless-related side effects together:

```
[constructor]
  ConfigureTools()       ← sets listChanged = true
  ConfigurePrompts()     ← sets listChanged = true
  ConfigureResources()   ← sets listChanged = true
  ...
  ── stateless block ──────────────────────────────────
  │  suppress listChanged flags   ← our fix (new)
  │  skip notification handlers   ← already existed
  ─────────────────────────────────────────────────────
```

A future reader sees every stateless behaviour change in one place. With the
alternative, they would have to hunt across three separate methods to understand
what stateless mode suppresses.

### 2. Fewer touch points, smaller diff

The constructor fix changes **one location**. The alternative requires changing
three separate methods (`ConfigureTools`, `ConfigurePrompts`,
`ConfigureResources`), each of which is already a large, complex method
responsible for building handler pipelines. Adding transport-awareness to each
of them increases the surface area of the change without adding clarity.

### 3. The `Configure*` methods are transport-agnostic by design

Their job is to wire up handlers and set capability flags based on what has
been registered. Injecting transport-specific branching into them would be a
design leak — those methods should not need to know about the transport type.
The constructor is the right place to reconcile capabilities with transport
constraints after the handlers have been configured.

---

## Test Added

**File:** `tests/ModelContextProtocol.AspNetCore.Tests/StatelessServerTests.cs`

```csharp
[Fact]
public async Task StatelessMode_DoesNotAdvertise_ListChangedCapabilities()
{
    Builder.Services.AddMcpServer()
        .WithHttpTransport(options => { options.Stateless = true; })
        .WithTools([McpServerTool.Create(() => "result", new() { Name = "myTool" })])
        .WithPrompts([McpServerPrompt.Create(() => new GetPromptResult(), new() { Name = "myPrompt" })])
        .WithResources([McpServerResource.Create(() => new ReadResourceResult(), new() { UriTemplate = "resource://test" })]);

    _app = Builder.Build();
    _app.MapMcp();
    await _app.StartAsync(TestContext.Current.CancellationToken);

    HttpClient.DefaultRequestHeaders.Accept.Add(new("application/json"));
    HttpClient.DefaultRequestHeaders.Accept.Add(new("text/event-stream"));

    await using var client = await ConnectMcpClientAsync();

    Assert.Null(client.ServerCapabilities.Tools?.ListChanged);
    Assert.Null(client.ServerCapabilities.Prompts?.ListChanged);
    Assert.Null(client.ServerCapabilities.Resources?.ListChanged);
}
```

A stateful regression test was deliberately **not added** because:

- The stateful `listChanged: true` behaviour is existing, untouched code
- It is already covered by `McpServerOptionsSetupTests`
- `StatelessServerTests` is the wrong home for stateful assertions

---

## Running This Verification App

The app starts two servers (stateless and stateful), sends a real `initialize`
request to each, and also performs a live tool-mutation test to confirm that
notifications are sent in stateful mode and silently dropped in stateless mode.

```bash
cd samples/SdkTestApp
dotnet run
```

### Section 1 — initialize response capabilities

Verifies that `listChanged` is absent from stateless capabilities and present
in stateful capabilities.

### Section 2 — live tool list change notification

Adds a tool to the server's live collection while a client is connected.
Confirms that:

- **Stateful** — `notifications/tools/list_changed` is received by the client
  (persistent SSE stream exists)
- **Stateless** — no notification arrives (no persistent stream, no channel to
  push through)

This section demonstrates _why_ advertising `listChanged: true` in stateless
mode is misleading: even if the server wanted to send the notification, there
is no mechanism to deliver it.
