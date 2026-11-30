var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions()
{
    Args = args,
    AllowUnsecuredTransport = true
});

var sql = builder.AddSqlServer("sql");
var sqldb = sql.AddDatabase("sqldb");

builder.AddIISExpressProject("EF6WebApp", "../EF6")
    .WithReference(sqldb, "BloggingContext")
    .WaitFor(sql)
    ;

builder.Build().Run();
