using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace LumenPlayer;

internal sealed record ImportedMedia(string Path)
{
    public List<string> Subtitles { get; } = [];
    public bool ExplicitSubtitles { get; set; }
}

internal sealed class MediaImport
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v", ".wmv", ".mpg", ".mpeg", ".ts", ".m2ts",
        ".mts", ".ogv", ".3gp", ".flv", ".vob", ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg",
        ".opus", ".wma", ".aiff", ".ac3"
    };
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".smi", ".ttml", ".dfxp", ".scc", ".sup", ".usf"
    };
    private static readonly StringComparer FileOrder = StringComparer.Create(CultureInfo.InvariantCulture,
        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    public static string MediaFilter { get; } = Filter("Videos y audio", MediaExtensions);
    public static string SubtitleFilter { get; } = Filter("Subtítulos", SubtitleExtensions);
    private static string Filter(string title, HashSet<string> extensions) =>
        title + "|*" + string.Join(";*", extensions) + "|Todos los archivos|*.*";

    public List<ImportedMedia> Entries { get; } = [];
    public List<string> StandaloneSubtitles { get; } = [];
    public int Unavailable { get; private set; }

    public static ImportedMedia? ReadSingleLocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !MediaExtensions.Contains(Path.GetExtension(path)))
            return null;

        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        return root is { Length: 3 } && new DriveInfo(root).DriveType == DriveType.Fixed && File.Exists(fullPath)
            ? new ImportedMedia(fullPath)
            : null;
    }

    public static MediaImport Read(IEnumerable<string> paths, CancellationToken token = default)
    {
        var result = new MediaImport();
        var media = new List<string>();
        var automatic = new List<string>();
        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path))
                {
                    // Explicit files retain the picker's "Todos los archivos" behavior.
                    var fullPath = Path.GetFullPath(path);
                    if (SubtitleExtensions.Contains(Path.GetExtension(fullPath)))
                        selected.Add(fullPath);
                    else
                        media.Add(fullPath);
                }
                else if (Directory.Exists(path))
                {
                    var files = new List<string>();
                    foreach (var file in Directory.EnumerateFiles(Path.GetFullPath(path)))
                    {
                        token.ThrowIfCancellationRequested();
                        var extension = Path.GetExtension(file);
                        if (MediaExtensions.Contains(extension) || SubtitleExtensions.Contains(extension))
                            files.Add(file);
                    }
                    files.Sort(FileOrder);
                    foreach (var file in files)
                    {
                        if (SubtitleExtensions.Contains(Path.GetExtension(file)))
                            automatic.Add(file);
                        else
                            media.Add(file);
                    }
                }
                else
                    result.Unavailable++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                result.Unavailable++;
            }
        }

        token.ThrowIfCancellationRequested();
        foreach (var path in media)
            result.Entries.Add(new(path));
        if (media.Count == 0)
        {
            foreach (var subtitle in selected)
                if (seen.Add(subtitle))
                    result.StandaloneSubtitles.Add(subtitle);
            return result;
        }
        if (selected.Count == 0 && automatic.Count == 0)
            return result;

        var pairing = new SubtitlePairing(media);
        // Only a manually chosen subtitle may fall back to the first file.
        seen.UnionWith(selected);
        foreach (var subtitle in automatic)
        {
            token.ThrowIfCancellationRequested();
            if (seen.Add(subtitle) && pairing.FindLocal(subtitle) is int index)
                result.Entries[index].Subtitles.Add(subtitle);
        }
        seen.Clear();
        foreach (var subtitle in selected)
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(subtitle))
                continue;
            var entry = result.Entries[pairing.FindOwner(subtitle)];
            entry.Subtitles.Add(subtitle);
            entry.ExplicitSubtitles = true;
        }
        return result;
    }
}
