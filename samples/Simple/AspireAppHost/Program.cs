var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions()
{
    Args = args,
    AllowUnsecuredTransport = true
});

builder.AddIISExpressProject("SimpleMVC", "../SimpleMVC");

builder.Build().Run();
