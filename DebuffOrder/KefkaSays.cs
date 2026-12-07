using System;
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

    // One record per Kefka Says debuff application. Fake/real is decided ONCE, the first frame the
    // debuff is on you, and never changed afterwards. A debuff is identified by its id plus the
    // moment it expires (now + remaining), which stays fixed for one application. That way a
    // status moving to another status-list slot, or a timer hiccup, can't look like a new debuff.
    private sealed class KefkaRecord
    {
        public uint Id;
        public long ExpireAt;
        public bool Fake;
    }

    private const long KefkaSameDebuffMs = 2_000; // expiry wobble allowed for "same application"
    private readonly List<KefkaRecord> kefkaRecords = new();
    private readonly Dictionary<int, bool> fakeByIndex = new(); // this frame: status-list index -> fake
    private bool kefkaSeeded;

    /// <summary>
    /// Every frame. New Kefka Says debuffs get their fake/real decided right now, from the boss's
    /// truth/lie flag; debuffs we've already decided keep their decision. Debuffs already on you
    /// when the plugin starts are left unmarked, since we didn't see them land.
    /// </summary>
    private void TrackKefkaSays(Dalamud.Game.ClientState.Statuses.StatusList list, long now)
    {
        fakeByIndex.Clear();
        var claimed = new HashSet<KefkaRecord>();
        for (var i = 0; i < list.Length; i++)
        {
            var st = list[i];
            if (st == null || !(NeoExdeathDebuffs.Contains(st.StatusId) || ChaosDebuffs.Contains(st.StatusId)))
                continue;

            var expire = now + (long)(st.RemainingTime * 1000);
            KefkaRecord? rec = null;
            var best = long.MaxValue;
            foreach (var r in kefkaRecords)
            {
                if (r.Id != st.StatusId || claimed.Contains(r))
                    continue;
                var gap = Math.Abs(r.ExpireAt - expire);
                if (gap <= KefkaSameDebuffMs && gap < best)
                {
                    best = gap;
                    rec = r;
                }
            }

            if (rec == null)
            {
                var lie = kefkaSeeded ? IsBossLyingFor(st.StatusId) : null;
                rec = new KefkaRecord { Id = st.StatusId, ExpireAt = expire, Fake = lie == true };
                kefkaRecords.Add(rec);
                var flag = NeoExdeathDebuffs.Contains(st.StatusId) ? neoLatch : chaosLatch;
                log.Info($"KefkaSays: status {st.StatusId} landed ({st.RemainingTime:0.0}s) -> " +
                         (!kefkaSeeded ? "already on you at load, left unmarked"
                          : lie == true ? "FAKE"
                          : lie == false ? "real"
                          : "no truth/lie flag seen, left unmarked") +
                         (flag is { } f ? $" [flag lie={f.Lie}, seen {now - f.At}ms ago]" : " [no flag seen yet]"));
            }

            claimed.Add(rec);
            fakeByIndex[i] = rec.Fake;
        }

        kefkaRecords.RemoveAll(r => !claimed.Contains(r));
        kefkaSeeded = true;
    }

    private void ResetKefkaSays()
    {
        kefkaRecords.Clear();
        fakeByIndex.Clear();
        kefkaSeeded = false;
    }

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

    // Last truth/lie flag seen on each boss, and when. BossMod and BossModReborn both latch the
    // flag when it appears on the boss and keep it until the next one, instead of only looking
    // at the moment the debuff lands (the flag can already be gone by then).
    // FFLogs (4 DMU clears): Chaos's flag comes off 0.94-0.98s BEFORE Entropy lands, so a live-only
    // check misses fake Inferno. Every cast puts a fresh flag up ~10s before its debuffs, and the next
    // flag on the same boss appears ~5s after the last one comes off, so 5s can't reach another cast.
    private const long KefkaLatchMs = 5_000;
    private (bool Lie, long At)? neoLatch, chaosLatch;

    /// <summary>Every frame: remember the newest truth/lie flag on Neo Exdeath / Chaos.</summary>
    private void UpdateKefkaLatch()
    {
        var now = Environment.TickCount64;
        foreach (var obj in objects)
        {
            if (obj is not IBattleChara { StatusList: { Address: not 0 } statuses })
                continue;
            foreach (var st in statuses)
            {
                if (st.StatusId != KefkaLiesStatus)
                    continue;
                switch (st.Param)
                {
                    case 1121: neoLatch = (true, now); break;
                    case 1122: neoLatch = (false, now); break;
                    case 1119: chaosLatch = (true, now); break;
                    case 1120: chaosLatch = (false, now); break;
                }
            }
        }
    }

    /// <summary>true = lie, false = truth, null = not a Kefka Says debuff / no signal.</summary>
    private bool? IsBossLyingFor(uint statusId)
    {
        var neo = NeoExdeathDebuffs.Contains(statusId);
        var chaos = ChaosDebuffs.Contains(statusId);
        if (!neo && !chaos)
            return null;

        // Flag still on the boss right now, or seen on it in the last 5s (needed for Entropy, see above).
        var latch = neo ? neoLatch : chaosLatch;
        if (latch is { } l && Environment.TickCount64 - l.At <= KefkaLatchMs)
            return l.Lie;

        foreach (var obj in objects)
        {
            if (obj is not IBattleChara { StatusList: { Address: not 0 } statuses })
                continue;
            foreach (var st in statuses)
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

    private bool IsFake(int index) => fakeByIndex.TryGetValue(index, out var f) && f;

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
            if (obj is not IBattleChara { StatusList: { Address: not 0 } statuses })
                continue;
            foreach (var st in statuses)
                if (st.StatusId == KefkaLiesStatus)
                    log.Info($"  KefkaSays: '{obj.Name}' has status 0x808 param={st.Param}");
        }

        var now = Environment.TickCount64;
        foreach (var r in kefkaRecords)
            log.Info($"  KefkaSays: status {r.Id} expires in {(r.ExpireAt - now) / 1000f:0.0}s fake={r.Fake} (decided when it landed)");
    }
}
