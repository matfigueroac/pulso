using System;
using System.Collections.Generic;
using System.IO;

namespace LumenPlayer;

internal sealed class SubtitlePairing
{
    private readonly Dictionary<string, int> _local = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _global = new(StringComparer.OrdinalIgnoreCase);

    public SubtitlePairing(IReadOnlyList<string> mediaPaths)
    {
        for (int i = 0; i < mediaPaths.Count; i++)
        {
            var path = mediaPaths[i];
            // Keep the first entry on ties, including repeated files in the queue.
            _local.TryAdd(path, i);
            _local.TryAdd(Path.ChangeExtension(path, null), i);
            _global.TryAdd(Path.GetFileName(path), i);
            _global.TryAdd(Path.GetFileNameWithoutExtension(path), i);
        }
    }

    public int FindOwner(string subtitle) =>
        FindLocal(subtitle) ?? Match(_global, Path.GetFileNameWithoutExtension(subtitle)) ?? 0;

    public int? FindLocal(string subtitle) => Match(_local, Path.ChangeExtension(subtitle, null));

    private static int? Match(Dictionary<string, int> index, string candidate)
    {
        // Try the longest name first, then remove one dotted suffix at a time.
        int start = candidate.Length - Path.GetFileName(candidate.AsSpan()).Length;
        var lookup = index.GetAlternateLookup<ReadOnlySpan<char>>();
        var prefix = candidate.AsSpan();
        while (prefix.Length > start)
        {
            if (lookup.TryGetValue(prefix, out int owner))
                return owner;
            int dot = prefix.LastIndexOf('.');
            if (dot <= start)
                break;
            prefix = prefix[..dot];
        }
        return null;
    }
}
