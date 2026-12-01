using System;
using Dalamud.Configuration;

namespace DebuffOrder;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;

    public bool Enabled { get; set; } = true;

    /// <summary>Shortest timer on the left (true) or on the right (false).</summary>
    public bool ShortestOnLeft { get; set; } = true;

    /// <summary>Make the most recently applied debuff stand out (off by default).</summary>
    public bool HighlightNewest { get; set; } = false;

    /// <summary>How much bigger the newest debuff's icon is drawn.</summary>
    public float HighlightScale { get; set; } = 1.1f;

    /// <summary>DMU P4 Kefka Says: swap fake Water/Lightning and Inferno/Tsunami icons (off by default).</summary>
    public bool KefkaSwapFakes { get; set; } = false;

    /// <summary>DMU P4 Kefka Says: red bar above fake debuffs that aren't swapped (on by default).</summary>
    public bool KefkaRedBarFakes { get; set; } = true;

    /// <summary>
    /// One-time update for configs saved by 1.2/1.3, which had the size bump and the swap on by
    /// default: reset those to the new defaults. Returns true if anything changed.
    /// </summary>
    public bool Migrate()
    {
        if (Version >= CurrentVersion)
            return false;

        HighlightNewest = false;
        KefkaSwapFakes = false;
        KefkaRedBarFakes = true;
        Version = CurrentVersion;
        return true;
    }
}
