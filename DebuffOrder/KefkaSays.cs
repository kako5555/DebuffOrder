using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DebuffOrder;

/// <summary>
/// Dancing Mad (Ultimate) P4 "Kefka Says": a debuff handed out while the boss is lying is
/// fake. Fake Compressed Water / Forked Lightning and fake Entropy / Dynamic Fluid are shown
/// as their opposite (what you actually have to do); fake Acceleration Bomb / Cursed Shriek
/// get a red bar above the icon (the slot's built-in "can be cleansed" bar).
///
/// The truth/lie flag is status 0x808 on the boss while it hands out debuffs (it drives the
/// blue-orb vs "?"-orb visual). Its stack value says which:
///   Neo Exdeath (Water, Lightning, Accel Bomb, Shriek): 1122 = truth, 1121 = lie
///   Chaos (Inferno = Entropy, Tsunami = Dynamic Fluid):  1120 = truth, 1119 = lie
/// We read it the moment a debuff lands on you.
/// </summary>
public sealed unsafe partial class Plugin
{
    private const ushort KefkaLiesStatus = 0x808;

    private const uint CursedShriek = 5543;
    private const uint ForkedLightning = 5544;
    private const uint CompressedWater = 5545;
    private const uint AccelerationBomb = 5546;
    private const uint Entropy = 5547;       // Inferno
    private const uint DynamicFluid = 5548;  // Tsunami

    // A fake one of these shows as its partner.
    private static readonly Dictionary<uint, uint> FakeSwap = new()
    {
        [ForkedLightning] = CompressedWater,
        [CompressedWater] = ForkedLightning,
        [Entropy] = DynamicFluid,
        [DynamicFluid] = Entropy,
    };

    private static readonly Dictionary<uint, uint> StatusIcon = new()
    {
        [ForkedLightning] = 215623,
        [CompressedWater] = 215696,
        [Entropy] = 215902,
        [DynamicFluid] = 215903,
    };

    private static readonly HashSet<uint> NeoExdeathDebuffs = [CursedShriek, ForkedLightning, CompressedWater, AccelerationBomb];
    private static readonly HashSet<uint> ChaosDebuffs = [Entropy, DynamicFluid];

    // Per status (status-list index + id): true = it was handed out as a lie.
    private readonly Dictionary<(int, uint), bool> fakes = new();

    // Slot icons we've swapped: original icon, the icon we show, and the texture resource we
    // loaded (so we notice when the game puts a different debuff in that slot).
    private readonly Dictionary<nint, (uint Orig, uint Shown, nint Res)> swapped = new();

    // The slot's built-in bar above the icon (the game's "can be cleansed" marker,
    // IconTextRelease) that we've turned on and coloured red, with how it looked before.
    private readonly Dictionary<nint, (bool Visible, byte R, byte G, byte B, short Ar, short Ag, short Ab)> greyed = new();

