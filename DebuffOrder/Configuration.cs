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

}
