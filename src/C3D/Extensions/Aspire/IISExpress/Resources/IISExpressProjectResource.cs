using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using C3D.Extensions.Aspire.IISExpress.Annotations;

namespace C3D.Extensions.Aspire.IISExpress.Resources;

public class IISExpressProjectResource(string name, string path, string workingDirectory)
    : ExecutableResource(name, path, workingDirectory), IResourceWithServiceDiscovery
{
    public IISExpressProjectResource(string name, string path, string workingDirectory, IISExpressBitness bitness) :
        this(name, path, workingDirectory)
    {
        Annotations.Add(new IISExpressBitnessAnnotation(bitness));
    }

    public IISExpressProjectResource(
        string name,
        string executablePath,
        string projectPath,
        IISExpressBitness bitness,
        string buildCommand,
        IReadOnlyList<string> buildArguments)
        : this(name, executablePath, Path.GetDirectoryName(projectPath)!, bitness)
    {
        ProjectPath = projectPath;
        BuildCommand = buildCommand;
        BuildArguments = buildArguments;
    }

    public string? ProjectPath { get; }

    public string BuildCommand { get; } = "MSBuild.exe";

    public IReadOnlyList<string> BuildArguments { get; } = [];

    public IISExpressBitness Bitness => this.Annotations.OfType<IISExpressBitnessAnnotation>().Single().Bitness;
}
