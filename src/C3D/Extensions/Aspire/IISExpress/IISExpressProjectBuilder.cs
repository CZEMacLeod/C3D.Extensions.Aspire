using Aspire.Hosting.ApplicationModel;
using C3D.Extensions.Aspire.IISExpress.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace C3D.Extensions.Aspire.IISExpress;

internal static class IISExpressProjectBuilder
{
    public static async Task BuildAsync(
        IISExpressProjectResource resource,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var logger = services.GetRequiredService<ResourceLoggerService>().GetLogger(resource);
        var buildCommand = await ResolveBuildCommandAsync(resource.BuildCommand, cancellationToken);
        ProcessStartInfo startInfo = new(buildCommand)
        {
            WorkingDirectory = resource.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in resource.BuildArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        logger.LogInformation("Building {ProjectPath} with {Command}", resource.ProjectPath, buildCommand);

        using Process process = new() { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start build command '{resource.BuildCommand}'.");
        }

        using var cancellationRegistration = cancellationToken.Register(() =>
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

        var outputTask = LogOutputAsync(process.StandardOutput, logger, LogLevel.Information, cancellationToken);
        var errorTask = LogOutputAsync(process.StandardError, logger, LogLevel.Warning, cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await Task.WhenAll(outputTask, errorTask);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Build command '{resource.BuildCommand}' exited with code {process.ExitCode}.");
        }

        logger.LogInformation("Build completed for {ProjectPath}", resource.ProjectPath);
    }

    private static async Task<string> ResolveBuildCommandAsync(string command, CancellationToken cancellationToken)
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

        using var cancellationRegistration = cancellationToken.Register(() =>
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

    private static async Task LogOutputAsync(StreamReader reader, ILogger logger, LogLevel level, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            logger.Log(level, "{BuildOutput}", line);
        }
    }
}
