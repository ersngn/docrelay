using System.Xml.Linq;

namespace DocRelay.ArchitectureTests;

/// <summary>A source project and its declared build dependencies, read from its .csproj.</summary>
public sealed record ProjectInfo(
    string Name,
    IReadOnlyCollection<string> ProjectReferences,
    IReadOnlyCollection<string> PackageReferences,
    IReadOnlyCollection<string> FrameworkReferences,
    IReadOnlyCollection<string> AssemblyReferences);

public static class ProjectGraph
{
    public static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("DocRelay.slnx not found above test output directory.");
    }

    /// <summary>Loads every production project under <c>src/</c>.</summary>
    public static IReadOnlyList<ProjectInfo> LoadSourceProjects(string repositoryRoot) =>
        Directory.EnumerateFiles(Path.Combine(repositoryRoot, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .Select(Load)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

    public static ProjectInfo Load(string csprojPath)
    {
        var document = XDocument.Load(csprojPath);
        IReadOnlyCollection<string> Includes(string element) => document.Descendants(element)
            .Select(e => (string?)e.Attribute("Include"))
            .OfType<string>()
            .ToList();

        var projectReferences = Includes("ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .ToList();

        return new ProjectInfo(
            Path.GetFileNameWithoutExtension(csprojPath),
            projectReferences,
            Includes("PackageReference"),
            Includes("FrameworkReference"),
            Includes("Reference"));
    }

    private static bool IsBuildOutput(string path)
    {
        var separator = Path.DirectorySeparatorChar;
        return path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
            || path.Contains($"{separator}obj{separator}", StringComparison.Ordinal);
    }
}
