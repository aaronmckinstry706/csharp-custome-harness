using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OllamaHarness.Agent;
using OllamaHarness.Ollama;
using OllamaHarness.Tools;

namespace OllamaHarness.Tests;

/// <summary>Fake Ollama: replays queued NDJSON bodies and records request bodies.</summary>
internal sealed class FakeOllama : HttpMessageHandler
{
    public readonly Queue<string> Responses = new();
    public readonly List<JsonNode> Requests = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Responses.Dequeue(), Encoding.UTF8, "application/x-ndjson"),
        };
    }

    public static string Text(string text, int promptTokens) =>
        string.Join('\n', text
            .Select(c => JsonSerializer.Serialize(new { message = new { role = "assistant", content = c.ToString() }, done = false }))
            .Append(JsonSerializer.Serialize(new { message = new { role = "assistant", content = "" }, done = true, prompt_eval_count = promptTokens, eval_count = text.Length })));

    public static string ToolCall(string name, object args, int promptTokens) =>
        JsonSerializer.Serialize(new { message = new { role = "assistant", content = "", tool_calls = new[] { new { function = new { name, arguments = args } } } }, done = false }) + "\n" +
        JsonSerializer.Serialize(new { message = new { role = "assistant", content = "" }, done = true, prompt_eval_count = promptTokens, eval_count = 10 });
}

/// <summary>Tool whose result depends on how often it ran; counts executions.</summary>
internal sealed class CountingTool(string name, bool mutates, Func<int, string> result) : ITool
{
    public int Calls;
    public string Name => name;
    public string Description => name;
    public JsonElement ParametersSchema { get; } = ToolArgs.Schema("""{"type":"object","properties":{}}""");
    public bool Mutates => mutates;
    public Task<string> InvokeAsync(JsonElement arguments, CancellationToken ct) => Task.FromResult(result(++Calls));
}

public sealed class RepeatGuardTests
{
    private static (ChatAgent, FakeOllama, StringWriter) Make(params ITool[] tools)
    {
        var fake = new FakeOllama();
        var client = new OllamaClient(new HttpClient(fake) { BaseAddress = new Uri("http://fake/") });
        var registry = new ToolRegistry();
        foreach (var t in tools) registry.Register(t);
        var output = new StringWriter();
        return (new ChatAgent(client, registry, "m", output), fake, output);
    }

    private static string LastToolResult(FakeOllama fake, int request) =>
        (string)fake.Requests[request]["messages"]!.AsArray().Last(m => (string)m!["role"]! == "tool")!["content"]!;

    [Fact]
    public async Task IdenticalFailingCall_IsNotRerun_ArgOrderIgnored_TurnStopsAfterThreeRepeats()
    {
        var bad = new CountingTool("lookup", false, _ => "error: unknown id #12");
        var (agent, fake, output) = Make(bad);
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1, b = "x" }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { b = "x", a = 1 }, 10)); // same call, other key order
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1, b = "x" }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1, b = "x" }, 10));

        await agent.RunTurnAsync("go", CancellationToken.None);

        Assert.Equal(1, bad.Calls);
        Assert.Equal(4, fake.Requests.Count); // 4th repeat answered, then stopped without another model request
        Assert.StartsWith("error: this exact call already failed 1 time(s) in this turn", LastToolResult(fake, 2));
        Assert.StartsWith("error: this exact call already failed 2 time(s)", LastToolResult(fake, 3));
        Assert.Contains("[stopping turn: the model repeated failing tool calls 3 times]", output.ToString());
    }

    [Fact]
    public async Task DifferentArgs_RunNormally()
    {
        var bad = new CountingTool("lookup", false, n => n == 1 ? "error: nope" : "found");
        var (agent, fake, _) = Make(bad);
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1 }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 2 }, 10));
        fake.Responses.Enqueue(FakeOllama.Text("ok", 10));
        await agent.RunTurnAsync("go", CancellationToken.None);
        Assert.Equal(2, bad.Calls);
        Assert.Equal("found", LastToolResult(fake, 2));
    }

    [Fact]
    public async Task SuccessfulMutation_ClearsFailures_SoBuildCanRunAgain()
    {
        var build = new CountingTool("build", false, n => n == 1 ? "error: build FAILED" : "build succeeded");
        var edit = new CountingTool("replace", true, _ => "ok: edited");
        var (agent, fake, _) = Make(build, edit);
        fake.Responses.Enqueue(FakeOllama.ToolCall("build", new { }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("replace", new { path = "A.cs" }, 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("build", new { }, 10));
        fake.Responses.Enqueue(FakeOllama.Text("done", 10));

        await agent.RunTurnAsync("fix it", CancellationToken.None);

        Assert.Equal(2, build.Calls);
        Assert.Equal("build succeeded", LastToolResult(fake, 3));
    }

    [Fact]
    public async Task FailuresDoNotCarryAcrossTurns()
    {
        var bad = new CountingTool("lookup", false, _ => "error: nope");
        var (agent, fake, _) = Make(bad);
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1 }, 10));
        fake.Responses.Enqueue(FakeOllama.Text("gave up", 10));
        fake.Responses.Enqueue(FakeOllama.ToolCall("lookup", new { a = 1 }, 10));
        fake.Responses.Enqueue(FakeOllama.Text("gave up again", 10));
        await agent.RunTurnAsync("one", CancellationToken.None);
        await agent.RunTurnAsync("two", CancellationToken.None);
        Assert.Equal(2, bad.Calls);
    }

    [Theory]
    [InlineData("""{"b":1,"a":{"d":[2,{"z":1,"y":2}],"c":null}}""", """{"a":{"c":null,"d":[2,{"y":2,"z":1}]},"b":1}""")]
    [InlineData("""{}""", """{}""")]
    public void CanonicalJson_SortsKeysRecursively(string input, string expected) =>
        Assert.Equal(expected, ChatAgent.CanonicalJson(JsonDocument.Parse(input).RootElement));
}

