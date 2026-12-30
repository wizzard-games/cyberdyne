using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class RulesEngineTests
{
    [Fact]
    public async Task Config_SupportsBareWorkflowArray_GlobalWorkspaceOverride_DisableAndErrors()
    {
        using var temp = TestDataRoot.Create();
        var options = new CyberdyneStorageOptions(temp.Root);
        var repoRoot = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Repo", "repo", repoRoot);
        var engine = new CyberdyneRulesEngine(options);

        // Global bare Workflow[] array
        File.WriteAllText(
            Path.Combine(temp.Root, "rules.json"),
            """
            [
              {
                "WorkflowName": "task.submit_review",
                "Rules": [
                  {
                    "RuleName": "RequireTests",
                    "ErrorMessage": "Global: provide testsRun.",
                    "Expression": "!string.IsNullOrWhiteSpace(task.TestsRun)"
                  },
                  {
                    "RuleName": "GlobalWarnOnly",
                    "ErrorMessage": "Global warning.",
                    "Expression": "false",
                    "Properties": { "effect": "warn" }
                  }
                ]
              }
            ]
            """);

        // Workspace wrapper overrides RequireTests and disables GlobalWarnOnly
        File.WriteAllText(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "inheritGlobal": true,
              "disabledRules": ["task.submit_review/GlobalWarnOnly"],
              "workflows": [
                {
                  "WorkflowName": "task.submit_review",
                  "Rules": [
                    {
                      "RuleName": "RequireTests",
                      "ErrorMessage": "Workspace override: testsRun required.",
                      "Expression": "!string.IsNullOrWhiteSpace(task.TestsRun)"
                    }
                  ]
                }
              ]
            }
            """);

        var taskMissingTests = new RuleTaskContext(
            "t1", "T1", "", TaskLeaseStates.InProgress, 0, null, null, null, [], null, null, null, [], 0, null, null);
        var eval = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskSubmitReview,
            new RuleCallerContext("mcp", "agent:wt", "codex"),
            taskMissingTests);

        Assert.False(eval.Allowed);
        Assert.Single(eval.Denials);
        Assert.Contains("Workspace override", eval.Denials[0].Message, StringComparison.Ordinal);
        Assert.Empty(eval.Warnings);

        var taskWithTests = taskMissingTests with { TestsRun = "12 passed" };
        var passEval = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskSubmitReview,
            new RuleCallerContext("mcp", "agent:wt", "codex"),
            taskWithTests);

        Assert.True(passEval.Allowed);
        Assert.Empty(passEval.Denials);

        // Broken JSON fails closed on gates
        File.WriteAllText(Path.Combine(repoRoot, ".cyberdyne", "rules.json"), "{ invalid json");
        var brokenEval = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskSubmitReview,
            new RuleCallerContext("mcp", "agent:wt", "codex"),
            taskWithTests);

        Assert.False(brokenEval.Allowed);
        Assert.Contains("RULES_CONFIG_INVALID", brokenEval.Denials.Select(d => d.RuleName));
    }

    [Fact]
    public async Task TaskReviewAcceptGate_BlocksMcpDesignSignOffAndHumanPathRules_AllowsUi()
    {
        using var temp = TestDataRoot.Create();
        var options = new CyberdyneStorageOptions(temp.Root);
        var repoRoot = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Repo", "repo", repoRoot);
        var engine = new CyberdyneRulesEngine(options);

        File.WriteAllText(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "task.review.accept",
                  "Rules": [
                    {
                      "RuleName": "DesignRequiresHumanSignOff",
                      "ErrorMessage": "Design tasks require human sign-off in the UI.",
                      "Expression": "!(caller.Channel == \"mcp\" && task.HasAttachmentRole(\"design\"))",
                      "Properties": { "effect": "deny", "doc": "/wiki/specs/loops.md" }
                    },
                    {
                      "RuleName": "HumanPathRuleRequiresUi",
                      "ErrorMessage": "Changes match a review: human Knowledge rule.",
                      "Expression": "!(caller.Channel == \"mcp\" && diff.HasReviewPolicy(\"human\"))",
                      "Properties": { "effect": "deny" }
                    }
                  ]
                }
              ]
            }
            """);

        var designTask = new RuleTaskContext(
            "t-design",
            "Design screen",
            "",
            TaskLeaseStates.AwaitingReview,
            0,
            null,
            null,
            null,
            [new RuleAttachmentContext("att-1", "mock.png", TaskAttachmentRoles.Design, "image/png", 100)],
            "Mockup attached",
            null,
            null,
            [],
            0,
            null,
            null);

        var mcpDesignResult = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskReviewAccept,
            new RuleCallerContext("mcp", "reviewer", "claude-code"),
            designTask);
        Assert.False(mcpDesignResult.Allowed);
        Assert.Contains("see /wiki/specs/loops.md", mcpDesignResult.Denials[0].Message, StringComparison.Ordinal);

        var uiDesignResult = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskReviewAccept,
            new RuleCallerContext("ui", "human", null),
            designTask);
        Assert.True(uiDesignResult.Allowed);

        var nonDesignTask = designTask with { Attachments = [] };
        var humanDiff = new RuleDiffContext(
            ["wwwroot/app.css"],
            1,
            4,
            1,
            [new RuleMatchedPathRule("css", "CSS Guidelines", "human", null, ["wwwroot/**"], ["wwwroot/app.css"])]);

        var mcpHumanRuleResult = await engine.EvaluateGateAsync(
            workspace,
            RulesWorkflows.TaskReviewAccept,
            new RuleCallerContext("mcp", "reviewer", "codex"),
            nonDesignTask,
            humanDiff);
        Assert.False(mcpHumanRuleResult.Allowed);
        Assert.Single(mcpHumanRuleResult.Denials);
    }

    [Fact]
    public async Task TaskWorkflowTools_EnforcesGatesViaMcpWorkspaceContext()
    {
        using var temp = TestDataRoot.Create();
        var options = new CyberdyneStorageOptions(temp.Root);
        var repoRoot = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));
        File.WriteAllText(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "task.submit_review",
                  "Rules": [
                    {
                      "RuleName": "RequireTests",
                      "ErrorMessage": "Provide testsRun before submitting for review.",
                      "Expression": "!string.IsNullOrWhiteSpace(task.TestsRun)"
                    }
                  ]
                },
                {
                  "WorkflowName": "task.review.accept",
                  "Rules": [
                    {
                      "RuleName": "ApprovalNeedsABranch",
                      "ErrorMessage": "Bind a branch before approval.",
                      "Expression": "caller.Channel == \"ui\" && !string.IsNullOrWhiteSpace(task.Branch)"
                    }
                  ]
                }
              ]
            }
            """);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<WorkspaceStore>();
        services.AddSingleton<CyberdyneRulesEngine>();
        services.AddSingleton<RulesViewRenderer>();
        services.AddSingleton<GitRepoInspector>();
        services.AddSingleton<KnowledgeIndexService>();
        services.AddSingleton<KnowledgePathRuleService>();
        using var sp = services.BuildServiceProvider();

        var store = sp.GetRequiredService<WorkspaceStore>();
        await store.CreateWorkspaceAsync("Repo", "repo", repoRoot);
        var tasks = temp.CreateTaskLeaseStore();

        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.RouteValues = new RouteValueDictionary { ["workspaceKey"] = "repo" };
        var mcpContext = new McpWorkspaceContext(new FixedHttpContextAccessor(httpContext));

        var created = await tasks.CreateTaskAsync("repo", "Design UI", "Mockup");
        var claim = await tasks.ClaimTaskAsync(new ClaimTaskRequest("repo", created.TaskId, "antigravity:wt"));

        // Submit without testsRun -> blocked by task.submit_review rule
        var submitEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskWorkflowTools.task_submit_review(
                created.TaskId,
                claim.LeaseToken!,
                "Mockup ready",
                tasks,
                mcpContext,
                CancellationToken.None));
        Assert.Contains("Provide testsRun", submitEx.Message, StringComparison.Ordinal);

        // Attach design PNG and submit with testsRun -> succeeds
        var pngPath = Path.Combine(repoRoot, "screen.png");
        await File.WriteAllBytesAsync(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2]);
        await tasks.AddAttachmentAsync(
            "repo",
            created.TaskId,
            "screen.png",
            new MemoryStream(await File.ReadAllBytesAsync(pngPath)),
            "image/png",
            "Mockup",
            "antigravity:wt",
            TaskAttachmentRoles.Design);

        await TaskWorkflowTools.task_submit_review(
            created.TaskId,
            claim.LeaseToken!,
            "Mockup ready",
            tasks,
            mcpContext,
            CancellationToken.None,
            testsRun: "Rendered PNG");

        // An agent cannot accept at all. The widget button is the user, and it obeys the same rules as the web UI.
        var acceptEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskWorkflowTools.task_review(
                created.TaskId,
                "codex-reviewer",
                "accept",
                tasks,
                mcpContext,
                CancellationToken.None));
        Assert.Contains("Only the user can approve", acceptEx.Message, StringComparison.Ordinal);
        var widgetEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpAppUiTools.ui_task_action(created.TaskId, " Approve ", tasks, mcpContext, CancellationToken.None));
        Assert.Contains("Bind a branch before approval", widgetEx.Message, StringComparison.Ordinal);

        // MCP reject -> still allowed
        await TaskWorkflowTools.task_review(
            created.TaskId,
            "codex-reviewer",
            "reject",
            tasks,
            mcpContext,
            CancellationToken.None,
            note: "Adjust spacing.");
        var rejected = await tasks.GetTaskAsync("repo", created.TaskId);
        Assert.Equal(TaskLeaseStates.ChangesRequested, rejected!.State);

        // A Task approved in advance still obeys the approval rules: a rule that refuses leaves it to the user.
        var mine = await tasks.CreateTaskAsync("repo", "Mine", "", reviewSetting: "none", requestedByUser: true);
        Assert.True(mine.IsPreApproved);
        var mineClaim = await tasks.ClaimTaskAsync(new ClaimTaskRequest("repo", mine.TaskId, "codex:wt"));
        await TaskWorkflowTools.task_submit_review(
            mine.TaskId, mineClaim.LeaseToken!, "Done", tasks, mcpContext, CancellationToken.None, testsRun: "All");
        Assert.Equal(TaskLeaseStates.AwaitingReview, (await tasks.GetTaskAsync("repo", mine.TaskId))!.State);
    }

    [Fact]
    public async Task KnowledgeIndexRules_EnrichTagsPropertiesAndDiagnostics_WithoutMutatingFiles()
    {
        using var temp = TestDataRoot.Create();
        var options = new CyberdyneStorageOptions(temp.Root);
        var repoRoot = Path.Combine(temp.Root, "repo");
        var kbRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));
        Directory.CreateDirectory(Path.Combine(kbRoot, "wiki", "specs"));

        var specMarkdown = """
            ---
            type: spec
            title: Example Spec
            description: Needs review and auto-tags.
            status: draft
            ---
            # Example Spec

            Body text mentioning security checklist.
            """;
        var specPath = Path.Combine(kbRoot, "wiki", "specs", "example.md");
        await File.WriteAllTextAsync(specPath, specMarkdown);

        File.WriteAllText(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "knowledge.index",
                  "Rules": [
                    {
                      "RuleName": "TagDraftSpecs",
                      "Expression": "doc.Kind == \"spec\" && doc.Status == \"draft\"",
                      "Properties": {
                        "addTags": ["spec", "needs-review"],
                        "setProperties": {
                          "review_bucket": "spec-triage"
                        },
                        "diagnosticMessage": "Draft spec needs sign-off.",
                        "diagnosticSeverity": "warning",
                        "diagnosticCode": "SPEC_DRAFT"
                      }
                    },
                    {
                      "RuleName": "DeriveSecurityBucket",
                      "Expression": "doc.BodyText.Contains(\"security\", System.StringComparison.OrdinalIgnoreCase)",
                      "Actions": {
                        "OnSuccess": {
                          "Name": "OutputExpression",
                          "Context": {
                            "Expression": "\"sec-\" + doc.Kind"
                          }
                        }
                      },
                      "Properties": {
                        "targetProperty": "auto_lane"
                      }
                    }
                  ]
                }
              ]
            }
            """);

        Directory.CreateDirectory(Path.Combine(kbRoot, "views"));
        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "views", "props.md"),
            """
            ---
            type: view
            title: Props
            cyberdyne_resource: cyberdyne://views/props
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select c.concept as document_id, null as block_id, 'none' as selector,
                (select value from properties p where p.concept = c.concept and p.name = 'review_bucket') as review_bucket,
                (select value from properties p where p.concept = c.concept and p.name = 'auto_lane') as auto_lane
              from concepts c
              where c.type = 'spec'
            cyberdyne_row: "{{review_bucket}}|{{auto_lane}}"
            ---
            # Props
            """);

        var rulesEngine = new CyberdyneRulesEngine(options);
        var indexService = new KnowledgeIndexService(options, rulesEngine);
        var renderer = new KnowledgeQueryViewRenderer(indexService);
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync(
            "Repo",
            "repo",
            repoRoot,
            new WorkspaceKnowledgeConfig
            {
                Libraries = [new WorkspaceKnowledgeLibrary("kb", kbRoot)]
            });

        var summary = await indexService.RebuildWorkspaceAsync(workspace);
        Assert.Equal("indexed", summary.State);

        var tagModel = await indexService.GetTagModelAsync(workspace, KnowledgeTagSort.Name);
        Assert.Contains(tagModel.Roots, r => r.Tag.Key == "needs-review");
        Assert.Contains(tagModel.Roots, r => r.Tag.Key == "spec");

        var propsRendered = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/props");
        Assert.Contains("spec-triage|sec-spec", propsRendered, StringComparison.Ordinal);

        var diagnostics = await indexService.GetDiagnosticsAsync(workspace, code: "SPEC_DRAFT");
        var diag = Assert.Single(diagnostics);
        Assert.Equal("warning", diag.Severity);
        Assert.Equal("rules", diag.Source);

        // Source markdown file on disk stays untouched
        Assert.Equal(specMarkdown, await File.ReadAllTextAsync(specPath));
    }

    [Fact]
    public async Task RulesViewResource_RendersActiveMergedRuleset()
    {
        using var temp = TestDataRoot.Create();
        var options = new CyberdyneStorageOptions(temp.Root);
        var repoRoot = Path.Combine(temp.Root, "repo");
        var kbRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));
        await File.WriteAllTextAsync(Path.Combine(kbRoot, "PLAN.md"), "---\ntype: wiki\ntitle: Plan\n---\n# Plan\n");

        File.WriteAllText(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "task.review.accept",
                  "Rules": [
                    {
                      "RuleName": "DesignRequiresHumanSignOff",
                      "ErrorMessage": "Human sign-off required.",
                      "Expression": "!(caller.Channel == \"mcp\" && task.HasAttachmentRole(\"design\"))",
                      "Properties": { "effect": "deny", "doc": "/wiki/specs/loops.md" }
                    }
                  ]
                }
              ]
            }
            """);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<WorkspaceStore>();
        services.AddSingleton<CyberdyneRulesEngine>();
        services.AddSingleton<RulesViewRenderer>();
        services.AddSingleton<KnowledgeIndexService>();
        services.AddSingleton<KnowledgeQueryViewRenderer>();
        using var sp = services.BuildServiceProvider();

        var store = sp.GetRequiredService<WorkspaceStore>();
        await store.CreateWorkspaceAsync(
            "Repo",
            "repo",
            repoRoot,
            new WorkspaceKnowledgeConfig
            {
                Libraries = [new WorkspaceKnowledgeLibrary("kb", kbRoot)]
            });

        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.RouteValues = new RouteValueDictionary { ["workspaceKey"] = "repo" };
        var mcpContext = new McpWorkspaceContext(new FixedHttpContextAccessor(httpContext));

        var resource = await WorkspaceResources.WorkspaceQueryView(
            "rules",
            store,
            sp.GetRequiredService<KnowledgeQueryViewRenderer>(),
            mcpContext,
            CancellationToken.None);

        Assert.Equal("cyberdyne://views/rules", resource.Uri);
        Assert.Contains("# Workspace Rules", resource.Text, StringComparison.Ordinal);
        Assert.Contains("## task.review.accept", resource.Text, StringComparison.Ordinal);
        Assert.Contains("DesignRequiresHumanSignOff [workspace] (enabled)", resource.Text, StringComparison.Ordinal);
        Assert.Contains("/wiki/specs/loops.md", resource.Text, StringComparison.Ordinal);
    }
}
