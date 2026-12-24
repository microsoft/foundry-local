// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Prompts;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Models;

[Trait("Category", "Unit")]
public sealed class ModelByomCommandTests
{
    [Theory]
    [InlineData("--supports-tool-calling")]
    [InlineData("--supports-reasoning")]
    public void Register_Help_ExposesOptionalCapabilityMetadata(string optionName)
    {
        var command = ModelCommandTree.BuildRegisterCommand(_ => throw new InvalidOperationException());

        Assert.Contains(command.Options, option => option.Name == optionName);
    }

    [Fact]
    public void Register_Help_ExplainsRequiredTasksAndCompatibleFormat()
    {
        var command = ModelCommandTree.BuildRegisterCommand(_ => throw new InvalidOperationException());
        var task = command.Options.Single(option => option.Name == "--task");

        Assert.Contains("Required", task.Description);
        Assert.Contains("ONNX Runtime GenAI", command.Description);
        Assert.Contains("not arbitrary", command.Description);
        Assert.Contains("interactive text terminal", task.Description);
        Assert.Contains("does not enable 'foundry run'", task.Description);
        foreach (var choice in ModelCommandTree.RegistrationTaskChoices)
        {
            Assert.Contains(choice, task.Description);
        }
    }

    [Fact]
    public void Unregister_Help_ExplainsAliasScopeAndExplicitConfirmation()
    {
        var command = ModelCommandTree.BuildUnregisterCommand(_ => throw new InvalidOperationException());

        Assert.Contains("alias removes all matching IDs", command.Description);
        Assert.Contains("exact ID removes only", command.Description);
        Assert.Contains("preserving all files", command.Description);
        Assert.Contains("Required", command.Options.Single(option => option.Name == "--yes").Description);
    }

    [Theory]
    [InlineData(0, "coding")]
    [InlineData(1, "chat-completion")]
    [InlineData(2, "vision-language-chat")]
    [InlineData(3, "automatic-speech-recognition")]
    [InlineData(4, "embeddings")]
    [InlineData(5, "ranking")]
    [InlineData(6, "decision")]
    public async Task Register_MissingTask_InteractiveText_SelectsFromAllowedTasks(int choice, string task)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var scriptedPrompts = new TestPromptService()
            .EnqueueSelect(task).EnqueueSelect("Yes").EnqueueSelect("No");
        var prompts = new RecordingRegistrationPromptService(scriptedPrompts);

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", directory.FullPath, "local:1"]);

