using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting;
using C3D.Extensions.Aspire.IISExpress.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace C3D.Extensions.Aspire.IISExpress;

internal static class IISExpressProjectBuilder
{
    public static async Task<string> ResolveBuildCommandAsync(string command, CancellationToken cancellationToken)
    {
        if (!string.Equals(command, "MSBuild.exe", StringComparison.OrdinalIgnoreCase))
        {
            return command;
        }

        var pathMatch = Environment.GetEnvironmentVariable("PATH")?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), command))
            .FirstOrDefault(File.Exists);
        if (pathMatch is not null)
        {
            return pathMatch;
        }

        var vswherePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio",
            "Installer",
            "vswhere.exe");
        if (!File.Exists(vswherePath))
        {
            throw new InvalidOperationException(
                "Could not locate MSBuild.exe. Install Visual Studio or Visual Studio Build Tools with MSBuild.");
        }

        using Process process = new()
        {
            StartInfo = new(vswherePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = @"-latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe"
            }
        };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start Visual Studio locator '{vswherePath}'.");
        }

        using var _ = cancellationToken.Register(
            () =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }
            });

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;

        var msbuildPath = output
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(File.Exists);

        return process.ExitCode is 0 && msbuildPath is not null
            ? msbuildPath
            : throw new InvalidOperationException(
                $"Could not locate MSBuild.exe using Visual Studio locator. {error.Trim()}");
    }

    public static async Task WaitForBuildCompletionAsync(IResource buildResource, IServiceProvider services, CancellationToken cancellationToken)
    {
        var buildEvent = await services.GetRequiredService<ResourceNotificationService>()
            .WaitForResourceAsync(
                buildResource.Name,
                resourceEvent => resourceEvent.Snapshot.State?.Text is { } state
                    && KnownResourceStates.TerminalStates.Contains(state),
                cancellationToken);

        if (buildEvent.Snapshot.ExitCode is not 0)
        {
            throw new InvalidOperationException(
                $"Build resource '{buildResource.Name}' failed with exit code {buildEvent.Snapshot.ExitCode?.ToString() ?? "unknown"}.");
        }
    }

    public static IResourceBuilder<IISExpressProjectResource> AddRebuildCommand(
        this IResourceBuilder<IISExpressProjectResource> projectResource,
        IResourceBuilder<ExecutableResource> rebuilderResource)
    {
        var project = projectResource.Resource;
        var rebuilder = rebuilderResource.Resource;

        return projectResource.WithCommand(
            KnownResourceCommands.RebuildCommand,
            "Rebuild",
            async context =>
            {
                var commandService = context.Services.GetRequiredService<ResourceCommandService>();
                var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
                var state = notifications.TryGetCurrentState(project.Name, out var currentEvent)
                    ? currentEvent.Snapshot.State?.Text
                    : null;
                var shouldRestart = state == KnownResourceStates.Running
                    || state == KnownResourceStates.Starting
                    || string.IsNullOrEmpty(state);

                if ((state == KnownResourceStates.Running || state == KnownResourceStates.Starting)
                    && await commandService.ExecuteCommandAsync(project, KnownResourceCommands.StopCommand, context.CancellationToken)
                        is { } stopResult && !stopResult.Success)
                {
                    return stopResult;
                }

                var loggerService = context.Services.GetRequiredService<ResourceLoggerService>();
                var logger = loggerService.GetLogger(project);
                var buildOutput = new BuildOutputCollector();
                using var logForwardingCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                var logForwardingTask = ForwardBuildOutputAsync(rebuilder, loggerService, logger, buildOutput, logForwardingCts.Token);
                var logForwardingStopped = false;

                async Task StopLogForwardingAsync()
                {
                    if (!logForwardingStopped)
                    {
                        await logForwardingCts.CancelAsync();
                        try
                        {
                            await logForwardingTask;
                        }
                        catch (OperationCanceledException) when (logForwardingCts.IsCancellationRequested)
                        {
                        }

                        logForwardingStopped = true;
                    }
                }

                async Task<ExecuteCommandResult> FinishAsync(ExecuteCommandResult result)
                {
                    await StopLogForwardingAsync();
                    return AttachBuildOutput(result, buildOutput.GetOutput());
                }

                var rebuildStarted = false;
                using var buildTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                buildTimeoutCts.CancelAfter(TimeSpan.FromMinutes(10));

                try
                {
                    if (await commandService.ExecuteCommandAsync(rebuilder, KnownResourceCommands.StartCommand, context.CancellationToken)
                        is { } buildStartResult && !buildStartResult.Success)
                    {
                        return await FinishAsync(buildStartResult);
                    }

                    rebuildStarted = true;
                    await WaitForBuildCompletionAsync(rebuilder, context.Services, buildTimeoutCts.Token);

                    return shouldRestart
                        && await commandService.ExecuteCommandAsync(project, KnownResourceCommands.StartCommand, context.CancellationToken)
                            is { } startResult && !startResult.Success
                        ? await FinishAsync(startResult)
                        : await FinishAsync(CommandResults.Success(
                            shouldRestart
                                ? $"Rebuilt and restarted '{project.Name}'."
                                : $"Rebuilt '{project.Name}'.",
                            buildOutput.GetOutput()));
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                {
                    return rebuildStarted
                        && await commandService.ExecuteCommandAsync(rebuilder, KnownResourceCommands.StopCommand, CancellationToken.None)
                            is { } stopResult2 && !stopResult2.Success
                        ? await FinishAsync(CommandResults.Failure(
                            $"Build timed out, but the build resource could not be stopped: {stopResult2.Message}"))
                        : await FinishAsync(CommandResults.Failure("Build timed out."));
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    return rebuildStarted
                        && await commandService.ExecuteCommandAsync(rebuilder, KnownResourceCommands.StopCommand, CancellationToken.None)
                            is { } stopResult3 && !stopResult3.Success
                        ? await FinishAsync(CommandResults.Failure(
                            $"The build was canceled, but the build resource could not be stopped: {stopResult3.Message}"))
                        : await FinishAsync(CommandResults.Canceled());
                }
                catch (InvalidOperationException exception)
                {
                    return await FinishAsync(CommandResults.Failure(exception.Message));
                }
                finally
                {
                    await StopLogForwardingAsync();
                }
            },
            new()
            {
                Description = "Build the project and restart IIS Express.",
                IconName = "ArrowSync",
                IconVariant = IconVariant.Regular,
                UpdateState = context =>
                    context.ResourceSnapshot.State?.Text is { } state && KnownResourceStates.BuildableStates.Contains(state)
                        ? ResourceCommandState.Enabled
                        : ResourceCommandState.Disabled
            });
    }

    private static async Task ForwardBuildOutputAsync(IResource buildResource, ResourceLoggerService loggerService, ILogger logger, BuildOutputCollector buildOutput, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var batch in loggerService.WatchAsync(buildResource)
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false))
            {
                foreach (var line in batch)
                {
                    buildOutput.Append(line.Content);
                    if (line.IsErrorMessage)
                    {
                        logger.LogWarning("[build] {BuildOutput}", line.Content);
                    }
                    else
                    {
                        logger.LogInformation("[build] {BuildOutput}", line.Content);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static ExecuteCommandResult AttachBuildOutput(ExecuteCommandResult result, string output) =>
        result.Data is not null || string.IsNullOrWhiteSpace(output)
            ? result
            : new()
              {
                  Success = result.Success,
                  Canceled = result.Canceled,
                  Message = result.Message,
                  Data = new CommandResultData
                  {
                      Value = output,
                      Format = CommandResultFormat.Text
                  }
              };

    private sealed class BuildOutputCollector
    {
        private const int MaxBuildOutputLineCount = 200;
        private readonly List<string> _lines = [];
        private int _droppedLineCount;

        public void Append(string line)
        {
            if (_lines.Count == MaxBuildOutputLineCount)
            {
                _lines.RemoveAt(0);
                _droppedLineCount++;
            }

            _lines.Add($"[build] {line}");
        }

        public string GetOutput()
        {
            var output = new List<string>(_lines.Count + 1);
            if (_droppedLineCount > 0)
            {
                output.Add($"[build] Output truncated to last {MaxBuildOutputLineCount} lines. {_droppedLineCount} earlier lines omitted.");
            }

            output.AddRange(_lines);
            return string.Join(Environment.NewLine, output);
        }
    }
}
