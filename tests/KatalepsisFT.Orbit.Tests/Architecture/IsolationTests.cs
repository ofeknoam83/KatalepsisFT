// Copied from Katalepsis Horizen.Ria.Tests/Architecture/IsolationTests.cs at commit 9847e4f.
// Adapted: rewritten for the Orbit project layout (no existing-system services to guard, only the seam to the rest of the solution).
using System.Reflection;
using System.Text.RegularExpressions;
using KatalepsisFT.Orbit.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Architecture;

/// <summary>
/// Guarantees that Orbit stays isolated from the rest of this system. In Katalepsis the isolation tests pinned which folders
/// may touch existing services; here Orbit touches none of them: its only seam is Host/ (the types the web service implements
/// or consumes), and its own context maps only orbit_* tables with its own migration history.
/// </summary>
public class IsolationTests
{
    /// <summary>Assemblies of this system that Orbit must not depend on, in code or in its project file.</summary>
    private static readonly string[] ForbiddenAssemblies =
    [
        "KatalepsisFT.Application",
        "KatalepsisFT.Persistence",
        "KatalepsisFT.Infrastructure",
        "KatalepsisFT.Web",
        "KatalepsisFT.Domain",
        "KatalepsisFT.Venues",
        "KatalepsisFT.Analytics",
        "KatalepsisFT.Jobs",
        "KatalepsisFT.Worker",
    ];

    [Fact]
    public void Orbit_assembly_does_not_reference_the_rest_of_the_system()
    {
        string[] referenced = typeof(RiaDbContext).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        referenced.Intersect(ForbiddenAssemblies).ShouldBeEmpty();
    }

    [Fact]
    public void Module_project_file_has_no_project_reference_to_the_rest_of_the_system()
    {
        string csproj = File.ReadAllText(Path.Combine(ModuleRoot(), "KatalepsisFT.Orbit.csproj"));

        csproj.ShouldNotContain("ProjectReference");
        foreach (string forbidden in ForbiddenAssemblies)
        {
            csproj.ShouldNotContain(forbidden + ".csproj");
        }
    }

    [Fact]
    public void No_source_file_names_a_namespace_of_the_rest_of_the_system()
    {
        string root = ModuleRoot();
        string pattern = $@"\b({string.Join('|', ForbiddenAssemblies.Select(Regex.Escape))})\b";
        List<string> offenders = SourceFiles(root)
            .Where(file => Regex.IsMatch(Code(file), pattern))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .ToList();

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void RiaDbContext_maps_only_its_own_entities_to_orbit_tables()
    {
        using RiaDbContext db = new RiaDbContextDesignTimeFactory().CreateDbContext([]);
        IModel model = db.Model;
        model.GetEntityTypes().ShouldNotBeEmpty();
        foreach (IEntityType entity in model.GetEntityTypes())
        {
            entity.ClrType.Namespace.ShouldStartWith("KatalepsisFT.Orbit");
            // Changed from Katalepsis: tables are "orbit_*" (snake_case, Postgres) in place of "Ria*".
            (entity.GetTableName() ?? string.Empty).ShouldStartWith("orbit_");
        }
    }

    [Fact]
    public void RiaDbContext_has_its_own_migrations_history_table()
    {
        using RiaDbContext db = new RiaDbContextDesignTimeFactory().CreateDbContext([]);
        var extension = db.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
            .Extensions.OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>()
            .Single();
        extension.MigrationsHistoryTableName.ShouldBe(RiaDbContext.MigrationsHistoryTable);
    }

    /// <summary>
    /// The repository root, found from this source file's own path (tests/KatalepsisFT.Orbit.Tests/Architecture/): the build
    /// output may be anywhere (for example a shared artifacts folder), so it cannot be searched for the solution file.
    /// </summary>
    internal static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        DirectoryInfo? dir = new FileInfo(thisFile).Directory;
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "KatalepsisFT.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("KatalepsisFT.sln not found above " + thisFile);
    }

    /// <summary>Source without comments, so documentation that mentions other projects does not count.</summary>
    private static string Code(string file)
    {
        string text = Regex.Replace(File.ReadAllText(file), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return string.Join('\n', text.Split('\n').Select(line => line.TrimStart().StartsWith("//") ? string.Empty : line));
    }

    private static string ModuleRoot() => Path.Combine(RepositoryRoot(), "src", "KatalepsisFT.Orbit");

    private static IEnumerable<string> SourceFiles(string folder) =>
        Directory.Exists(folder)
            ? Directory
                .EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    && !f.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"))
            : [];
}
