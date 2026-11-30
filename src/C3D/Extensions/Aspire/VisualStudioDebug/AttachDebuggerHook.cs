using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using C3D.Extensions.Aspire.VisualStudioDebug.Annotations;
using C3D.Extensions.VisualStudioDebug;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace C3D.Extensions.Aspire.VisualStudioDebug;

internal class AttachDebuggerHook : BackgroundService
{
    private readonly ILogger logger;
    private readonly ResourceNotificationService resourceNotificationService;
    private readonly IDistributedApplicationEventing distributedApplicationEventing;
    private readonly IOptions<DebuggerHookOptions> options;
    private readonly VisualStudioInstances visualStudioInstances;
    private readonly IServiceProvider serviceProvider;

    public AttachDebuggerHook(
        ILogger<AttachDebuggerHook> logger,
        ResourceNotificationService resourceNotificationService,
        IDistributedApplicationEventing distributedApplicationEventing,
        IOptions<DebuggerHookOptions> options,
        VisualStudioInstances visualStudioInstances,
        IServiceProvider serviceProvider
        )
    {
        this.logger = logger;
        this.resourceNotificationService = resourceNotificationService;
        this.distributedApplicationEventing = distributedApplicationEventing;
        this.options = options;
        this.visualStudioInstances = visualStudioInstances;
        this.serviceProvider = serviceProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Waiting for processes to debug");

        await foreach (var notification in resourceNotificationService
            .WatchAsync(stoppingToken)
            .WithCancellation(stoppingToken))
        {
            if (notification.Resource is ExecutableResource resource &&
                resource.HasAnnotationOfType<DebugAttachAnnotation>(a =>
                    a.DebugMode is DebugMode.VisualStudio))
            {
                try
                {
                    var state = notification.Snapshot.State?.Text;
                    if (KnownResourceStates.TerminalStates.Contains(state))
                    {
                        await DebugDetachAsync(notification, resource, stoppingToken);
                    }
                    else if (notification.Snapshot.Properties
                            .SingleOrDefault(prop => prop.Name == "executable.pid")?.Value
                        is int processId && processId > 0)
                    {
                        var annotation = resource.Annotations.OfType<DebugAttachAnnotation>().Last();
                        if (annotation.TargetProcessId.HasValue &&
                            annotation.TargetProcessId != processId)
                        {
                            await DebugDetachAsync(notification, resource, stoppingToken);
                        }

                        if (annotation.DebuggerProcessId is null)
                        {
                            await DebugAttachAsync(notification, resource, stoppingToken);
                        }
                    }
                }
                catch (Exception e)
                {
                    logger.LogError(e, "An error occurred trying to attach debugger for {name}: {message}", resource.Name, e.Message);
                }
            }
        }
    }

    private async Task DebugDetachAsync(ResourceEvent notification, ExecutableResource resource, CancellationToken stoppingToken)
    {
        if (resource.TryGetLastAnnotation<DebugAttachAnnotation>(out var annotation) && annotation.DebuggerProcessId.HasValue)
        {
            var context = new DebugDetachExecutionContext()
            {
                Resource = resource,
                Annotation = annotation,
                ServiceProvider = serviceProvider,
                State = notification.Snapshot.State
            };

            await distributedApplicationEventing.PublishAsync(new Events.BeforeDebugDetachEvent(context), stoppingToken);

            logger.LogDebug("Resetting debug state for {name} as state is {state}", resource.Name, context.State?.Text);
            // reset the debugger process id when the process exits so we re-attach on next start
            annotation.DebuggerProcessId = null;
            annotation.TargetProcessId = null;

            await distributedApplicationEventing.PublishAsync(new Events.AfterDebugDetachEvent(context), stoppingToken);
        }
    }

    private async Task DebugAttachAsync(ResourceEvent notification, ExecutableResource resource, CancellationToken cancellationToken)
    {
        var processId = notification.Snapshot.Properties.SingleOrDefault(prp => prp.Name == "executable.pid")?.Value as int? ?? 0;
        if (processId == 0)
        {
            logger.LogDebug("{name} executable.pid == 0", resource.Name);
            return;
        }

        if (!resource.TryGetLastAnnotation<DebugAttachAnnotation>(out var annotation))
        {
            annotation = new DebugAttachAnnotation();
            resource.Annotations.Add(annotation);
        }

        if (annotation.Skip)
        {
            logger.LogDebug("Skipping {name}", resource.Name);
            return;
        }

        IDisposable? token = null;
        try
        {
            if (annotation.TryLock(out token))
            {
                if (annotation.DebuggerProcessId is not null) return;

                var context = new DebugAttachExecutionContext()
                {
                    Resource = resource,
                    Annotation = annotation,
                    ProcessId = processId,
                    ServiceProvider = serviceProvider
                };
                await DebugAttachAsync(context, cancellationToken);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "An error occurred trying to attach debugger for {name}: {message}", resource.Name, e.Message);
        }
        finally
        {
            token?.Dispose();
        }
    }

