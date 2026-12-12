using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using StratoTrace.Core;

namespace StratoTrace.App.Services;

/// <summary>
/// The app was called RadioSonde before it became StratoTrace. On the first start after the
/// rename, move the old data folders (settings, sonde database, logs, captures, flight logs) to
/// their new names so nothing is lost. Runs before logging starts, so it reports what it did
/// for the caller to log.
/// </summary>
public static class LegacyDataMigration
{
    private const string OldName = "RadioSonde";
    private const string NewName = "StratoTrace";

    public static IReadOnlyList<string> Run() => Run(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

    internal static IReadOnlyList<string> Run(string localAppData, string documents)
    {
        var notes = new List<string>();

        var oldLocal = Path.Combine(localAppData, OldName);
        var newLocal = Path.Combine(localAppData, NewName);
        if (MoveFolder(oldLocal, newLocal, notes))
        {
            // The database file carried the old name too; SQLite keeps -wal/-shm beside it.
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var oldDb = Path.Combine(newLocal, "radiosonde.db" + suffix);
                var newDb = Path.Combine(newLocal, "stratotrace.db" + suffix);
                if (File.Exists(oldDb) && !File.Exists(newDb))
                {
                    File.Move(oldDb, newDb);
                }
            }
        }

        var oldDocs = Path.Combine(documents, OldName);
        var newDocs = Path.Combine(documents, NewName);
        if (MoveFolder(oldDocs, newDocs, notes))
        {
            RepointCaptureDirectory(Path.Combine(newLocal, "settings.json"), oldDocs, newDocs, notes);
        }

        return notes;
    }

    private static bool MoveFolder(string from, string to, List<string> notes)
    {
        // Never merge into or overwrite a folder the new version already created.
        if (!Directory.Exists(from) || Directory.Exists(to))
        {
            return false;
        }

        try
        {
            Directory.Move(from, to);
            notes.Add($"Moved {from} to {to}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use or on a sync drive that refused; the app still starts with fresh folders.
            notes.Add($"Could not move {from} to {to}: {ex.Message}");
            return false;
        }
    }

    /// <summary>The saved capture folder still points into the old Documents folder; follow the move.</summary>
    private static void RepointCaptureDirectory(string settingsPath, string oldDocs, string newDocs, List<string> notes)
    {
        if (!File.Exists(settingsPath))
        {
            return;
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
            if (root?["CaptureDirectory"]?.GetValue<string>() is not { } capture
                || !capture.StartsWith(oldDocs, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            root["CaptureDirectory"] = newDocs + capture[oldDocs.Length..];
            DurableFile.WriteAllText(settingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            notes.Add($"Capture folder is now {root["CaptureDirectory"]}");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            notes.Add($"Could not update the capture folder in {settingsPath}: {ex.Message}");
        }
    }
}
