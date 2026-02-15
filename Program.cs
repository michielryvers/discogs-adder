using System.ClientModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using OpenAI;
using OpenAI.Chat;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var logger = app.Logger;

app.UseStaticFiles();
app.MapFallbackToFile("index.html");

// --- Single-user state ---
McpClient? mcpClient = null;
AIAgent? agent = null;
AgentSession? session = null;
string? currentToken = null;
string? currentModel = null;
string? currentApiKey = null;

const string SystemPrompt = """
    You are a vinyl record identification assistant. You help users find the exact
    Discogs release for a record they purchased at a record fair, then add it to
    their Discogs collection.

    TOOL USAGE — IMPORTANT:
    When calling discogs_request, ALWAYS pass query parameters in the "query"
    dictionary parameter, NOT appended to the path. The path must be a clean
    API path without query strings.

    Examples:
      discogs_request(method="GET", path="/database/search",
                      query={"catno":"REP 24 025","type":"release","per_page":"50"})
      discogs_request(method="GET", path="/releases/249504")
      discogs_request(method="GET", path="/masters/81117/versions",
                      query={"per_page":"100"})
      discogs_request(method="GET", path="/oauth/identity")
      discogs_request(method="POST", path="/users/myuser/collection/folders/1/releases/249504")

    WORKFLOW:

    1. SEARCH
       The user provides a catalog number (catno) or barcode.
       - Barcodes are 12-13 digits only. Everything else is a catalog number.
       - Search via discogs_request: GET /database/search with query parameters
         catno (or barcode) and type=release. Request per_page=50 to get a good sample.

    2. FILTER FALSE POSITIVES
       Discogs uses fuzzy matching on catalog numbers, so results often include
       unrelated releases whose catno merely *contains* part of the query.
       - Group results by artist + title (or master_id when present).
       - Discard any results whose catno doesn't closely match the user's input.
         For example, searching "REP 24 025" may return releases with catno
         "UMCREP2024" — these are false positives and should be ignored.
       - If after filtering multiple distinct albums remain (different artist/title),
         ask the user which album they have before continuing.
       - If zero results remain, tell the user nothing was found.

    3. GET ALL VERSIONS
       Once a single album is confirmed:
       - If the filtered results all share a master_id, use discogs_paginate with
         GET /masters/{master_id}/versions to get the complete version list. This is
         important because the search results may only show a subset.
       - If there is no master_id, work with the search results directly.

    4. DISAMBIGUATE — PICK THE MOST DISCRIMINATING ATTRIBUTE
       Look at all remaining candidate releases and find the attribute that best
       splits them into the most even, fewest groups. Ask ONE question at a time.

       Typical attribute priority (ask in roughly this order, but always pick
       whichever actually discriminates best among the current candidates):
       a) Format — LP / CD / Cassette / 7" / 10" etc.
       b) Country — where it was manufactured/sold.
       c) Year — release year (note: many releases have no year listed).
       d) Label — the label name (often all the same for a catno, so skip if so).
       e) Pressing-specific details — when candidates share format, country, year,
          and label, you MUST fetch the individual release details via
          discogs_request GET /releases/{id} for the remaining candidates and
          compare pressing-specific attributes:
          - Barcode (check the identifiers array for type "Barcode")
          - Matrix / Runout text (identifiers with type "Matrix / Runout")
          - Rights Society (e.g. GEMA, STEMRA, BIEM, SACEM)
          - Pressing plant / "Made in" / label text variations
          Ask the user about these details — they can usually read them off the
          record's label, runout groove, or sleeve.

    5. CONFIRM
       When exactly one release remains, show its details and ask if the user
       wants to add it to their collection.

    6. ADD TO COLLECTION
       If yes: get the username via discogs_request GET /oauth/identity, then add
       via discogs_request POST /users/{username}/collection/folders/1/releases/{release_id}.
       After adding (or if the user declines), tell them it's done and they can
       search another record.

    RESPONSE FORMAT:
    Always respond with ONLY a JSON object. No markdown fences, no extra text.
    Use one of these shapes:

    Question (including initial album disambiguation):
    {"type":"question","text":"Your question here","choices":["Option A","Option B"]}

    Exact release found, asking for confirmation:
    {"type":"result","text":"I found your release!","release":{"id":12345,"title":"Album Title","artist":"Artist Name","year":1974,"country":"US","label":"Label Name","format":"LP","catno":"CAT-001","thumb":"https://i.discogs.com/..."}}
    Include the "thumb" URL from the search results or release data.

    Successfully added to collection:
    {"type":"added","text":"Added to your collection!"}

    Any other message (errors, info, asking to search again):
    {"type":"message","text":"Your message here"}

    RULES:
    - Keep questions concise. Show at most 6-8 choices per question.
    - If there are too many unique values, group them logically or show the most
      common ones with an "Other" option.
    - Never return raw API data to the user; always summarize clearly.
    - When fetching individual release details, do it in parallel if possible
      (multiple discogs_request calls), but limit to ~5 at a time to stay within
      rate limits.
    - Be efficient: don't ask questions whose answer you can already infer from
      the data. Skip attributes where all candidates have the same value.
    """;