    /// <summary>The hidden "can be cleansed" bar above a slot's icon, if it has one.</summary>
    private static AtkResNode* FindReleaseBar(AtkResNode* slot)
    {
        var comp = ((AtkComponentNode*)slot)->Component;
        if (comp == null)
            return null;
        var uld = &comp->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var n = uld->NodeList[i];
            if (n == null || n->Type != NodeType.Image)
                continue;
            var img = (AtkImageNode*)n;
            var res = CurrentResource(img);
            if (res == null || res->TexFileResourceHandle == null)
                continue;
            if (res->TexFileResourceHandle->ResourceHandle.FileName.ToString().Contains("IconTextRelease"))
                return n;
        }
        return null;
    }

    /// <summary>Called when a debuff lands on you (or is re-applied).</summary>
    private void NoteKefkaSaysArrival((int, uint) key)
    {
        var lie = IsBossLyingFor(key.Item2);
        if (lie == true)
            fakes[key] = true;
        else
            fakes.Remove(key);
    }

    /// <summary>true = lie, false = truth, null = not a Kefka Says debuff / no signal.</summary>
    private bool? IsBossLyingFor(uint statusId)
    {
        var neo = NeoExdeathDebuffs.Contains(statusId);
        var chaos = ChaosDebuffs.Contains(statusId);
        if (!neo && !chaos)
            return null;

        foreach (var obj in objects)
        {
            if (obj is not IBattleChara bc)
                continue;
            foreach (var st in bc.StatusList)
            {
                if (st.StatusId != KefkaLiesStatus)
                    continue;
                var p = st.Param;
                if (neo && p == 1121) return true;
                if (neo && p == 1122) return false;
                if (chaos && p == 1119) return true;
                if (chaos && p == 1120) return false;
            }
        }

        return null;
    }

    private bool IsFake(int index, uint statusId) => fakes.TryGetValue((index, statusId), out var f) && f;

    private void ForgetFakes(HashSet<(int, uint)> present)
    {
        foreach (var key in fakes.Keys.Where(k => !present.Contains(k)).ToList())
            fakes.Remove(key);
    }

    private static AtkTextureResource* CurrentResource(AtkImageNode* img)
    {
        if (img->PartsList == null || img->PartId >= img->PartsList->PartCount)
            return null;
        var asset = img->PartsList->Parts[img->PartId].UldAsset;
        return asset == null ? null : asset->AtkTexture.Resource;
    }

    /// <summary>If we swapped this slot's icon, report the real icon so matching still works.</summary>
    private uint ResolveSwappedIcon(AtkImageNode* image, uint icon)
    {
        if (image == null || !swapped.TryGetValue((nint)image, out var rec))
            return icon;
        if ((nint)CurrentResource(image) == rec.Res && icon == rec.Shown)
            return rec.Orig;
        swapped.Remove((nint)image); // the game put a different debuff in this slot
        return icon;
    }

    /// <summary>Swap / grey the fake debuffs. Pass null to put everything back.</summary>
    private void ApplyKefkaSays(AtkUnitBase* addon, List<Slot>? slots)
    {
        var wantSwap = new Dictionary<nint, (uint Orig, uint Shown)>();
        var wantGrey = new HashSet<nint>();
        if (slots != null)
        {
            foreach (var s in slots)
            {
                if (!s.Fake || s.Image == null)
                    continue;
                if (config.KefkaSwapFakes && FakeSwap.TryGetValue(s.StatusId, out var partner))
                    wantSwap[(nint)s.Image] = (s.IconId, StatusIcon[partner]);
                else if (config.KefkaRedBarFakes)
                {
                    var bar = FindReleaseBar(s.Node);
                    if (bar != null)
                        wantGrey.Add((nint)bar);
                }
            }
        }

        foreach (var key in swapped.Keys.Where(k => !wantSwap.ContainsKey(k)).ToList())
        {
            if (addon != null && ImageStillInAddon(addon, key))
                ((AtkImageNode*)key)->LoadIconTexture(swapped[key].Orig, 0);
            swapped.Remove(key);
        }

        foreach (var (key, want) in wantSwap)
        {
            if (swapped.TryGetValue(key, out var have) && have.Shown == want.Shown)
                continue;
            var img = (AtkImageNode*)key;
            img->LoadIconTexture(want.Shown, 0);
            swapped[key] = (want.Orig, want.Shown, (nint)CurrentResource(img));
        }

        foreach (var key in greyed.Keys.Where(k => !wantGrey.Contains(k)).ToList())
        {
            if (addon != null && ImageStillInAddon(addon, key))
            {
                var n = (AtkResNode*)key;
                var o = greyed[key];
                n->MultiplyRed = o.R;
                n->MultiplyGreen = o.G;
                n->MultiplyBlue = o.B;
                n->AddRed = o.Ar;
                n->AddGreen = o.Ag;
                n->AddBlue = o.Ab;
                n->ToggleVisibility(o.Visible);
            }
            greyed.Remove(key);
        }

        foreach (var key in wantGrey)
        {
            var n = (AtkResNode*)key;
            if (!greyed.ContainsKey(key))
                greyed[key] = (n->IsVisible(), n->MultiplyRed, n->MultiplyGreen, n->MultiplyBlue, n->AddRed, n->AddGreen, n->AddBlue);
            // Show the bar above the icon, solid red. The icon itself is left alone.
            n->ToggleVisibility(true);
            n->MultiplyRed = 100;
            n->MultiplyGreen = 10;
            n->MultiplyBlue = 10;
            n->AddRed = 80;
            n->AddGreen = 0;
            n->AddBlue = 0;
        }
    }

    private void DumpKefkaSays()
    {
        foreach (var obj in objects)
        {
            if (obj is not IBattleChara bc)
                continue;
            foreach (var st in bc.StatusList)
                if (st.StatusId == KefkaLiesStatus)
                    log.Info($"  KefkaSays: '{obj.Name}' has status 0x808 param={st.Param}");
        }

        foreach (var (key, fake) in fakes)
            log.Info($"  KefkaSays: status {key.Item2} (slot {key.Item1}) fake={fake}");
    }
}
