using System;
using Dalamud.Configuration;

namespace DebuffOrder;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool Enabled { get; set; } = true;

    /// <summary>Shortest timer on the left (true) or on the right (false).</summary>
    public bool ShortestOnLeft { get; set; } = true;

    /// <summary>Make the most recently applied debuff stand out.</summary>
    public bool HighlightNewest { get; set; } = true;

    /// <summary>How much bigger the newest debuff's icon is drawn.</summary>
    public float HighlightScale { get; set; } = 1.1f;

    /// <summary>DMU P4 Kefka Says: swap fake Water/Lightning and Inferno/Tsunami icons.</summary>
    public bool KefkaSwapFakes { get; set; } = true;

    /// <summary>DMU P4 Kefka Says: red bar above fake debuffs that aren't swapped.</summary>
    public bool KefkaRedBarFakes { get; set; } = true;

}
