using System;
using System.Text.Json;

namespace LapCatCounter.Updates;

internal sealed record ReleaseNotes(string Version, string Title, string[] Highlights)
{
    public static ReleaseNotes Parse(string json)
    {
        var notes = JsonSerializer.Deserialize<ReleaseNotes>(json)
            ?? throw new FormatException("Release notes are empty.");
        if (!System.Version.TryParse(notes.Version, out _) || string.IsNullOrWhiteSpace(notes.Title)
            || notes.Highlights is not { Length: > 0 }
            || Array.Exists(notes.Highlights, string.IsNullOrWhiteSpace))
            throw new FormatException("Release notes missing infos.");
        return notes;
    }

    public static bool IsUnread(string? lastSeen, string current)
        => System.Version.TryParse(current, out var version)
            && (!System.Version.TryParse(lastSeen, out var seen) || version > seen);
}

internal sealed record ReleaseNotesHistory(ReleaseNotes[] Entries)
{
    public ReleaseNotes Latest => Entries[0];

    public static ReleaseNotesHistory Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return new ReleaseNotesHistory(new[] { ReleaseNotes.Parse(json) });
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            throw new FormatException("Release history must contain at least one release.");
        var entries = new ReleaseNotes[document.RootElement.GetArrayLength()];
        var index = 0;
        foreach (var element in document.RootElement.EnumerateArray())
            entries[index++] = ReleaseNotes.Parse(element.GetRawText());
        Array.Sort(entries, (left, right) => System.Version.Parse(right.Version).CompareTo(System.Version.Parse(left.Version)));
        for (var i = 1; i < entries.Length; i++)
            if (System.Version.Parse(entries[i - 1].Version) == System.Version.Parse(entries[i].Version))
                throw new FormatException("Each release history version must be unique.");
        return new ReleaseNotesHistory(entries);
    }
}
