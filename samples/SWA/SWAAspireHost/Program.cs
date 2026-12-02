using Aspire.Hosting;
using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions()
{
    Args = args,
    AllowUnsecuredTransport = true
});

//var framework = builder.AddIISExpress("iis")
//    .AddSiteProject<Projects.SWAFramework>("framework")

const string healthCheckEndpointName = "healthcheck-http";

var localFramework = "net" + System.Environment.Version.ToString(2);

var framework = builder.AddIISExpressProject("framework", "../SWAFramework")
    //.WithConfigLocation("test.config")  // use a custom config file - will be created if it doesn't exist


    //.WithTemporaryConfig()              // Use a temporary config file each time

    // Note that the config file ports will be used as the default target ports for the endpoints.
    // There will be a randomly assigned proxy port for each endpoint.
    //.WithDefaultIISExpressEndpoints()   // Allocate http and https endpoints - the ports will be allocated in the default ranges for IIS Express
    //                                    // If your config file exists and has http and https endpoints, the ports from the config will be used.

    //.WithHttpsEndpoint(name: "custom-https", targetPort: 40376)   // This will be added to the config file and saved in a temporary location

    //.WithSystemWebAdapters()            // Use this __or__ the AddSystemWebAdapters method below
    .WithUrlForEndpoint("http", u =>
    {
        u.DisplayText = "Framework (http)";
        u.DisplayOrder = 12;
    })
    .WithUrlForEndpoint("https", u =>
    {
        u.DisplayText = "Framework (https)";
        u.DisplayOrder = 22;
    })
    .WithUrls(u =>
    {
        if (u.Resource.TryGetEndpoints(out var eps))
        {
            foreach (var ep in eps)
            {
                if (ep.Name == healthCheckEndpointName) continue;

                u.Urls.Add(new()
                {
                    Url = new UriBuilder(ep.AllocatedEndpoint!.UriString) { Path = "debug" }.ToString(),
                    DisplayText = $"Debugger ({ep.Name})",
                    DisplayOrder = 11 + (ep.Name == "https" ? 10 : 0)
                }
                );
                u.Urls.Add(new()
                {
                    Url = new UriBuilder(ep.AllocatedEndpoint!.UriString) { Path = "framework" }.ToString(),
                    DisplayText = $"Framework Session ({ep.Name})",
                    DisplayOrder = 10 + (ep.Name == "https" ? 10 : 0)
                }
                );
            }
        }
    })
    .WhenDebugMode(r => r
                         .WithHttpEndpoint(name: healthCheckEndpointName)   // This will be added to the config file and saved in a temporary location
                         .WithHttpHealthCheck("/debug", 204, healthCheckEndpointName)    // Health check requires endpoints to exist beforehand so we need to use 
                         .WithEnvironment("WaitForDebugger", "true"))
    .WhenUnderTest(r => r.WithTemporaryConfig()    // Ensure we use a temp config with random port numbers
                         .WithDefaultIISExpressEndpoints()
                   //,r => r.WithTemporaryConfig()
                   )
    ;

var core = builder.AddDotnetProject("core", "../SWACore")
    .WithArgs("--framework", localFramework)
    //.WithSystemWebAdapters(framework)   // Use this __or__ the AddSystemWebAdapters method below
    .WithHttpHealthCheck("/alive")
    .WithUrlForEndpoint("http", u =>
    {
        u.DisplayText = "Core (http)";
        u.DisplayOrder = 12;
    })
    .WithUrlForEndpoint("https", u =>
    {
        u.DisplayText = "Core (https)";
        u.DisplayOrder = 22;
    })
    .WithUrls(u =>
    {
        if (u.Resource.TryGetEndpoints(out var eps))
        {
            foreach (var ep in eps)
            {
                u.Urls.Add(new()
                {
                    Url = new UriBuilder(ep.AllocatedEndpoint!.UriString) { Path = "core" }.ToString(),
                    DisplayText = $"Core Session ({ep.Name})",
                    DisplayOrder = 11 + (ep.Name == "https" ? 10 : 0)
                }
                );
                u.Urls.Add(new()
                {
                    Url = new UriBuilder(ep.AllocatedEndpoint!.UriString) { Path = "framework" }.ToString(),
                    DisplayText = $"Framework Session ({ep.Name})",
                    DisplayOrder = 10 + (ep.Name == "https" ? 10 : 0)
                }
                );
            }
        }
    })
    .WithUrl("Framework", "Framework Session");

// WithBuildEnvironment TargetFramework is necessary for running from the aspire cli
// When running from visual studio, these can NOT be set.
if (string.IsNullOrEmpty(builder.Configuration["DEBUG_SESSION_PORT"]))
{
    core.WithBuildEnvironment("TargetFramework", localFramework);
}

// New way to do SystemWebAdapters instead of WithSystemWebAdapters.
var swa = builder
    .AddSystemWebAdapters("swa")
    .WithFramework(framework)
    .WithCore(core);

builder.Build().Run();
