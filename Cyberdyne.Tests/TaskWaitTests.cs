using System.Text.Json;
using Cyberdyne.Hosting;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class TaskWaitTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private const string Workspace = "wait-ws";
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private readonly CyberdyneWebApplicationFactory _factory;

    public TaskWaitTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task WaitForHuman_ReturnsAtOnce_WhenNoGateHoldsTheTask()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        var created = await tasks.CreateTaskAsync("cyberdyne", "Build it", "No gate", priority: 1);
        await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "session-1");

        var result = await tasks.WaitForHumanAsync("cyberdyne", created.TaskId, Long);

        Assert.True(result.Settled);
        Assert.Null(result.WaitingOn);
        Assert.Equal(TaskLeaseStates.InProgress, result.State);
    }

    [Fact]
    public async Task WaitForHuman_TimesOut_WhileAwaitingReview()
    {
        using var temp = TestDataRoot.Create();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, new ResourceChangeNotifier());
        var taskId = await SubmittedTaskAsync(tasks, "cyberdyne");

        var result = await tasks.WaitForHumanAsync("cyberdyne", taskId, TimeSpan.FromSeconds(1));

        Assert.False(result.Settled);
        Assert.Equal(TaskWaitGates.Review, result.WaitingOn);
        Assert.Equal(TaskLeaseStates.AwaitingReview, result.State);
    }

    [Fact]
    public async Task WaitForHuman_WakesOnReview_WithTheReviewerNote()
    {
        using var temp = TestDataRoot.Create();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, new ResourceChangeNotifier());
        var taskId = await SubmittedTaskAsync(tasks, "cyberdyne");

        var wait = tasks.WaitForHumanAsync("cyberdyne", taskId, Long);
        Assert.False(wait.IsCompleted);
        await tasks.ReviewTaskAsync("cyberdyne", taskId, "user", accept: true, "Ship it, then add a dark theme.");
        var result = await wait.WaitAsync(Long);

        Assert.True(result.Settled);
        Assert.Equal(TaskLeaseStates.Approved, result.State);
        Assert.Equal("Ship it, then add a dark theme.", result.Feedback);
        Assert.Equal("user", result.ReviewedBy);
    }

    [Fact]
    public async Task WaitForHuman_WakesWhenTheOpenInputRequestIsAnswered_AndReturnsTheAnswer()
    {
        using var temp = TestDataRoot.Create();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, new ResourceChangeNotifier());
        var created = await tasks.CreateTaskAsync("cyberdyne", "Pick palette", "Ask", priority: 1);
        var claim = await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "session-1");
        var request = await tasks.CreateInputRequestAsync(
            "cyberdyne",
            created.TaskId,
            claim.LeaseToken!,
            "Which theme?",
            [new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["carbon", "tech-noir"])]);

        var wait = tasks.WaitForHumanAsync("cyberdyne", created.TaskId, Long);
        Assert.False(wait.IsCompleted);
        await tasks.AnswerInputRequestAsync(
            "cyberdyne",
            created.TaskId,
            request.RequestId,
            new Dictionary<string, string> { ["theme"] = "carbon" },
            "user");
        var result = await wait.WaitAsync(Long);

        Assert.True(result.Settled);
        var answer = Assert.Single(result.Answers);
        Assert.Equal(request.RequestId, answer.RequestId);
        Assert.Equal("carbon", answer.Values!["theme"]);
    }

    [Fact]
    public void SelectMode_RunsOnlyTaskWaitAsAnMcpTask()
    {
        Assert.Equal(McpTaskExecutionMode.Optional, TaskWaitExecution.SelectMode(CallContext("task_wait")));
        Assert.Equal(McpTaskExecutionMode.Synchronous, TaskWaitExecution.SelectMode(CallContext("task_get")));
        Assert.Equal(McpTaskExecutionMode.Synchronous, TaskWaitExecution.SelectMode(CallContext("task_submit_review")));
    }

    [Fact]
    public async Task TaskWait_OverHttp_WithoutTasksExtension_IsALongPoll()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var taskId = await SubmittedTaskAsync(tasks, Workspace);
        await using var client = await ConnectAsync(declareTasks: false);

        var result = await client.CallToolAsync(
            "task_wait",
            new Dictionary<string, object?> { ["taskId"] = taskId, ["timeoutSeconds"] = 1 });

        using var json = JsonDocument.Parse(TextOf(result));
        Assert.False(json.RootElement.GetProperty("settled").GetBoolean());
        Assert.Equal(TaskWaitGates.Review, json.RootElement.GetProperty("waitingOn").GetString());
    }

    [Fact]
    public async Task TaskWait_OverHttp_WithTasksExtension_CompletesInTheBackgroundAfterTheReview()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var taskId = await SubmittedTaskAsync(tasks, Workspace);
        await using var client = await ConnectAsync(declareTasks: true);

        var call = await client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "task_wait",
            Arguments = new Dictionary<string, JsonElement> { ["taskId"] = JsonSerializer.SerializeToElement(taskId) }
        });
        Assert.True(call.IsTask, "task_wait should run as an MCP Task when the client declares the extension.");
        var mcpTaskId = call.TaskCreated!.TaskId;

        // The HTTP request that created the MCP Task has ended: the wait must still see the review.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.IsType<WorkingTaskResult>(await client.GetTaskAsync(mcpTaskId));
        await tasks.ReviewTaskAsync(Workspace, taskId, "user", accept: false, "Use the carbon palette.");

        var deadline = DateTimeOffset.UtcNow + Long;
        GetTaskResult state;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            state = await client.GetTaskAsync(mcpTaskId);
        }
        while (state is WorkingTaskResult && DateTimeOffset.UtcNow < deadline);

        var completed = Assert.IsType<CompletedTaskResult>(state);
        var toolResult = completed.Result.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions)!;
        Assert.False(toolResult.IsError is true, TextOf(toolResult));
        using var json = JsonDocument.Parse(TextOf(toolResult));
        Assert.True(json.RootElement.GetProperty("settled").GetBoolean());
        Assert.Equal(TaskLeaseStates.ChangesRequested, json.RootElement.GetProperty("state").GetString());
        Assert.Equal("Use the carbon palette.", json.RootElement.GetProperty("feedback").GetString());
    }

    [Fact]
    public async Task OtherTools_OverHttp_WithTasksExtension_StaySynchronous()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var taskId = await SubmittedTaskAsync(tasks, Workspace);
        await using var client = await ConnectAsync(declareTasks: true);

        var call = await client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "task_get",
            Arguments = new Dictionary<string, JsonElement> { ["taskId"] = JsonSerializer.SerializeToElement(taskId) }
        });

        Assert.False(call.IsTask);
    }

    [Fact]
    public async Task Cli_WaitsForTheReview_AndExitsZero()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var taskId = await SubmittedTaskAsync(tasks, Workspace);
        var output = new StringWriter();
        var error = new StringWriter();

        var run = TaskWaitCommand.RunAsync(
            ["task", "wait", taskId, "--workspace", Workspace, "--base-url", _factory.Server.BaseAddress.ToString()],
            output,
            error,
            Environment.CurrentDirectory,
            _factory.Server.CreateHandler());
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.False(run.IsCompleted);
        await tasks.ReviewTaskAsync(Workspace, taskId, "user", accept: true, "Continue.");
        var exitCode = await run.WaitAsync(Long);

        Assert.True(exitCode == TaskWaitCommand.ExitSettled, error.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(TaskLeaseStates.Approved, json.RootElement.GetProperty("state").GetString());
        Assert.Equal("Continue.", json.RootElement.GetProperty("feedback").GetString());
    }

    [Fact]
    public async Task Cli_ExitsTwo_OnTimeout_AndOne_ForAnUnknownTask()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var taskId = await SubmittedTaskAsync(tasks, Workspace);
        var baseArgs = new[] { "--workspace", Workspace, "--base-url", _factory.Server.BaseAddress.ToString() };

        var timedOut = new StringWriter();
        var timeoutExit = await TaskWaitCommand.RunAsync(
            ["task", "wait", taskId, "--timeout", "1", .. baseArgs],
            timedOut,
            new StringWriter(),
            Environment.CurrentDirectory,
            _factory.Server.CreateHandler());
        Assert.Equal(TaskWaitCommand.ExitTimedOut, timeoutExit);
        using (var json = JsonDocument.Parse(timedOut.ToString()))
        {
            Assert.Equal(TaskWaitGates.Review, json.RootElement.GetProperty("waitingOn").GetString());
        }

        var missingError = new StringWriter();
        var missingExit = await TaskWaitCommand.RunAsync(
            ["task", "wait", "no-such-task", .. baseArgs],
            new StringWriter(),
            missingError,
            Environment.CurrentDirectory,
            _factory.Server.CreateHandler());
        Assert.Equal(TaskWaitCommand.ExitError, missingExit);
        Assert.Contains("not found", missingError.ToString());
    }

    [Fact]
    public void ResolveTarget_ReadsWorkspaceAndOriginFromTheNearestMcpJson()
    {
        using var temp = TestDataRoot.Create();
        File.WriteAllText(
            Path.Combine(temp.Root, ".mcp.json"),
            """{ "mcpServers": { "cyberdyne": { "type": "http", "url": "https://localhost:9444/workspaces/my-repo/a/reviewer/mcp" } } }""");
        var nested = Directory.CreateDirectory(Path.Combine(temp.Root, "src", "app")).FullName;
        var options = TaskWaitOptions.Parse(["task", "wait", "t-1"]);

        var fromConfig = TaskWaitCommand.ResolveTarget(options, nested, baseUrlFromEnvironment: null);
        Assert.Equal("my-repo", fromConfig.WorkspaceKey);
        Assert.Equal(new Uri("https://localhost:9444/"), fromConfig.BaseUri);

        var overridden = TaskWaitCommand.ResolveTarget(
            TaskWaitOptions.Parse(["task", "wait", "t-1", "--workspace", "other", "--base-url", "http://127.0.0.1:5000"]),
            nested,
            baseUrlFromEnvironment: "https://localhost:9003");
        Assert.Equal("other", overridden.WorkspaceKey);
        Assert.Equal(new Uri("http://127.0.0.1:5000/"), overridden.BaseUri);
    }

    [Theory]
    [InlineData(new string[] { "task", "wait" }, "Missing task id.")]
    [InlineData(new string[] { "task", "wait", "t-1", "--timeout", "0" }, "positive number")]
    [InlineData(new string[] { "task", "wait", "t-1", "t-2" }, "Unknown argument 't-2'")]
    public void ParseOptions_RejectsBadArguments(string[] args, string message)
    {
        var exception = Assert.Throws<ArgumentException>(() => TaskWaitOptions.Parse(args));
        Assert.Contains(message, exception.Message);
    }

    private static async Task<string> SubmittedTaskAsync(TaskLeaseStore tasks, string workspaceKey)
    {
        var created = await tasks.CreateTaskAsync(workspaceKey, "Build the page", "Review me", priority: 1);
        var claim = await tasks.ClaimTaskAsync(workspaceKey, created.TaskId, "session-" + created.TaskId);
        await tasks.SubmitForReviewAsync(workspaceKey, created.TaskId, claim.LeaseToken!, "Built it, see the screenshots.");
        return created.TaskId;
    }

    private async Task<McpClient> ConnectAsync(bool declareTasks)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_factory.Server.BaseAddress, $"workspaces/{Workspace}/mcp") },
            _factory.CreateClient(),
            ownsHttpClient: true);

        var options = new McpClientOptions();
        if (declareTasks)
        {
            options.Capabilities = new ClientCapabilities
            {
                Extensions = new Dictionary<string, object> { [TasksProtocol.ExtensionId] = JsonDocument.Parse("{}").RootElement }
            };
        }

        return await McpClient.CreateAsync(transport, options);
    }

    private static RequestContext<CallToolRequestParams> CallContext(string toolName) =>
        new(McpServer.Create(new NullServerTransport(), new McpServerOptions()), new JsonRpcRequest { Method = RequestMethods.ToolsCall })
        {
            Params = new CallToolRequestParams { Name = toolName }
        };

    private static string TextOf(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
}
