using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DebuffOrder;

/// <summary>
/// Reorders the icons in the game's own "Status Info (Enfeeblements)" HUD element (_StatusCustom1)
/// so the status closest to expiring sits in the first slot (left / top).
///
/// The game keeps filling the slots in its own order; we never touch what's in a slot, we only
/// move the slot nodes around right before every draw. Tooltips live on the slot nodes, so they
/// move with them.
/// </summary>
public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string Command = "/debufforder";
    private const string AddonName = "_StatusCustom1";

    // A no-timer debuff landing this close to a timed one is treated as its partner.
    private const long PairWindowMs = 500;

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IAddonLifecycle lifecycle;
    private readonly IObjectTable objects;
    private readonly IGameGui gameGui;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly IFramework framework;
    private readonly Configuration config;

    // Per slot node: where the game put it, and where we last put it.
    private readonly Dictionary<nint, (float X, float Y)> original = new();
    private readonly Dictionary<nint, (float X, float Y)> lastSet = new();

    private bool dumpNextFrame;

    private struct Slot
    {
        public AtkResNode* Node;
        public uint IconId;
        public float OrigX, OrigY;
        public float Remaining;
        public int GroupIndex;
        public int Sub;
        public int OrigIndex;
    }

    // When each status (keyed by status-list index + status id) first appeared, in ms.
    private readonly Dictionary<(int, uint), long> arrivals = new();
    private bool seededArrivals;

    public Plugin(
        IDalamudPluginInterface pi,
        ICommandManager commands,
        IAddonLifecycle lifecycle,
        IObjectTable objects,
        IGameGui gameGui,
        IChatGui chat,
        IPluginLog log,
        IFramework framework)
    {
        this.framework = framework;
        this.pi = pi;
        this.commands = commands;
        this.lifecycle = lifecycle;
        this.objects = objects;
        this.gameGui = gameGui;
        this.chat = chat;
        this.log = log;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();

        commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open settings.\n/debufforder toggle → turn sorting on/off.\n/debufforder left | right → put the shortest timer on that side.\n/debufforder dump → write the enfeeblement bar's slots to the Dalamud log (for debugging).",
        });

        lifecycle.RegisterListener(AddonEvent.PreDraw, AddonName, OnPreDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnFinalize);
        framework.Update += OnFrameworkUpdate;
        pi.UiBuilder.Draw += DrawSettings;
        pi.UiBuilder.OpenConfigUi += OpenSettings;
        pi.UiBuilder.OpenMainUi += OpenSettings;
    }

    public void Dispose()
    {
        pi.UiBuilder.Draw -= DrawSettings;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        pi.UiBuilder.OpenMainUi -= OpenSettings;
        framework.Update -= OnFrameworkUpdate;
        lifecycle.UnregisterListener(AddonEvent.PreDraw, AddonName, OnPreDraw);
        lifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, OnFinalize);
        commands.RemoveHandler(Command);
        RestoreAll();
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("dump", StringComparison.OrdinalIgnoreCase))
        {
            dumpNextFrame = true;
            chat.Print("[DebuffOrder] Dumping slots to the Dalamud log (/xllog).");
            return;
        }

        if (args.Trim().Equals("left", StringComparison.OrdinalIgnoreCase) ||
            args.Trim().Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            config.ShortestOnLeft = args.Trim().Equals("left", StringComparison.OrdinalIgnoreCase);
            pi.SavePluginConfig(config);
            chat.Print($"[DebuffOrder] Shortest on the {(config.ShortestOnLeft ? "left" : "right")}.");
            return;
        }

        if (args.Trim().Equals("toggle", StringComparison.OrdinalIgnoreCase))
        {
            SetEnabled(!config.Enabled);
            chat.Print($"[DebuffOrder] Sorting {(config.Enabled ? "ON" : "OFF")}.");
            return;
        }

        settingsOpen = !settingsOpen;
    }

    private void SetEnabled(bool on)
    {
        config.Enabled = on;
        pi.SavePluginConfig(config);
        if (!on)
            RestoreAll();
    }

    private bool settingsOpen;

    private void OpenSettings() => settingsOpen = true;

    private void DrawSettings()
    {
        if (!settingsOpen)
            return;

        ImGui.SetNextWindowSize(new Vector2(380, 0), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Debuff Order", ref settingsOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var enabled = config.Enabled;
            if (ImGui.Checkbox("Sort my enfeeblement bar", ref enabled))
                SetEnabled(enabled);

            ImGui.Spacing();
            var left = config.ShortestOnLeft;
            if (ImGui.RadioButton("Shortest on left", left) && !left)
            {
                config.ShortestOnLeft = true;
                pi.SavePluginConfig(config);
            }
            ImGui.SameLine();
            if (ImGui.RadioButton("Shortest on right", !left) && left)
            {
                config.ShortestOnLeft = false;
                pi.SavePluginConfig(config);
            }

            ImGui.Spacing();
            ImGui.Separator();
            if (ImGui.Button("Dump debug info to log"))
                dumpNextFrame = true;
        }

        ImGui.End();
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        original.Clear();
        lastSet.Clear();
    }

    private void OnPreDraw(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null)
            return;

        try
        {
            if (dumpNextFrame)
            {
                dumpNextFrame = false;
                Dump(addon);
            }

            if (config.Enabled)
                Sort(addon);
        }
        catch (Exception ex)
        {
            log.Error(ex, "DebuffOrder: sorting failed, turning it off.");
            config.Enabled = false;
            RestoreAll();
        }
    }

    private void Sort(AtkUnitBase* addon)
    {
        var slots = CollectSlots(addon, visibleOnly: true);
        if (slots.Count < 2)
            return;

        MatchTimers(slots);

        // The positions on offer: the visible slots' native positions, first slot first
        // (top row before bottom row, left before right).
        // Node X doesn't always grow to the right on screen (depends on the HUD layout), so
        // work out the real direction from where the game last drew the slots.
        DetectMirroring(slots);
        var dir = mirrored ? -1f : 1f;
        var positions = slots
            .Select(s => (s.OrigX, s.OrigY))
            .OrderBy(p => MathF.Round(p.OrigY))
            .ThenBy(p => p.OrigX * dir)
            .ToList();
        if (!config.ShortestOnLeft)
            positions.Reverse();

        // Soonest to expire first; an untimed status that came with a timed one sits right
        // after it; other untimed/unknown last; ties keep the game's order.
        var ordered = slots
            .OrderBy(s => s.Remaining)
            .ThenBy(s => s.GroupIndex)
            .ThenBy(s => s.Sub)
            .ThenBy(s => s.OrigIndex)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i].Node;
            var (x, y) = positions[i];
            if (node->X != x || node->Y != y)
                node->SetPositionFloat(x, y);
            lastSet[(nint)node] = (x, y);
        }
    }

    // True when a bigger node X means further LEFT on screen.
    private bool mirrored;

    private void DetectMirroring(List<Slot> slots)
    {
        for (var a = 0; a < slots.Count; a++)
        for (var b = a + 1; b < slots.Count; b++)
        {
            var na = slots[a].Node;
            var nb = slots[b].Node;
            var dx = na->X - nb->X;
            var dsx = na->ScreenX - nb->ScreenX;
            if (MathF.Abs(dx) < 1 || MathF.Abs(dsx) < 1 || MathF.Abs(na->Y - nb->Y) >= 1)
                continue;
            mirrored = MathF.Sign(dx) != MathF.Sign(dsx);
            return;
        }
        // Couldn't tell this frame (e.g. only one row-mate visible): keep the last answer.
    }

    /// <summary>
    /// Every component node in the addon that holds a status icon. Also keeps the record of
    /// each node's native position up to date: if a node isn't where we last put it, the game
    /// moved it, so wherever it is now is its native spot.
    /// </summary>
    private List<Slot> CollectSlots(AtkUnitBase* addon, bool visibleOnly)
    {
        var result = new List<Slot>();
        var uld = &addon->UldManager;

        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type < (NodeType)1000)
                continue;

            var icon = GetSlotIcon((AtkComponentNode*)node);
            if (icon == 0)
                continue;

            var key = (nint)node;
            var cur = (node->X, node->Y);
            if (!lastSet.TryGetValue(key, out var mine) || mine != cur)
            {
                original[key] = cur;
                lastSet.Remove(key);
            }

            if (visibleOnly && !node->IsVisible())
                continue;

            var orig = original[key];
            result.Add(new Slot
            {
                Node = node,
                IconId = icon,
                OrigX = orig.X,
                OrigY = orig.Y,
                Remaining = float.MaxValue,
                GroupIndex = int.MaxValue,
                OrigIndex = result.Count,
            });
        }

        return result;
    }

    /// <summary>Icon id shown in a status slot, or 0 if this component isn't a status slot.</summary>
    private static uint GetSlotIcon(AtkComponentNode* compNode)
    {
        var comp = compNode->Component;
        if (comp == null)
            return 0;

        var uld = &comp->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var n = uld->NodeList[i];
            if (n == null || n->Type != NodeType.Image)
                continue;

            var img = (AtkImageNode*)n;
            if (img->PartsList == null || img->PartId >= img->PartsList->PartCount)
                continue;

            var asset = img->PartsList->Parts[img->PartId].UldAsset;
            if (asset == null || asset->AtkTexture.Resource == null)
                continue;

            var res = asset->AtkTexture.Resource;
            var id = res->IconId;
            if (id != 0 && id != uint.MaxValue)
                return id % 1_000_000; // strip the HQ/hi-res offset if present

            // IconId isn't filled in for these slots, so read it from the texture path,
            // e.g. "ui/icon/215000/215727_hr1.tex" -> 215727.
            if (res->TexFileResourceHandle == null)
                continue;
            var path = res->TexFileResourceHandle->ResourceHandle.FileName.ToString();
            var fromPath = IconFromPath(path);
            if (fromPath != 0)
                return fromPath;
        }

        return 0;
    }

    private static uint IconFromPath(string path)
    {
        // Last path segment, digits up to the first non-digit: "215727_hr1.tex" -> 215727.
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        var end = 0;
        while (end < name.Length && char.IsAsciiDigit(name[end]))
            end++;
        return end > 0 && uint.TryParse(name[..end], out var v) ? v % 1_000_000 : 0;
    }

    /// <summary>
    /// Runs every frame (even while the bar is hidden) and remembers when each status first
    /// appeared, so statuses that arrived together can be kept together.
    /// </summary>
    private void OnFrameworkUpdate(IFramework _)
    {
        var player = objects.LocalPlayer;
        if (player == null)
        {
            arrivals.Clear();
            seededArrivals = false;
            return;
        }

        var now = Environment.TickCount64;
        var list = player.StatusList;
        var present = new HashSet<(int, uint)>();
        for (var i = 0; i < list.Length; i++)
        {
            var st = list[i];
            if (st == null || st.StatusId == 0)
                continue;
            var key = (i, st.StatusId);
            present.Add(key);
            // Statuses already on you when the plugin starts have an unknown arrival time.
            if (!arrivals.ContainsKey(key))
                arrivals[key] = seededArrivals ? now : long.MinValue;
        }

        seededArrivals = true;
        foreach (var key in arrivals.Keys.Where(k => !present.Contains(k)).ToList())
            arrivals.Remove(key);
    }

    private sealed class StatusInfo
    {
        public uint Icon;
        public float Remaining;   // float.MaxValue = no timer
        public long Arrived;      // long.MinValue = unknown
        public int Index;
        // Sort key: the group's time, the group leader's index, then 0 = leader / 1 = follower.
        public float GroupTime;
        public int GroupIndex;
        public int Sub;
    }

    /// <summary>
    /// Fill in each slot's sort key by matching its icon to your status list. A status with no
    /// timer that arrived within PairWindowMs of a timed status (e.g. Beyond Death + Allagan Field) is
    /// sorted right behind that status.
    /// </summary>
    private void MatchTimers(List<Slot> slots)
    {
        var player = objects.LocalPlayer;
        if (player == null)
            return;

        var infos = new List<StatusInfo>();
        var list = player.StatusList;
        for (var i = 0; i < list.Length; i++)
        {
            var status = list[i];
            if (status == null || status.StatusId == 0 || !status.GameData.IsValid)
                continue;

            var row = status.GameData.Value;
            if (row.Icon == 0)
                continue;

            var icon = row.Icon;
            if (row.MaxStacks > 1 && status.Param > 1)
                icon += (uint)Math.Min(status.Param, row.MaxStacks) - 1;

            infos.Add(new StatusInfo
            {
                Icon = icon,
                Remaining = status.RemainingTime > 0 ? status.RemainingTime : float.MaxValue,
                Arrived = arrivals.TryGetValue((i, status.StatusId), out var t) ? t : long.MinValue,
                Index = i,
            });
        }

        var timed = infos.Where(s => s.Remaining != float.MaxValue).ToList();
        foreach (var s in infos)
        {
            s.GroupTime = s.Remaining;
            s.GroupIndex = s.Index;
            s.Sub = 0;
            if (s.Remaining != float.MaxValue || s.Arrived == long.MinValue)
                continue;

            // Untimed: find the timed status that arrived closest to it, within the window.
            StatusInfo? partner = null;
            long best = long.MaxValue;
            foreach (var t in timed)
            {
                if (t.Arrived == long.MinValue)
                    continue;
                var gap = Math.Abs(t.Arrived - s.Arrived);
                if (gap <= PairWindowMs && gap < best)
                {
                    best = gap;
                    partner = t;
                }
            }

            if (partner != null)
            {
                s.GroupTime = partner.Remaining;
                s.GroupIndex = partner.Index;
                // Literally to the LEFT of its partner, whichever way the bar is sorted.
                s.Sub = config.ShortestOnLeft ? -1 : 1;
            }
        }

        // Hand statuses out to slots with the same icon (soonest first if an icon repeats).
        var byIcon = infos
            .GroupBy(s => s.Icon)
            .ToDictionary(g => g.Key, g => new Queue<StatusInfo>(g.OrderBy(s => s.GroupTime).ThenBy(s => s.GroupIndex).ThenBy(s => s.Sub)));

        for (var i = 0; i < slots.Count; i++)
        {
            if (byIcon.TryGetValue(slots[i].IconId, out var q) && q.Count > 0)
            {
                var info = q.Dequeue();
                var s = slots[i];
                s.Remaining = info.GroupTime;
                s.GroupIndex = info.GroupIndex;
                s.Sub = info.Sub;
                slots[i] = s;
            }
        }
    }

    private void RestoreAll()
    {
        var addon = (AtkUnitBase*)gameGui.GetAddonByName(AddonName).Address;
        if (addon != null)
        {
            var uld = &addon->UldManager;
            for (var i = 0; i < uld->NodeListCount; i++)
            {
                var node = uld->NodeList[i];
                if (node != null && lastSet.ContainsKey((nint)node) && original.TryGetValue((nint)node, out var o))
                    node->SetPositionFloat(o.X, o.Y);
            }
        }

        original.Clear();
        lastSet.Clear();
    }

    private void Dump(AtkUnitBase* addon)
    {
        var uld = &addon->UldManager;
        log.Info($"DebuffOrder dump: {AddonName} has {uld->NodeListCount} nodes, sorting {(config.Enabled ? "on" : "off")}, shortestOnLeft={config.ShortestOnLeft}, mirrored={mirrored}");
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null)
                continue;
            var icon = node->Type >= (NodeType)1000 ? GetSlotIcon((AtkComponentNode*)node) : 0;
            log.Info($"  [{i}] id={node->NodeId} type={(int)node->Type} vis={node->IsVisible()} pos=({node->X},{node->Y}) icon={icon} screen=({node->ScreenX},{node->ScreenY}) scale=({node->ScaleX},{node->ScaleY}) parent={(node->ParentNode == null ? "none" : $"{node->ParentNode->NodeId} pos=({node->ParentNode->X},{node->ParentNode->Y}) scale=({node->ParentNode->ScaleX},{node->ParentNode->ScaleY})")}");
        }

        var slots = CollectSlots(addon, visibleOnly: true);
        MatchTimers(slots);
        foreach (var s in slots)
            log.Info($"  slot icon={s.IconId} orig=({s.OrigX},{s.OrigY}) sortTime={(s.Remaining == float.MaxValue ? "none/unmatched" : s.Remaining.ToString("0.0"))} group={s.GroupIndex} sub={s.Sub}");

        var player = objects.LocalPlayer;
        if (player != null)
            foreach (var st in player.StatusList)
                if (st.StatusId != 0 && st.GameData.IsValid)
                    log.Info($"  status {st.StatusId} '{st.GameData.Value.Name.ExtractText()}' icon={st.GameData.Value.Icon} cat={st.GameData.Value.StatusCategory} param={st.Param} t={st.RemainingTime:0.0}");
    }
}