    private async Task DebugAttachAsync(DebugAttachExecutionContext context, CancellationToken cancellationToken)
    {

        Process? target = null;
        if (!context.Resource.HasAnnotationOfType<DebugAttachTransportAnnotation>())
        {
            target = System.Diagnostics.Process.GetProcessById(context.ProcessId);
            var vs1 = await visualStudioInstances.GetAttachedVisualStudioAsync(target);
            if (vs1 is not null)
            {
                logger.LogWarning("Debugger {vs}:{vsId} already attached to {target}:{targetId}", vs1.ProcessName, vs1.Id, target.ProcessName, target.Id);

                context.Annotation.DebuggerProcessId = vs1.Id;
                context.Annotation.TargetProcessId = context.ProcessId;
                return;
            }
        }

        var aspireHost = Process.GetCurrentProcess();
        var vs = await visualStudioInstances.GetAttachedVisualStudioAsync(aspireHost);
        if (vs is null)
        {
            logger.LogError("Could not get debugger for aspire host {host}", aspireHost);
            return;
        }

        string[] engines;
        if (context.Resource.TryGetAnnotationsOfType<DebugAttachEngineAnnotation>(out var engineAnnotations))
        {
            engines = engineAnnotations.Select(a => a.Engine).Distinct().ToArray();
        }
        else
        {
            engines = [];
        }

        await distributedApplicationEventing.PublishAsync(new Events.BeforeDebugAttachEvent(context), cancellationToken);

        if (context.Resource.TryGetLastAnnotation<DebugAttachTransportAnnotation>(out var ta))
        {
            await ShowEnginesAsync(vs, ta.Transport);
            await ShowProcessesAsync(vs, ta.Transport, ta.Qualifier);
            logger.LogInformation("Attaching {vs}:{vsId} to {transport} {id} for {applicationName}", 
                vs.ProcessName, vs.Id, await vs.GetDebugTransportNameAsync(ta.Transport), ta.Qualifier, context.Resource.Name);
            await vs.AttachVisualStudioToProcessAsync(ta.Transport, ta.Qualifier, engines);
        }
        else
        {
            logger.LogInformation("Attaching {vs}:{vsId} to {target}:{targetId} for {applicationName}", vs.ProcessName, vs.Id, target!.ProcessName, target.Id, context.Resource.Name);
            await ShowTransportsAsync(vs);
            await ShowEnginesAsync(vs, C3D.Extensions.VisualStudioDebug.WellKnown.Transports.Default);
            await ShowProcessesAsync(vs, C3D.Extensions.VisualStudioDebug.WellKnown.Transports.Default, null);
            await vs.AttachVisualStudioToProcessAsync(context.ProcessId, engines);
        }

        logger.LogInformation("Debugger {vs}:{vsId} attached to target", vs.ProcessName, vs.Id);
        context.Annotation.DebuggerProcessId = vs.Id;
        context.Annotation.TargetProcessId = context.ProcessId;

        await distributedApplicationEventing.PublishAsync(new Events.AfterDebugAttachEvent(context), cancellationToken);
    }

    private async Task ShowProcessesAsync(VisualStudioInstance vs, string transport, string? qualifier)
    {
        if (options.Value.ShowProcesses && logger.IsEnabled(LogLevel.Information))
        {
            var availableProcesses = await vs.GetDebugProcessesAsync(transport, qualifier);
            foreach (var process in availableProcesses)
            {
                logger.LogInformation("Available {transport} process {id} {name} {isDebugged}", transport, process.id, process.name, process.isDebugged);
            }
        }
    }

    private async Task ShowTransportsAsync(VisualStudioInstance vs)
    {
        if (options.Value.ShowTransports && logger.IsEnabled(LogLevel.Information))
        {
            var availableTransports = await vs.GetDebugTransportsAsync();
            foreach (var transport in availableTransports)
            {
                logger.LogInformation("Available transport {id} {name}",  transport.id, transport.name);
            }
        }
    }

    private async Task ShowEnginesAsync(VisualStudioInstance vs, string transport)
    {
        if (options.Value.ShowEngines && logger.IsEnabled(LogLevel.Information))
        {
            var availableEngines = await vs.GetDebugEnginesAsync(transport);
            foreach (var engine in availableEngines)
            {
                logger.LogInformation("Available {transport} engine {id} {name} {result}", transport, engine.id, engine.name, engine.result);
            }
        }
    }
}