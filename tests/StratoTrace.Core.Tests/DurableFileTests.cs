using StratoTrace.Core;

namespace StratoTrace.Core.Tests;

public sealed class DurableFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "StratoTrace.DurableFileTests", Guid.NewGuid().ToString("N"));

    public DurableFileTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string FilePath => Path.Combine(_directory, "settings.json");

    private static string? ParseNonEmpty(string text) =>
        text.Length == 0 || text.Contains('\0') ? throw new FormatException("damaged") : text;

    [Fact]
    public void WritesANewFileWithoutLeavingTheTemporaryOne()
    {
        DurableFile.WriteAllText(FilePath, "first");

        Assert.Equal("first", File.ReadAllText(FilePath));
        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.False(File.Exists(DurableFile.BackupPath(FilePath)));
    }

    [Fact]
    public void ReplacingAFileKeepsThePreviousOneAsTheBackup()
    {
        DurableFile.WriteAllText(FilePath, "first");
        DurableFile.WriteAllText(FilePath, "second");

        Assert.Equal("second", File.ReadAllText(FilePath));
        Assert.Equal("first", File.ReadAllText(DurableFile.BackupPath(FilePath)));
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public void WritesUtf8WithoutAByteOrderMark()
    {
        DurableFile.WriteAllText(FilePath, "Größe");

        Assert.Equal("Größe"u8.ToArray(), File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void ReadsTheFile()
    {
        DurableFile.WriteAllText(FilePath, "first");
        DurableFile.WriteAllText(FilePath, "second");

        Assert.Equal("second", DurableFile.Read(FilePath, ParseNonEmpty));
    }

    [Fact]
    public void AFileOfZeroBytesFallsBackToTheBackup()
    {
        // What a power cut left behind before saves were flushed: the right length, all zeros.
        DurableFile.WriteAllText(FilePath, "good");
        DurableFile.WriteAllText(FilePath, "newer");
        File.WriteAllBytes(FilePath, new byte[1638]);

        var unreadable = new List<string>();
        var text = DurableFile.Read(FilePath, ParseNonEmpty, (file, _) => unreadable.Add(file));

        Assert.Equal("good", text);
        Assert.Equal([FilePath], unreadable);
    }

    [Fact]
    public void AParserThatGivesNullAlsoFallsBackToTheBackup()
    {
        DurableFile.WriteAllText(FilePath, "good");
        DurableFile.WriteAllText(FilePath, "null");

        Assert.Equal("good", DurableFile.Read(FilePath, text => text == "null" ? null : text));
    }

    [Fact]
    public void BothCopiesDamagedGivesNull()
    {
        File.WriteAllBytes(FilePath, new byte[10]);
        File.WriteAllBytes(DurableFile.BackupPath(FilePath), new byte[10]);

        var unreadable = new List<string>();
        Assert.Null(DurableFile.Read(FilePath, ParseNonEmpty, (file, _) => unreadable.Add(file)));
        Assert.Equal(2, unreadable.Count);
    }

    [Fact]
    public void AMissingFileGivesNullEvenWithABackup()
    {
        // Deleting the file must still reset it, not bring the backup back.
        File.WriteAllText(DurableFile.BackupPath(FilePath), "old");

        Assert.Null(DurableFile.Read(FilePath, ParseNonEmpty));
    }

    [Fact]
    public void ADamagedFileIsRepairedByTheNextSave()
    {
        File.WriteAllBytes(FilePath, new byte[100]);

        DurableFile.WriteAllText(FilePath, "fresh");

        Assert.Equal("fresh", DurableFile.Read(FilePath, ParseNonEmpty));
    }
}
