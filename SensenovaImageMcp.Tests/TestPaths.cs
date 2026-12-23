using System;
using System.IO;

namespace SensenovaImageMcp.Tests;

internal static class TestPaths
{
    public static string ProjectRoot { get; } = FindProjectRoot();

    public static string TempDirectory { get; } = Path.Combine(ProjectRoot, "temp");

    private static string FindProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "sensenova-image-mcp.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the project root.");
    }
}
