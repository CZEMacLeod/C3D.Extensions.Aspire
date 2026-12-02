namespace C3D.Extensions.Aspire.IISExpress;

public sealed class IISExpressProjectBuildOptions
{
    public string Command { get; set; } = "MSBuild.exe";

    public IReadOnlyList<string>? Arguments { get; set; }

    public string Configuration { get; set; } = "Debug";

    internal IReadOnlyList<string> GetArguments(string projectPath) =>
        Arguments is null
            ? string.Equals(Command, "MSBuild.exe", StringComparison.OrdinalIgnoreCase)
                ? [projectPath, "/restore", "/t:Build", $"/p:Configuration={Configuration}"]
                : []
            : [.. Arguments.Select(argument => argument
                    .Replace("{projectPath}", projectPath, StringComparison.OrdinalIgnoreCase)
                    .Replace("{configuration}", Configuration, StringComparison.OrdinalIgnoreCase))];
}
