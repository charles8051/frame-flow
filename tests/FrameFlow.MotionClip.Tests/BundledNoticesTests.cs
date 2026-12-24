using System.Text.Json;

namespace FrameFlow.MotionClip.Tests;

/// <summary>
/// The MotionClip package and release zip carry their dependencies, so every dependency's license
/// has to travel with them. A new package reference needs an entry in
/// <c>licenses/MOTIONCLIP-BUNDLED.txt</c>.
/// </summary>
public class BundledNoticesTests
{
    [Fact]
    public void EveryPackageMotionClipCarries_HasAnEntryInTheBundledNotices()
    {
        var listed = File.ReadLines(Path.Combine(RepoRoot(), "licenses", "MOTIONCLIP-BUNDLED.txt"))
            .Where(line => line.StartsWith("  - ", StringComparison.Ordinal))
            .Select(line => line[4..].Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] carried = PackagesWithFiles(Path.Combine(AppContext.BaseDirectory, "MotionClip.deps.json"));

        Assert.Contains("Avalonia", carried);
        Assert.Empty(carried.Where(id => !listed.Contains(id)));
    }

    private static string[] PackagesWithFiles(string depsJson)
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(depsJson));
        var libraries = deps.RootElement.GetProperty("libraries");
        return
        [
            .. deps.RootElement.GetProperty("targets").EnumerateObject()
                .SelectMany(target => target.Value.EnumerateObject())
                .Where(library => libraries.GetProperty(library.Name).GetProperty("type").GetString() == "package")
                .Where(library => library.Value.TryGetProperty("runtime", out _)
                    || library.Value.TryGetProperty("runtimeTargets", out _)
                    || library.Value.TryGetProperty("native", out _))
                .Select(library => library.Name.Split('/')[0])
                .Distinct(),
        ];
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "FrameFlow.slnx")))
                return dir;
        }

        throw new InvalidOperationException("FrameFlow.slnx not found above the test.");
    }
}
