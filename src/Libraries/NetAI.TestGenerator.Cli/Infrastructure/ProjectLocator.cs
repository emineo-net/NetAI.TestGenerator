using NetAI.TestGenerator.Core.Config;
using NetAI.TestGenerator.Core.Infrastructure;

namespace NetAI.TestGenerator.Cli.Infrastructure;

public static class ProjectLocator
{
    /// <summary>
    /// Returns the test project directory for a source file, using the same rules as the MSBuild task
    /// (see <see cref="TestProjectLocator.Resolve"/>): an existing test project, or the default location below the
    /// solution directory where a new one will be created. <c>null</c> if no project or solution is found.
    /// </summary>
    public static string? ResolveTestProjectDirectory(string sourceFilePath, AiTestingConfig? config = null)
    {
        var csproj = FindProjectFile(sourceFilePath);
        if (csproj is null) return null;

        return TestProjectLocator.Resolve(Path.GetDirectoryName(csproj)!, Path.GetFileNameWithoutExtension(csproj), config);
    }

    /// <summary>Returns the nearest <c>.csproj</c> above a source file, or <c>null</c>.</summary>
    public static string? FindProjectFile(string sourceFilePath) =>
        FindUpwards(Path.GetDirectoryName(Path.GetFullPath(sourceFilePath)), "*.csproj");

    public static string? FindUpwards(string? startDirectory, string pattern)
    {
        for (var dir = startDirectory is null ? null : new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
        {
            var hit = Directory.EnumerateFiles(dir.FullName, pattern, SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (hit is not null) return hit;
        }

        return null;
    }
}
