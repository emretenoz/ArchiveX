using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Versioning;

namespace ArchiveX.Infrastructure.Versioning;

/// <summary>
/// Stores the <see cref="DataVersionMarker"/> as <c>&lt;data root&gt;\archivex-data.json</c>.
/// Writes go to a temporary file that atomically replaces the previous marker. An unreadable marker is reported, never
/// deleted; the next successful open replaces it (the previous file is kept as <c>.bak</c>).
/// </summary>
public sealed class JsonDataVersionMarkerStore : IDataVersionMarkerStore
{
    public const string FileName = "archivex-data.json";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public JsonDataVersionMarkerStore(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Location = Path.Combine(paths.Root, FileName);
    }

    public string Location { get; }

    /// <summary>Upper bound for the marker file (Phase 9): a real one is a few KiB; larger files are not parsed.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    public DataVersionMarkerRead Read()
    {
        if (!File.Exists(Location))
        {
            return DataVersionMarkerRead.Missing;
        }

        try
        {
            using var stream = new FileStream(Location, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileBytes)
            {
                return new DataVersionMarkerRead(DataVersionMarkerStatus.Unreadable, Problem: "the file is larger than " + MaxFileBytes + " bytes");
            }

            var marker = JsonSerializer.Deserialize<DataVersionMarker>(stream, Options);
            if (marker is null || string.IsNullOrWhiteSpace(marker.LastAppVersion) || string.IsNullOrWhiteSpace(marker.HighestAppVersion) ||
                marker.FormatVersion < 1 || marker.SchemaVersion < 0)
            {
                return new DataVersionMarkerRead(DataVersionMarkerStatus.Unreadable, Problem: "required fields are missing");
            }

            return new DataVersionMarkerRead(DataVersionMarkerStatus.Read, marker with { History = marker.History ?? [] });
        }
        catch (JsonException ex)
        {
            return new DataVersionMarkerRead(DataVersionMarkerStatus.Unreadable, Problem: "invalid JSON: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DataVersionMarkerRead(DataVersionMarkerStatus.Unreadable, Problem: ex.Message);
        }
    }

    public void Write(DataVersionMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
        var temp = Location + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, marker, Options);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(Location))
        {
            File.Replace(temp, Location, Location + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, Location);
        }
    }
}