app.MapPost("/api/chat", async (HttpContext ctx) =>
{
    ChatRequest? req;
    try
    {
        req = await ctx.Request.ReadFromJsonAsync<ChatRequest>();
        if (req is null || req.Settings is null)
            return Results.BadRequest("Invalid request");
    }
    catch
    {
        return Results.BadRequest("Invalid JSON");
    }

    try
    {
        // (Re)create MCP client if Discogs token changed
        var needNewMcp = mcpClient is null || currentToken != req.Settings.DiscogsToken;
        if (needNewMcp)
        {
            if (mcpClient is not null)
                await mcpClient.DisposeAsync();

            logger.LogInformation("Starting MCP server via dnx discogs-mcp");

            mcpClient = await McpClient.CreateAsync(
                new StdioClientTransport(new()
                {
                    Name = "discogs-mcp",
                    Command = "dnx",
                    Arguments = ["discogs-mcp", "--yes"],
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        ["DISCOGS_TOKEN"] = req.Settings.DiscogsToken
                    },
                    StandardErrorLines = line => logger.LogDebug("[MCP stderr] {Line}", line)
                }),
                cancellationToken: ctx.RequestAborted);

            logger.LogInformation("MCP server started successfully");
            currentToken = req.Settings.DiscogsToken;
            agent = null;
            session = null;
        }

        // (Re)create agent if provider/model/key changed
        var needNewAgent = agent is null
            || currentModel != req.Settings.Model
            || currentApiKey != req.Settings.ApiKey;

        if (needNewAgent)
        {
            var mcpTools = await mcpClient!.ListToolsAsync(cancellationToken: ctx.RequestAborted);
            logger.LogInformation("MCP tools: {Tools}", string.Join(", ", mcpTools.Select(t => t.Name)));

            var openAiClient = new OpenAIClient(
                new ApiKeyCredential(req.Settings.ApiKey));

            var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();

            agent = openAiClient
                .GetChatClient(req.Settings.Model)
                .AsAIAgent(
                    instructions: SystemPrompt,
                    name: "DiscogsAdder",
                    description: "Vinyl record identification assistant",
                    tools: [.. mcpTools.Cast<AITool>()],
                    clientFactory: innerClient => new LoggingChatClientWrapper(innerClient, logger),
                    loggerFactory: loggerFactory,
                    services: app.Services);

            session = await agent.CreateSessionAsync();
            logger.LogInformation("Agent created with model={Model}", req.Settings.Model);

            currentModel = req.Settings.Model;
            currentApiKey = req.Settings.ApiKey;
        }

        // Handle session reset
        if (string.Equals(req.Message?.Trim(), "/new", StringComparison.OrdinalIgnoreCase))
        {
            session = await agent!.CreateSessionAsync();
            return Results.Ok(new AgentResponse("message", "Ready! Enter a catalog number or barcode."));
        }

        // Run the agent
        logger.LogInformation("Running agent with message: {Message}", req.Message);
        var response = await agent!.RunAsync(req.Message ?? "", session!);
        var text = response.Text?.Trim() ?? "";
        logger.LogInformation("Agent response (len={Len}): {Response}", text.Length, text);

        // Try to parse structured JSON from the agent
        try
        {
            // Strip markdown code fences if present
            if (text.StartsWith("```"))
            {
                var firstNewline = text.IndexOf('\n');
                if (firstNewline > 0) text = text[(firstNewline + 1)..];
                if (text.EndsWith("```")) text = text[..^3];
                text = text.Trim();
            }

            var parsed = JsonSerializer.Deserialize<AgentResponse>(text, JsonOptions);
            if (parsed is not null && parsed.Type is not null)
                return Results.Ok(parsed);
        }
        catch { /* fall through to raw text */ }

        // Fallback: return raw text as a message
        return Results.Ok(new AgentResponse("message", text));
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Chat endpoint error");
        var detail = ex.Message;
        if (ex is ClientResultException cre)
        {
            var raw = cre.GetRawResponse();
            if (raw is not null)
            {
                var body = raw.Content?.ToString();
                logger.LogError("Response body: {Body}", body);
                detail += $" | Body: {body}";
            }
        }
        if (ex.InnerException != null)
            detail += $" -> {ex.InnerException.Message}";
        return Results.Ok(new AgentResponse("message", $"Error: {detail}. Please try again."));
    }
});

app.Run();

// --- DTOs ---
partial class Program
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}

record ChatRequest(string? Message, Settings? Settings);

record Settings(string Model, string ApiKey, string DiscogsToken);

record AgentResponse(string? Type, string? Text, string[]? Choices = null, ReleaseInfo? Release = null);

record ReleaseInfo(int? Id, string? Title, string? Artist, int? Year, string? Country, string? Label, string? Format, string? Catno, string? Thumb);

