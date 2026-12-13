using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using HotbarSlot = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlot;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace MacroBar;

/// <summary>Per-frame display state of one bar slot, computed on the framework thread.</summary>
public sealed class SlotState
{
    public SlotContent Content;
    public uint IconId;
    public string Name = string.Empty;
    public bool Usable = true;
    public bool InRange = true;

    /// <summary>0..100, the white cooldown sweep. 0 = not on cooldown.</summary>
    public int CooldownPercent;

    public int CooldownSecondsLeft;
    public uint Charges;
    public bool UsesCharges;
}

/// <summary>
/// Backs every bar slot with a private, game-native <see cref="HotbarSlot"/>. Because it is the
/// game's own hotbar slot struct, the game itself resolves the icon (including combo/adjusted
/// actions), the display name, cooldown sweep, charges, usability and range, and runs it on
/// click with <see cref="RaptureHotbarModule.ExecuteSlot"/>, exactly like a real hotbar.
/// These slots are not part of any game hotbar and are never saved by the game.
/// </summary>
public sealed unsafe class SlotRuntimeStore : IDisposable
{
    private static readonly TimeSpan NameRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly Dictionary<(int BarId, int Index), Entry> entries = new();
    private readonly HashSet<(int BarId, int Index)> seen = new();
    private readonly List<(int BarId, int Index)> stale = new();
    private Entry? probe;

    public SlotState? Get(int barId, int index)
        => this.entries.TryGetValue((barId, index), out var entry) ? entry.State : null;

    /// <summary>Framework thread only.</summary>
    public void Update(Configuration config)
    {
        var hotbarModule = RaptureHotbarModule.Instance();
        if (hotbarModule == null || hotbarModule->UIModule == null)
            return;

        var now = DateTime.UtcNow;
        this.seen.Clear();

        for (var b = 0; b < config.Bars.Count; b++)
        {
            var bar = config.Bars[b];
            for (var i = 0; i < bar.Slots.Count; i++)
            {
                if (bar.GetContent(i) is not { } content)
                    continue;

                var key = (bar.Id, i);
                this.seen.Add(key);

                if (!this.entries.TryGetValue(key, out var entry))
                {
                    entry = new Entry();
                    this.entries[key] = entry;
                }

                if (entry.State.Content != content || !entry.Initialized)
                {
                    entry.Slot->Set(hotbarModule->UIModule, content.Type, content.Id);
                    entry.State.Content = content;
                    entry.Initialized = true;
                    entry.NextNameRefresh = DateTime.MinValue;
                }

                Refresh(entry, now);
            }
        }

        this.stale.Clear();
        foreach (var key in this.entries.Keys)
        {
            if (!this.seen.Contains(key))
                this.stale.Add(key);
        }

        foreach (var key in this.stale)
        {
            this.entries[key].Dispose();
            this.entries.Remove(key);
        }
    }

    /// <summary>Framework thread only. Runs the slot like clicking it on a game hotbar.</summary>
    public void Execute(int barId, int index)
    {
        if (!this.entries.TryGetValue((barId, index), out var entry) || !entry.Initialized)
            return;

        var hotbarModule = RaptureHotbarModule.Instance();
        if (hotbarModule == null)
            return;

        hotbarModule->ExecuteSlot(entry.Slot);
    }

    /// <summary>
    /// Asks the game for the icon of an arbitrary slot type/id without keeping a slot.
    /// Used to validate decoded drag payloads. Framework thread only.
    /// </summary>
    public int ProbeIcon(SlotContent content)
    {
        if (content.IsEmpty || RaptureHotbarModule.Instance() == null)
            return 0;

        this.probe ??= new Entry();
        return this.probe.Slot->GetIconIdForSlot(content.Type, content.Id);
    }

    public void Dispose()
    {
        foreach (var entry in this.entries.Values)
            entry.Dispose();
        this.entries.Clear();
        this.probe?.Dispose();
        this.probe = null;
    }

    private static void Refresh(Entry entry, DateTime now)
    {
        var slot = entry.Slot;
        var state = entry.State;

        slot->LoadIconId();
        state.IconId = slot->IconId;

        var apparentType = slot->ApparentSlotType != HotbarSlotType.Empty ? slot->ApparentSlotType : slot->CommandType;
        var apparentId = slot->ApparentSlotType != HotbarSlotType.Empty ? slot->ApparentActionId : slot->CommandId;

        var secondsLeft = 0;
        state.CooldownPercent = Math.Clamp(slot->GetSlotActionCooldownPercentage(&secondsLeft, 0), 0, 100);
        state.CooldownSecondsLeft = secondsLeft;

        state.Usable = slot->IsSlotUsable(apparentType, apparentId);
        state.InRange = !IsRangeChecked(apparentType) || slot->IsSlotActionTargetInRange();

        state.Charges = slot->GetApparentIconRecastCharges();
        state.UsesCharges = state.Charges > 1 || (apparentType == HotbarSlotType.Action && state.Charges == 0 && state.CooldownPercent > 0);

        if (now >= entry.NextNameRefresh)
        {
            entry.NextNameRefresh = now + NameRefreshInterval;
            var name = slot->GetDisplayNameForSlot(apparentType, apparentId);
            state.Name = name.HasValue ? name.ToString() : string.Empty;
        }
    }

    private static bool IsRangeChecked(HotbarSlotType type)
        => type is HotbarSlotType.Action or HotbarSlotType.PetAction or HotbarSlotType.BuddyAction
            or HotbarSlotType.GeneralAction or HotbarSlotType.CraftAction or HotbarSlotType.PhantomAction;

    private sealed class Entry : IDisposable
    {
        public Entry()
        {
            this.Slot = (HotbarSlot*)NativeMemory.AllocZeroed((nuint)sizeof(HotbarSlot));
            this.Slot->Initialize();
        }

        public HotbarSlot* Slot { get; private set; }

        public SlotState State { get; } = new();

        public bool Initialized { get; set; }

        public DateTime NextNameRefresh { get; set; }

        public void Dispose()
        {
            if (this.Slot == null)
                return;

            this.Slot->PopUpHelp.Dtor();
            NativeMemory.Free(this.Slot);
            this.Slot = null;
        }
    }
}
