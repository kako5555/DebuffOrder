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
public sealed unsafe partial class Plugin : IDalamudPlugin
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
        public AtkImageNode* Image;
        public uint IconId;
        public float OrigX, OrigY;
        public float Remaining;
        public int GroupIndex;
        public int Sub;
        public int OrigIndex;
        public long Arrived;
        public uint StatusId;
        public bool Fake;
        public float Shown;   // seconds on the slot's own timer text; NaN = no timer shown
        public bool Matched;
    }

    // Last seen remaining time per status, to spot re-applications (timer jumps back up).
    private readonly Dictionary<(int, uint), float> lastRemaining = new();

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
        if (config.Migrate())
            pi.SavePluginConfig(config);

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
            ImGui.Spacing();

            var hl = config.HighlightNewest;
            if (ImGui.Checkbox("Enlarge the newest debuff", ref hl))
            {
                config.HighlightNewest = hl;
                pi.SavePluginConfig(config);
            }

            if (config.HighlightNewest)
            {
                var hs = config.HighlightScale;
                ImGui.SetNextItemWidth(160);
                if (ImGui.SliderFloat("Size", ref hs, 1.05f, 1.4f, "%.2fx"))
                {
                    config.HighlightScale = hs;
                    pi.SavePluginConfig(config);
                }
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            ImGui.Text("DMU P4 Kefka Says (fake debuffs):");

            var ks = config.KefkaSwapFakes;
            if (ImGui.Checkbox("Swap fake debuffs for the real ones", ref ks))
            {
                config.KefkaSwapFakes = ks;
                pi.SavePluginConfig(config);
            }
            ImGui.TextDisabled("Fake Water <-> Lightning, fake Inferno <-> Tsunami.");

            var kb = config.KefkaRedBarFakes;
            if (ImGui.Checkbox("Red bar on fake debuffs", ref kb))
            {
                config.KefkaRedBarFakes = kb;
                pi.SavePluginConfig(config);
            }
            ImGui.TextDisabled(config.KefkaSwapFakes
                ? "Swapping is on, so only fake Accel Bomb / Shriek get the bar."
                : "Every fake debuff gets the bar.");

            ImGui.Spacing();
            ImGui.Separator();
            if (ImGui.Button("Dump debug info to log"))
                dumpNextFrame = true;
        }

        ImGui.End();
    }

    private void OnFinalize(AddonEvent type, AddonArgs args)
    {
        enlarged.Clear();
        swapped.Clear();
        greyed.Clear();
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

            if (config.Enabled || config.HighlightNewest || config.KefkaSwapFakes || config.KefkaRedBarFakes)
            {
                var slots = CollectSlots(addon, visibleOnly: true);
                MatchTimers(slots);
                if (config.Enabled)
                    Sort(slots);
                Highlight(addon, config.HighlightNewest ? slots : null);
                ApplyKefkaSays(addon, config.KefkaSwapFakes || config.KefkaRedBarFakes ? slots : null);
            }
            else
            {
                Highlight(addon, null);
                ApplyKefkaSays(addon, null);
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "DebuffOrder: sorting failed, turning it off.");
            config.Enabled = false;
            RestoreAll();
        }
    }

    // Icon image nodes we've enlarged, with their original scale/origin so we can put it back.
    private readonly Dictionary<nint, (float Sx, float Sy, float Ox, float Oy)> enlarged = new();

    /// <summary>
    /// Make the most recently applied debuff(s) slightly bigger. Only the icon image grows
    /// (from its centre), so the timer and neighbouring slots stay put. Debuffs that landed
    /// together (within PairWindowMs) all grow. Pass null to put everything back.
    /// </summary>
    private void Highlight(AtkUnitBase* addon, List<Slot>? slots)
    {
        var want = new HashSet<nint>();
        if (slots != null && slots.Count > 0)
        {
            var newest = slots.Max(s => s.Arrived);
            if (newest != long.MinValue)
                foreach (var s in slots)
                    if (s.Arrived != long.MinValue && newest - s.Arrived <= PairWindowMs && s.Image != null)
                        want.Add((nint)s.Image);
        }

        foreach (var key in enlarged.Keys.Where(k => !want.Contains(k)).ToList())
        {
            if (addon != null && ImageStillInAddon(addon, key))
            {
                var n = (AtkResNode*)key;
                var o = enlarged[key];
                n->OriginX = o.Ox;
                n->OriginY = o.Oy;
                n->SetScale(o.Sx, o.Sy);
            }
            enlarged.Remove(key);
        }

        foreach (var key in want)
        {
            var n = (AtkResNode*)key;
            if (!enlarged.ContainsKey(key))
                enlarged[key] = (n->ScaleX, n->ScaleY, n->OriginX, n->OriginY);
            n->OriginX = n->Width / 2f;
            n->OriginY = n->Height / 2f;
            n->SetScale(config.HighlightScale, config.HighlightScale);
        }
    }

    private static bool ImageStillInAddon(AtkUnitBase* addon, nint image)
    {
        var uld = &addon->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type < (NodeType)1000)
                continue;
            var comp = ((AtkComponentNode*)node)->Component;
            if (comp == null)
                continue;
            for (var j = 0; j < comp->UldManager.NodeListCount; j++)
                if ((nint)comp->UldManager.NodeList[j] == image)
                    return true;
        }
        return false;
    }

    private void Sort(List<Slot> slots)
    {
        if (slots.Count < 2)
            return;

        // The positions on offer: the visible slots' native positions, first slot first
        // (top row before bottom row, left before right).
        var positions = slots
            .Select(s => (s.OrigX, s.OrigY))
            .OrderBy(p => MathF.Round(p.OrigY))
            .ThenBy(p => p.OrigX)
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

            var icon = GetSlotIcon((AtkComponentNode*)node, out var image);
            if (icon == 0)
                continue;
            icon = ResolveSwappedIcon(image, icon);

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
                Image = image,
                IconId = icon,
                OrigX = orig.X,
                OrigY = orig.Y,
                Shown = GetSlotTimer((AtkComponentNode*)node),
                Remaining = float.MaxValue,
                GroupIndex = int.MaxValue,
                OrigIndex = result.Count,
            });
        }

        return result;
    }

    /// <summary>Icon id shown in a status slot, or 0 if this component isn't a status slot.</summary>
    private static uint GetSlotIcon(AtkComponentNode* compNode, out AtkImageNode* image)
    {
        image = null;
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
            {
                image = img;
                return id % 1_000_000;
            } // strip the HQ/hi-res offset if present

            // IconId isn't filled in for these slots, so read it from the texture path,
            // e.g. "ui/icon/215000/215727_hr1.tex" -> 215727.
            if (res->TexFileResourceHandle == null)
                continue;
            var path = res->TexFileResourceHandle->ResourceHandle.FileName.ToString();
            var fromPath = IconFromPath(path);
            if (fromPath != 0)
            {
                image = img;
                return fromPath;
            }
        }

        return 0;
    }

    /// <summary>
    /// Seconds shown on the slot's own countdown text ("7", "13", "2m", "1h"), or NaN if the
    /// slot shows no timer. The game rounds this, so it's only good to about a second.
    /// </summary>
    private static float GetSlotTimer(AtkComponentNode* compNode)
    {
        var comp = compNode->Component;
        if (comp == null)
            return float.NaN;

        var uld = &comp->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var n = uld->NodeList[i];
            if (n == null || n->Type != NodeType.Text || !n->IsVisible())
                continue;
            var t = ParseTimer(((AtkTextNode*)n)->NodeText.ToString());
            if (!float.IsNaN(t))
                return t;
        }

        return float.NaN;
    }

    internal static float ParseTimer(string text)
    {
        // Strip SeString payload junk: keep digits, '.', and unit letters.
        var s = new string(text.Where(c => char.IsAsciiDigit(c) || c == '.' || char.IsAsciiLetter(c)).ToArray()).ToLowerInvariant();
        var end = 0;
        while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] == '.'))
            end++;
        if (end == 0 || !float.TryParse(s[..end], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
            return float.NaN;
        var unit = end < s.Length ? s[end] : 's';
        return unit switch
        {
            'm' => v * 60f,
            'h' => v * 3600f,
            'd' => v * 86400f,
            _ => v,
        };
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
            ResetKefkaSays();
            return;
        }

        var now = Environment.TickCount64;
        UpdateKefkaLatch();
        var list = player.StatusList;
        if (list == null || list.Address == 0)
            return;
        TrackKefkaSays(list, now);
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
            {
                arrivals[key] = seededArrivals ? now : long.MinValue;
            }
            // Same debuff applied again (timer refreshed upward) counts as newly applied.
            // (Only for sorting/highlight; Kefka Says fake marks are decided in TrackKefkaSays.)
            else if (lastRemaining.TryGetValue(key, out var prev) && st.RemainingTime > prev + 1f)
            {
                arrivals[key] = now;
            }
            lastRemaining[key] = st.RemainingTime;
        }

        seededArrivals = true;
        foreach (var key in arrivals.Keys.Where(k => !present.Contains(k)).ToList())
            arrivals.Remove(key);
        foreach (var key in lastRemaining.Keys.Where(k => !present.Contains(k)).ToList())
            lastRemaining.Remove(key);

    }

    private sealed class StatusInfo
    {
        public uint Icon;
        public uint BaseIcon;     // the status's own icon; stacked statuses use BaseIcon..BaseIcon+IconSpan-1
        public uint IconSpan;
        public bool Buff;
        public float Remaining;   // float.MaxValue = no timer
        public long Arrived;      // long.MinValue = unknown
        public int Index;
        public uint StatusId;
        public bool Fake;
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
        if (list == null || list.Address == 0)
            return;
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
                BaseIcon = row.Icon,
                IconSpan = Math.Max(1u, (uint)row.MaxStacks),
                Buff = row.StatusCategory == 1,
                Remaining = status.RemainingTime > 0 ? status.RemainingTime : float.MaxValue,
                Arrived = arrivals.TryGetValue((i, status.StatusId), out var t) ? t : long.MinValue,
                Index = i,
                StatusId = status.StatusId,
                Fake = IsFake(i),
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

        // Pair slots with statuses. Works for any debuff, no per-fight data:
        //  - the icon must belong to the status (exact, or anywhere in its stack-icon range);
        //  - among those, the status whose timer is closest to the number the slot itself shows
        //    wins, so repeated icons (two Tele-portents, several arrows) get the right timers;
        //  - cheapest pairs are taken first, one status per slot.
        var pairs = new List<(float Cost, int Slot, StatusInfo Info)>();
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            foreach (var info in infos)
            {
                float cost;
                if (info.Icon == slot.IconId)
                    cost = 0;
                else if (slot.IconId >= info.BaseIcon && slot.IconId < info.BaseIcon + info.IconSpan)
                    cost = 100;
                else
                    continue;

                if (info.Buff)
                    cost += 1000; // enfeeblement bar: prefer debuffs if a buff shares the icon

                var hasTimer = info.Remaining != float.MaxValue;
                var shown = !float.IsNaN(slot.Shown);
                if (hasTimer && shown)
                    cost += Math.Abs(info.Remaining - slot.Shown);
                else if (hasTimer != shown)
                    cost += 50; // one shows a timer, the other has none

                pairs.Add((cost, i, info));
            }
        }

        var usedSlots = new HashSet<int>();
        var usedInfos = new HashSet<StatusInfo>();
        foreach (var (_, i, info) in pairs.OrderBy(p => p.Cost).ThenBy(p => p.Info.Index))
        {
            if (usedSlots.Contains(i) || usedInfos.Contains(info))
                continue;
            usedSlots.Add(i);
            usedInfos.Add(info);

            var s = slots[i];
            s.Remaining = info.GroupTime;
            s.GroupIndex = info.GroupIndex;
            s.Sub = info.Sub;
            s.Arrived = info.Arrived;
            s.StatusId = info.StatusId;
            s.Fake = info.Fake;
            s.Matched = true;
            slots[i] = s;
        }

        // Anything we still couldn't identify sorts by the timer it shows on screen,
        // so an unknown debuff never ends up stuck at the far end.
        for (var i = 0; i < slots.Count; i++)
        {
            if (usedSlots.Contains(i) || float.IsNaN(slots[i].Shown))
                continue;
            var s = slots[i];
            s.Remaining = s.Shown;
            slots[i] = s;
        }
    }

    private void RestoreAll()
    {
        var addon = (AtkUnitBase*)gameGui.GetAddonByName(AddonName).Address;
        Highlight(addon, null);
        ApplyKefkaSays(addon, null);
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
        log.Info($"DebuffOrder dump: {AddonName} has {uld->NodeListCount} nodes, sorting {(config.Enabled ? "on" : "off")}, shortestOnLeft={config.ShortestOnLeft}");
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null)
                continue;
            var icon = node->Type >= (NodeType)1000 ? GetSlotIcon((AtkComponentNode*)node, out _) : 0;
            log.Info($"  [{i}] id={node->NodeId} type={(int)node->Type} vis={node->IsVisible()} pos=({node->X},{node->Y}) icon={icon} screen=({node->ScreenX},{node->ScreenY}) scale=({node->ScaleX},{node->ScaleY}) parent={(node->ParentNode == null ? "none" : $"{node->ParentNode->NodeId} pos=({node->ParentNode->X},{node->ParentNode->Y}) scale=({node->ParentNode->ScaleX},{node->ParentNode->ScaleY})")}");
        }

        var slots = CollectSlots(addon, visibleOnly: true);
        MatchTimers(slots);
        foreach (var s in slots)
        {
            log.Info($"  slot icon={s.IconId} shown={(float.IsNaN(s.Shown) ? "-" : s.Shown.ToString("0"))} matched={(s.Matched ? s.StatusId.ToString() : "NO")} orig=({s.OrigX},{s.OrigY}) size={s.Node->Width}x{s.Node->Height} sortTime={(s.Remaining == float.MaxValue ? "none/unmatched" : s.Remaining.ToString("0.0"))} group={s.GroupIndex} sub={s.Sub} arrived={(s.Arrived == long.MinValue ? "unknown" : (Environment.TickCount64 - s.Arrived) + "ms ago")}");

            // Everything inside the slot, to find a frame piece we can colour as a border.
            var comp = ((AtkComponentNode*)s.Node)->Component;
            if (comp == null)
                continue;
            var cu = &comp->UldManager;
            for (var j = 0; j < cu->NodeListCount; j++)
            {
                var c = cu->NodeList[j];
                if (c == null)
                    continue;
                var extra = "";
                if (c->Type == NodeType.Image)
                {
                    var img = (AtkImageNode*)c;
                    var tex = "";
                    if (img->PartsList != null && img->PartId < img->PartsList->PartCount)
                    {
                        var part = img->PartsList->Parts[img->PartId];
                        var asset = part.UldAsset;
                        if (asset != null && asset->AtkTexture.Resource != null && asset->AtkTexture.Resource->TexFileResourceHandle != null)
                            tex = asset->AtkTexture.Resource->TexFileResourceHandle->ResourceHandle.FileName.ToString();
                        extra = $" part={img->PartId}/{img->PartsList->PartCount} uv=({part.U},{part.V} {part.Width}x{part.Height}) tex={tex}";
                    }
                }
                else if (c->Type == NodeType.Text)
                {
                    extra = $" text='{((AtkTextNode*)c)->NodeText}'";
                }
                log.Info($"      child id={c->NodeId} type={c->Type} vis={c->IsVisible()} pos=({c->X},{c->Y}) size={c->Width}x{c->Height} add=({c->AddRed},{c->AddGreen},{c->AddBlue}) mul=({c->MultiplyRed},{c->MultiplyGreen},{c->MultiplyBlue}) alpha={c->Color.A}{extra}");
            }
        }

        DumpKefkaSays();

        var player = objects.LocalPlayer;
        if (player?.StatusList is { Address: not 0 })
            foreach (var st in player.StatusList)
                if (st.StatusId != 0 && st.GameData.IsValid)
                    log.Info($"  status {st.StatusId} '{st.GameData.Value.Name.ExtractText()}' icon={st.GameData.Value.Icon} cat={st.GameData.Value.StatusCategory} maxStacks={st.GameData.Value.MaxStacks} param={st.Param} t={st.RemainingTime:0.0}");
    }
}