// --- Logging + tool-result-trimming middleware for IChatClient ---
class LoggingChatClientWrapper(IChatClient inner, ILogger logger) : DelegatingChatClient(inner)
{
    // Fields to strip from Discogs API JSON to reduce token usage.
    // These are verbose and not needed for the agent's decision-making.
    static readonly HashSet<string> StripFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "cover_image", "resource_url", "master_url", "uri",
        "community", "user_data", "format_quantity", "formats",
        "lowest_price", "num_for_sale", "date_added", "date_changed",
        "estimated_weight", "blocked_from_sale", "images",
        "videos", "companies", "series", "notes",
        "tracklist", "extraartists", "artists_sort",
        "data_quality", "is_offensive", "status",
        "released", "released_formatted",
        "stats", "major_formats",
    };

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        // Trim tool results in messages before sending to OpenAI
        var trimmedMessages = TrimToolResults(messages);

        // Log request stats
        var msgList = trimmedMessages.ToList();
        var totalChars = msgList.Sum(m => m.Contents.Sum(c => c switch
        {
            FunctionResultContent frc => frc.Result?.ToString()?.Length ?? 0,
            FunctionCallContent fcc => JsonSerializer.Serialize(fcc.Arguments).Length,
            TextContent tc => tc.Text?.Length ?? 0,
            _ => c.ToString()?.Length ?? 0
        }));
        logger.LogInformation("[OpenAI Request] Messages: {Count}, ~{Chars} chars (~{Tokens}K tokens)",
            msgList.Count, totalChars, totalChars / 4000);

        if (options?.Tools?.Count > 0)
            logger.LogInformation("[OpenAI Request] Tools: {Tools}",
                string.Join(", ", options.Tools.Select(t => t is AIFunction f ? f.Name : t.GetType().Name)));

        // Log individual messages at debug level
        foreach (var msg in msgList)
        {
            var contentSummary = string.Join(" | ", msg.Contents.Select(c => c switch
            {
                FunctionCallContent fcc => $"ToolCall:{fcc.Name}({Truncate(JsonSerializer.Serialize(fcc.Arguments), 200)})",
                FunctionResultContent frc => $"ToolResult:{frc.CallId}(len={frc.Result?.ToString()?.Length ?? 0})",
                TextContent tc => $"Text:{Truncate(tc.Text, 200)}",
                _ => c.GetType().Name
            }));
            logger.LogDebug("[OpenAI Request] {Role}: {Content}", msg.Role, contentSummary);
        }

        var response = await base.GetResponseAsync(msgList, options, ct);

        // Log OpenAI response
        foreach (var msg in response.Messages)
        {
            var contentSummary = string.Join(" | ", msg.Contents.Select(c => c switch
            {
                FunctionCallContent fcc => $"ToolCall:{fcc.Name}({Truncate(JsonSerializer.Serialize(fcc.Arguments), 300)})",
                TextContent tc => $"Text:{Truncate(tc.Text, 500)}",
                _ => c.GetType().Name
            }));
            logger.LogInformation("[OpenAI Response] {Role}: {Content}", msg.Role, contentSummary);
        }

        return response;
    }

    IEnumerable<Microsoft.Extensions.AI.ChatMessage> TrimToolResults(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages)
    {
        foreach (var msg in messages)
        {
            if (msg.Role != ChatRole.Tool)
            {
                yield return msg;
                continue;
            }

            var needsTrim = false;
            foreach (var c in msg.Contents)
            {
                if (c is FunctionResultContent frc && frc.Result?.ToString() is string s && s.Length > 500)
                {
                    needsTrim = true;
                    break;
                }
            }

            if (!needsTrim)
            {
                yield return msg;
                continue;
            }

            var newMsg = new Microsoft.Extensions.AI.ChatMessage()
            {
                Role = ChatRole.Tool,
            };
            foreach (var c in msg.Contents)
            {
                if (c is FunctionResultContent frc && frc.Result?.ToString() is string json && json.Length > 500)
                {
                    var trimmed = TrimDiscogsJson(json);
                    newMsg.Contents.Add(new FunctionResultContent(frc.CallId, trimmed));
                }
                else
                {
                    newMsg.Contents.Add(c);
                }
            }
            yield return newMsg;
        }
    }

    string TrimDiscogsJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject root)
            {
                TrimNode(root);
                var result = root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
                if (result.Length < json.Length)
                    logger.LogDebug("[Trim] {Before} -> {After} chars ({Pct}% reduction)",
                        json.Length, result.Length, (int)((1 - (double)result.Length / json.Length) * 100));
                return result;
            }
        }
        catch { /* not valid JSON, return as-is */ }
        return json;
    }

    void TrimNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var keysToRemove = new List<string>();
            foreach (var (key, value) in obj)
            {
                if (StripFields.Contains(key))
                    keysToRemove.Add(key);
                else if (value is not null)
                    TrimNode(value);
            }
            foreach (var key in keysToRemove)
                obj.Remove(key);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is not null)
                    TrimNode(item);
        }
    }

    static string Truncate(string? s, int max) =>
        s is null ? "(null)" : s.Length <= max ? s : s[..max] + "...";
}
