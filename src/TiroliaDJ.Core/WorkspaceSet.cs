using System.Text.Json;

namespace TiroliaDJ.Core;

public sealed class TabLayout
{
    public string Name { get; set; } = "1";
    public WorkspaceLayout Layout { get; set; } = WorkspaceLayout.Default();
}

/// <summary>All workspace tabs, each with its own panel layout. Exported/imported as one JSON file.</summary>
public sealed class WorkspaceSet
{
    public const int MaxTabs = 10, MaxNameLength = 30;
    private const int MaxFileBytes = 2_000_000;

    public int Version { get; set; } = 1;
    public int Active { get; set; }
    public List<TabLayout> Tabs { get; set; } = new();

    public static WorkspaceSet Default() => new() { Tabs = { new TabLayout { Name = "1" } } };

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Parses a layout file; returns null if it is not usable.</summary>
    public static WorkspaceSet? FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxFileBytes) return null;
        try
        {
            var s = JsonSerializer.Deserialize<WorkspaceSet>(json);
            if (s is { Tabs.Count: > 0 }) return s;
            // accept a single-layout file too (older export): becomes one tab
            var single = WorkspaceLayout.FromJson(json);
            return single == null ? null : new WorkspaceSet { Tabs = { new TabLayout { Name = "1", Layout = single } } };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>1..MaxTabs tabs with usable names, a valid active index and normalized layouts.</summary>
    public WorkspaceSet Normalized(double canvasWidth = 0, double canvasHeight = 0)
    {
        var result = new WorkspaceSet();
        var source = Tabs.Where(t => t != null).Take(MaxTabs).ToList();
        if (source.Count == 0) source.Add(new TabLayout());
        for (int i = 0; i < source.Count; i++)
        {
            var name = (source[i].Name ?? "").Trim();
            if (name.Length == 0) name = (i + 1).ToString();
            if (name.Length > MaxNameLength) name = name[..MaxNameLength];
            result.Tabs.Add(new TabLayout
            {
                Name = name,
                Layout = (source[i].Layout ?? WorkspaceLayout.Default()).Normalized(canvasWidth, canvasHeight),
            });
        }
        result.Active = Math.Clamp(Active, 0, result.Tabs.Count - 1);
        return result;
    }
}