public sealed class ChatAgentTests : IDisposable
{
    private readonly TestWorkspace _t = new();
    public void Dispose() => _t.Dispose();

    private (ChatAgent, FakeOllama, StringWriter) Make(int numCtx, int keep)
    {
        var fake = new FakeOllama();
        var client = new OllamaClient(new HttpClient(fake) { BaseAddress = new Uri("http://fake/") });
        var tools = new ToolRegistry().Register(new ReadFileTool(_t.Ws));
        var output = new StringWriter();
        var agent = new ChatAgent(client, tools, "m", output) { NumCtx = numCtx, KeepRecentToolResults = keep };
        return (agent, fake, output);
    }

    [Fact]
    public async Task ToolLoop_StreamsText_SendsNumCtx_AndToolResult()
    {
        _t.Write("f.txt", "secret\n");
        var (agent, fake, output) = Make(numCtx: 4096, keep: 3);
        fake.Responses.Enqueue(FakeOllama.ToolCall("read_file", new { path = "f.txt" }, 100));
        fake.Responses.Enqueue(FakeOllama.Text("done", 150));

        await agent.RunTurnAsync("read f.txt", CancellationToken.None);

        Assert.Contains("done\n", output.ToString());
        Assert.Equal(4096, (int)fake.Requests[0]["options"]!["num_ctx"]!);
        var second = fake.Requests[1]["messages"]!.AsArray();
        Assert.Equal("tool", (string)second[^1]!["role"]!);
        Assert.Equal("read_file", (string)second[^1]!["tool_name"]!);
        Assert.Equal("1\tsecret\n", (string)second[^1]!["content"]!);
        Assert.Null(second[^1]!["elided_form"]); // harness-only field never serialized
    }

    [Fact]
    public async Task OldToolResults_ElidedOnceContextCrossesThreshold()
    {
        _t.Write("big.txt", string.Concat(Enumerable.Repeat("0123456789\n", 50)));
        var (agent, fake, _) = Make(numCtx: 1000, keep: 1);
        // Reported prompt sizes: 300, 400 (< 700 threshold), 800 (> 700) -> elide before 4th request.
        fake.Responses.Enqueue(FakeOllama.ToolCall("read_file", new { path = "big.txt" }, 300));
        fake.Responses.Enqueue(FakeOllama.ToolCall("read_file", new { path = "big.txt", start_line = 2 }, 400));
        fake.Responses.Enqueue(FakeOllama.ToolCall("read_file", new { path = "big.txt", start_line = 3 }, 800));
        fake.Responses.Enqueue(FakeOllama.Text("ok", 400));

        await agent.RunTurnAsync("go", CancellationToken.None);

        string[] ToolContents(int req) => fake.Requests[req]["messages"]!.AsArray()
            .Where(m => (string)m!["role"]! == "tool").Select(m => (string)m!["content"]!).ToArray();

        Assert.All(ToolContents(2), c => Assert.DoesNotContain("[elided", c)); // below threshold: untouched
        var last = ToolContents(3);
        Assert.Equal(3, last.Length);
        Assert.StartsWith("[elided to save context: read_file({\"path\":\"big.txt\"})", last[0]);
        Assert.StartsWith("[elided", last[1]);
        Assert.StartsWith(" 3\t0123456789", last[2]); // newest kept
    }

    [Fact]
    public async Task FailedTurn_RollsBackHistory()
    {
        var (agent, fake, _) = Make(numCtx: 4096, keep: 3);
        fake.Responses.Enqueue("{\"error\":\"model not found\"}");
        await Assert.ThrowsAsync<OllamaException>(() => agent.RunTurnAsync("hi", CancellationToken.None));
        Assert.Empty(agent.History);
    }
}
