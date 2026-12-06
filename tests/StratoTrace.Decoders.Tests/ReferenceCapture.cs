namespace StratoTrace.Decoders.Tests;

/// <summary>Finds the reference capture in the repository root, wherever the repo is checked out.</summary>
internal static class ReferenceCapture
{
    public const string FileName = "radiosonde.2022-02-15T13_23_20_419.wav";

    public static string Path { get; } = Find();

    private static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = System.IO.Path.Combine(directory.FullName, FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Tests skip when this does not exist.
        return FileName;
    }
}