        Assert.NotEmpty(prompts.ChoicesPerSelection);
        var taskChoices = prompts.ChoicesPerSelection[0].Cast<string>().ToArray();
        Assert.Equal(
            ["coding", "chat-completion", "vision-language-chat", "automatic-speech-recognition", "embeddings",
                "ranking", "decision"],
            taskChoices);
        Assert.Equal(task, taskChoices[choice]);
        Assert.Equal(3, prompts.ChoicesPerSelection.Count);
        Assert.All(prompts.ChoicesPerSelection.Skip(1),
            choices => Assert.Equal(["No", "Yes"], choices.Cast<string>()));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["Select the model task:", "Does the model support tool calling?", "Does the model support reasoning?"],
            scriptedPrompts.PromptsAsked);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata => metadata.Task == task &&
                metadata.SupportsToolCalling == true && metadata.SupportsReasoning == false),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Register_ExplicitTask_InteractiveText_SelectsBothCapabilities(
        bool toolCalling, bool reasoning)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var scriptedPrompts = new TestPromptService()
            .EnqueueSelect(toolCalling ? "Yes" : "No").EnqueueSelect(reasoning ? "Yes" : "No");
        var prompts = new RecordingRegistrationPromptService(scriptedPrompts);

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion"]);

        Assert.Equal(2, prompts.ChoicesPerSelection.Count);
        Assert.All(prompts.ChoicesPerSelection,
            choices => Assert.Equal(["No", "Yes"], choices.Cast<string>()));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["Does the model support tool calling?", "Does the model support reasoning?"],
            scriptedPrompts.PromptsAsked);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata => metadata.Task == "chat-completion" &&
                metadata.SupportsToolCalling == toolCalling && metadata.SupportsReasoning == reasoning),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Register_InteractiveText_SpectreSelectsCapabilitiesWithArrowKeys(
        bool toolCalling, bool reasoning)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var console = new TestConsole().Interactive();
        foreach (var answer in new[] { toolCalling, reasoning })
        {
            if (answer)
            {
                console.Input.PushKey(ConsoleKey.DownArrow);
            }
            console.Input.PushKey(ConsoleKey.Enter);
        }
        var prompts = new SpectrePromptService(console, () => true);

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion"]);

        Assert.Equal(0, result.ExitCode);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == toolCalling && metadata.SupportsReasoning == reasoning),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("--supports-tool-calling", "true", false)]
    [InlineData("--supports-tool-calling", "false", true)]
    [InlineData("--supports-tool-calling", null, false)]
    [InlineData("--supports-reasoning", "true", false)]
    [InlineData("--supports-reasoning", "false", true)]
    [InlineData("--supports-reasoning", null, false)]
    public async Task Register_OneExplicitCapability_InteractiveText_SelectsOnlyOmittedCapability(
        string option, string? value, bool answer)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var scriptedPrompts = new TestPromptService().EnqueueSelect(answer ? "Yes" : "No");
        var prompts = new RecordingRegistrationPromptService(scriptedPrompts);
        var args = new List<string>
        {
            "model", "register", directory.FullPath, "local:1", "--task", "chat-completion", option,
        };
        if (value is not null)
        {
            args.Add(value);
        }
        var explicitToolCalling = option == "--supports-tool-calling";
        var explicitValue = value is null || bool.Parse(value);

        var result = await InvokeByomAsync(catalog, prompts, true, args.ToArray());

        Assert.Equal(["No", "Yes"], Assert.Single(prompts.ChoicesPerSelection).Cast<string>());
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(explicitToolCalling
            ? "Does the model support reasoning?"
            : "Does the model support tool calling?", Assert.Single(scriptedPrompts.PromptsAsked));
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == (explicitToolCalling ? explicitValue : answer) &&
                metadata.SupportsReasoning == (explicitToolCalling ? answer : explicitValue)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Register_BothExplicitCapabilities_InteractiveText_NeverPrompts(
        bool toolCalling, bool reasoning)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var prompts = new TestPromptService();

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion",
                "--supports-tool-calling", toolCalling.ToString(), "--supports-reasoning", reasoning.ToString()]);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(prompts.PromptsAsked);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == toolCalling && metadata.SupportsReasoning == reasoning),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Register_OmittedCapabilities_NoninteractiveOrJson_PreservesNullWithoutPrompting(
        bool json, bool interactive)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var prompts = new TestPromptService();

        var result = await InvokeByomAsync(catalog, prompts, interactive,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion"], json);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(prompts.PromptsAsked);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == null && metadata.SupportsReasoning == null),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Register_MissingTask_NoninteractiveOrJson_NeverPrompts(bool json, bool interactive)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var prompts = new TestPromptService();
        var result = await InvokeByomAsync(catalog, prompts, interactive,
            ["model", "register", directory.FullPath, "local:1"], json);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(prompts.PromptsAsked);
        await catalog.DidNotReceive().RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("chat-completion", "foundry run local:1")]
    [InlineData("vision-language-chat", "foundry run local:1")]
    [InlineData("coding", "foundry run local:1")]
    [InlineData("embeddings", "foundry model info local:1")]
    [InlineData("automatic-speech-recognition", "foundry transcribe --model local:1")]
    [InlineData("ranking", "foundry rank local:1 --question \"Best response?\" --answer \"First\" --answer \"Second\"")]
    [InlineData("decision", "foundry decide local:1 --noul \"decision=Should this proceed?\"")]
    public async Task Register_Json_ReportsSeparateFieldsAndTaskAppropriateNextCommand(string task, string nextCommand)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, directory.FullPath);
        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "register", relativePath, "local:1", "--task", task, "--output", "json"]);

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("local:1", root.GetProperty("id").GetString());
        Assert.Equal("local", root.GetProperty("alias").GetString());
        Assert.Equal(directory.FullPath, root.GetProperty("folder").GetString());
        Assert.Equal(task, root.GetProperty("task").GetString());
        Assert.False(root.GetProperty("filesCopied").GetBoolean());
        Assert.True(root.GetProperty("folderRetained").GetBoolean());
        Assert.Equal(nextCommand, root.GetProperty("nextCommand").GetString());
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata => metadata.Task == task),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Unregister_MultipleAliasMatches_RequiresYesWithoutPrompting(bool json, bool interactive)
    {
        var catalog = LocalCatalog();
        var prompts = new TestPromptService();
        var result = await InvokeByomAsync(catalog, prompts, interactive,
            ["model", "unregister", "local"], json);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--yes", result.Json);
        Assert.Contains("local:1", result.Json);
        Assert.Contains("local:2", result.Json);
        Assert.Empty(prompts.PromptsAsked);
        await catalog.DidNotReceive().UnregisterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unregister_MultipleAliasMatches_Interactive_ShowsIdsAndConfirms(bool confirm)
    {
        var catalog = LocalCatalog();
        var prompts = new TestPromptService().EnqueueConfirm(confirm);

        var result = await InvokeByomAsync(catalog, prompts, true, ["model", "unregister", "local"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("local:1", result.Text);
        Assert.Contains("local:2", result.Text);
        Assert.Single(prompts.PromptsAsked);
        if (confirm)
        {
            await catalog.Received(1).UnregisterAsync("local:1", Arg.Any<CancellationToken>());
            await catalog.Received(1).UnregisterAsync("local:2", Arg.Any<CancellationToken>());
        }
        else
        {
            await catalog.DidNotReceive().UnregisterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData("local", true, 2)]
    [InlineData("local:1", false, 1)]
    public async Task Unregister_Json_ReportsActualRemovedIds(string model, bool yes, int count)
    {
        var catalog = LocalCatalog();
        var prompts = new TestPromptService();
        var args = new List<string> { "model", "unregister", model, "--output", "json" };
        if (yes)
        {
            args.Add("--yes");
        }

        var result = await InvokeByomAsync(catalog, prompts, false, args.ToArray());

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("filesPreserved").GetBoolean());
        Assert.Equal(count, root.GetProperty("removedIds").GetArrayLength());
        Assert.Equal("local:1", root.GetProperty("removedIds")[0].GetString());
        Assert.Empty(prompts.PromptsAsked);
        await catalog.DidNotReceive().UnregisterAsync("local", Arg.Any<CancellationToken>());
        await catalog.Received(1).UnregisterAsync("local:1", Arg.Any<CancellationToken>());
        await catalog.Received(count - 1).UnregisterAsync("local:2", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_LaterFailure_ReportsCompletedAndUnattemptedIds()
    {
        var catalog = LocalCatalog();
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([
                LocalVariant("local", "local:1"),
                LocalVariant("local", "local:2"),
                LocalVariant("local", "local:3"),
            ]);
        catalog.UnregisterAsync("local:2", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new FoundryException(ErrorCode.InvalidArgument,
                "Model is loaded.", "Unload it before retrying.")));
        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "unregister", "local", "--yes", "--output", "json"]);

        Assert.Equal(2, result.ExitCode);
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal("local:1", Assert.Single(root.GetProperty("removedIds").EnumerateArray()).GetString());
        Assert.Equal("local:2", root.GetProperty("failedId").GetString());
        Assert.Equal("local:3", Assert.Single(root.GetProperty("notAttemptedIds").EnumerateArray()).GetString());
        Assert.True(root.GetProperty("filesPreserved").GetBoolean());
        Assert.Equal("INVALID_ARGUMENT", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("Unload", root.GetProperty("error").GetProperty("hint").GetString());
        await catalog.Received(1).UnregisterAsync("local:1", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().UnregisterAsync("local:3", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_LoadedAliasMember_RejectsBeforeRemovingAnyRegistration()
    {
        var catalog = LocalCatalog();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns([
            new ModelListItem { Alias = "local", Id = "local:2", DisplayName = "Local", Source = "Local" },
        ]);
        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "unregister", "local", "--yes", "--output", "json"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("local:2", result.Json);
        Assert.Contains("No registrations were removed", string.Join(" ", result.Json.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        Assert.Contains("unload", result.Json);
        await catalog.DidNotReceive().UnregisterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_Cancellation_PreservesExitCodeAndProgress()
    {
        var catalog = LocalCatalog();
        catalog.UnregisterAsync("local:2", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException()));

        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "unregister", "local", "--yes", "--output", "json"]);

        Assert.Equal(130, result.ExitCode);
        using var document = JsonDocument.Parse(result.Json);
        var root = document.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal("local:2", root.GetProperty("failedId").GetString());
        Assert.Equal("local:1", Assert.Single(root.GetProperty("removedIds").EnumerateArray()).GetString());
        Assert.Empty(root.GetProperty("notAttemptedIds").EnumerateArray());
    }

    private static IModelCatalogService RegistrationCatalog()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>())
            .Returns(Detail("local", "local:1"));
        return catalog;
    }

    private sealed class RecordingRegistrationPromptService(TestPromptService prompts) : IPromptService
    {
        public List<System.Collections.IEnumerable> ChoicesPerSelection { get; } = [];

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices,
            CancellationToken cancellationToken = default) where T : notnull
        {
            var materialized = choices.ToArray();
            ChoicesPerSelection.Add(materialized);
            return prompts.SelectAsync(title, materialized, cancellationToken);
        }

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            prompts.ConfirmAsync(question, cancellationToken);

        public Task<string> TextInputAsync(string prompt, string? placeholder = null,
            CancellationToken cancellationToken = default) =>
            prompts.TextInputAsync(prompt, placeholder, cancellationToken);
    }

    private static IModelCatalogService LocalCatalog()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([
                LocalVariant("local", "local:1"),
                LocalVariant("local", "local:1"),
                LocalVariant("local", "local:2"),
                new ModelVariantRow { Alias = "local", VariantName = "public:1", VariantId = "public:1", Source = "Public" },
            ]);
        return catalog;
    }

    private static ModelVariantRow LocalVariant(string alias, string id) => new()
    {
        Alias = alias,
        VariantName = id,
        VariantId = id,
        Source = "Local",
    };

    [Fact]
    public async Task Unregister_ExactCanonicalId_TakesPrecedenceOverAlias()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([LocalVariant("local", "local:1"), LocalVariant("local:1", "other:1")]);

        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "unregister", "local:1", "--output", "json"]);

        Assert.Equal(0, result.ExitCode);
        await catalog.Received(1).UnregisterAsync("local:1", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().UnregisterAsync("other:1", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("LOCAL:1")]
    [InlineData("public:1")]
    [InlineData("missing")]
    public async Task Unregister_WithoutExactLocalIdOrAlias_DoesNotUnregister(string model)
    {
        var catalog = LocalCatalog();

        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "unregister", model, "--yes", "--output", "json"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("MODEL_NOT_FOUND", result.Json);
        await catalog.DidNotReceive().UnregisterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static async Task<(int ExitCode, string Text, string Json)> InvokeByomAsync(
        IModelCatalogService catalog, IPromptService prompts, bool interactive, string[] args, bool json = false)
    {
        args = json ? [.. args, "--output", "json"] : args;
        var console = new TestConsole();
        console.Profile.Width = 240;
        var writer = new StringWriter();
        ServiceProvider Factory(OutputMode mode)
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(prompts);
            services.AddSingleton<IOutputRenderer>(mode == OutputMode.Json
                ? new JsonRenderer(writer)
                : new Foundry.Cli.Output.TextRenderer(console, writer));
            return services.BuildServiceProvider();
        }
        var root = Program.BuildRootCommand(Factory);
        var model = root.Subcommands.Single(command => command.Name == "model");
        model.Subcommands.Remove(model.Subcommands.Single(command => command.Name == "register"));
        model.Subcommands.Remove(model.Subcommands.Single(command => command.Name == "unregister"));
        model.Add(ModelCommandTree.BuildRegisterCommand(Factory, () => interactive));
        model.Add(ModelCommandTree.BuildUnregisterCommand(Factory, () => interactive));
        var exitCode = await Program.InvokeAsync(args, errorWriter: writer, rootCommand: root);
        return (exitCode, console.Output, writer.ToString().Trim());
    }

    [Fact]
    public async Task Register_ForwardsPathIdAndMetadata()
    {
        using var directory = new ModelDirectory();
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.RegisterAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ModelRegistrationMetadata>(),
                Arg.Any<CancellationToken>())
            .Returns(Detail("my-local-model", "my-local-model:1"));

        var (exitCode, console, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            [
                "model", "register", directory.FullPath, "my-local-model:1",
                "--task", "chat-completion",
                "--display-name", "My Local Model",
                "--device", "cpu",
                "--execution-provider", "CPUExecutionProvider",
                "--context-length", "4096",
            ]);

        Assert.Equal(0, exitCode);
        Assert.Contains("my-local-model:1", console.Output);
        await catalog.Received(1).RegisterAsync(
            directory.FullPath,
            "my-local-model:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.Task == "chat-completion" &&
                metadata.DisplayName == "My Local Model" &&
                metadata.DeviceType == "CPU" &&
                metadata.ExecutionProvider == "CPUExecutionProvider" &&
                metadata.ContextLength == 4096),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("true", "false")]
    [InlineData("false", "true")]
    [InlineData("true", null)]
    [InlineData(null, "false")]
    public async Task Register_ForwardsOptionalCapabilities(string? toolCalling, string? reasoning)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var args = new List<string>
        {
            "model", "register", directory.FullPath, "local:1", "--task", "chat-completion",
        };
        if (toolCalling is not null)
        {
            args.AddRange(["--supports-tool-calling", toolCalling]);
        }
        if (reasoning is not null)
        {
            args.AddRange(["--supports-reasoning", reasoning]);
        }

        var result = await InvokeByomAsync(catalog, new TestPromptService(), false, args.ToArray());

        Assert.Equal(0, result.ExitCode);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == (toolCalling == null ? (bool?)null : bool.Parse(toolCalling)) &&
                metadata.SupportsReasoning == (reasoning == null ? (bool?)null : bool.Parse(reasoning))),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_CapabilityFlagsWithoutValues_EnableBothCapabilities()
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();
        var prompts = new TestPromptService();

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion",
                "--supports-tool-calling", "--supports-reasoning"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(prompts.PromptsAsked);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Is<ModelRegistrationMetadata>(metadata =>
                metadata.SupportsToolCalling == true && metadata.SupportsReasoning == true),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("--supports-tool-calling")]
    [InlineData("--supports-reasoning")]
    public async Task Register_InvalidCapability_RejectsBeforeCallingCatalog(string optionName)
    {
        using var directory = new ModelDirectory();
        var catalog = RegistrationCatalog();

        var result = await InvokeByomAsync(catalog, new TestPromptService(), false,
            ["model", "register", directory.FullPath, "local:1", "--task", "chat-completion",
                optionName, "invalid"]);

        Assert.NotEqual(0, result.ExitCode);
        await catalog.DidNotReceive().RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_RelativePath_ResolvesAgainstCliWorkingDirectoryWithoutCopyingAssets()
    {
        using var directory = new ModelDirectory();
        var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, directory.FullPath);
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>())
            .Returns(Detail("local", "local:1"));

        var (exitCode, _, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            ["model", "register", relativePath, "local:1", "--task", "chat-completion"]);

        Assert.Equal(0, exitCode);
        await catalog.Received(1).RegisterAsync(directory.FullPath, "local:1",
            Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>());
        Assert.Equal("{}", File.ReadAllText(Path.Combine(directory.FullPath, "genai_config.json")));
        Assert.Single(Directory.GetFiles(directory.FullPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Register_MissingAssets_InteractiveWithoutTask_RejectsBeforePrompting(bool missingDirectory)
    {
        using var directory = new ModelDirectory();
        var modelPath = missingDirectory ? Path.Combine(directory.FullPath, "missing") : directory.FullPath;
        File.Delete(Path.Combine(directory.FullPath, "genai_config.json"));
        var catalog = RegistrationCatalog();
        var prompts = new TestPromptService();

        var result = await InvokeByomAsync(catalog, prompts, true,
            ["model", "register", modelPath, "local:1"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(prompts.PromptsAsked);
        Assert.Contains(missingDirectory ? "Model directory" : "Required model configuration", result.Json);
        if (!missingDirectory)
        {
            Assert.Contains("genai_config.json", result.Json);
        }
        await catalog.DidNotReceive().RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Register_MissingAssets_ReportsResolvedPathWithoutCallingCatalog(bool missingDirectory)
    {
        using var directory = new ModelDirectory();
        var resolvedPath = missingDirectory ? Path.Combine(directory.FullPath, "missing") : directory.FullPath;
        File.Delete(Path.Combine(directory.FullPath, "genai_config.json"));
        var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, resolvedPath);
        var catalog = Substitute.For<IModelCatalogService>();

        var (exitCode, _, jsonWriter) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            ["--output", "json", "model", "register", relativePath, "local:1", "--task", "chat-completion"]);

        Assert.Equal(2, exitCode);
        using var document = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains(resolvedPath, error.GetProperty("message").GetString());
        if (!missingDirectory)
        {
            Assert.Contains("genai_config.json", error.GetProperty("message").GetString());
        }
        await catalog.DidNotReceive().RegisterAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<ModelRegistrationMetadata>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unregister_ForwardsAliasOrModelId()
    {
        var catalog = LocalCatalog();

        var (exitCode, console, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            ["model", "unregister", "local:1"]);

        Assert.Equal(0, exitCode);
        Assert.Contains("local:1", console.Output);
        await catalog.Received(1).UnregisterAsync(
            "local:1",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Register_WithoutTask_ExitsTwoWithoutCallingCatalog()
    {
        var catalog = Substitute.For<IModelCatalogService>();

        var (exitCode, _, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            ["model", "register", @"C:\models\my-local-model", "my-local-model:1"]);

        Assert.Equal(2, exitCode);
        await catalog.DidNotReceive().RegisterAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<ModelRegistrationMetadata>(),
            Arg.Any<CancellationToken>());
    }

    private sealed class ModelDirectory : IDisposable
    {
        public string FullPath { get; } = Path.Combine(Path.GetTempPath(), $"foundry-byom-{Guid.NewGuid():N}");

        public ModelDirectory()
        {
            Directory.CreateDirectory(FullPath);
            File.WriteAllText(Path.Combine(FullPath, "genai_config.json"), "{}");
        }

        public void Dispose() => Directory.Delete(FullPath, recursive: true);
    }

    private static ModelDetail Detail(string alias, string id) => new()
    {
        Alias = alias,
        Id = id,
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Cpu,
        Cached = true,
    };
}
