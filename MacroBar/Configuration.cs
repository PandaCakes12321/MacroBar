using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace MacroBar;

/// <summary>Which macro set a macro lives in. Matches the game's set numbering.</summary>
public enum MacroSet
{
    Individual = 0,
    Shared = 1,
}

/// <summary>A reference to one in-game macro (set + index 0..99).</summary>
public readonly record struct MacroRef(MacroSet Set, int Index)
{
    public bool IsValid => Index is >= 0 and < MacroCache.MacrosPerSet && Set is MacroSet.Individual or MacroSet.Shared;

    public override string ToString() => $"{(Set == MacroSet.Individual ? "Individual" : "Shared")} macro #{Index}";
}

/// <summary>
/// What a bar slot holds, using the game's own hotbar slot types (action, macro, item, emote, ...),
/// so a slot behaves exactly like the same thing placed on a game hotbar.
/// </summary>
public readonly record struct SlotContent(RaptureHotbarModule.HotbarSlotType Type, uint Id)
{
    /// <summary>Hotbars encode macros as index (Individual) or 256 + index (Shared).</summary>
    private const uint SharedMacroOffset = 256;

    public bool IsEmpty => this.Type == RaptureHotbarModule.HotbarSlotType.Empty;

    public static SlotContent FromMacro(MacroRef macro)
        => new(RaptureHotbarModule.HotbarSlotType.Macro, (uint)macro.Index + (macro.Set == MacroSet.Shared ? SharedMacroOffset : 0u));

    public MacroRef? AsMacro()
    {
        if (this.Type != RaptureHotbarModule.HotbarSlotType.Macro)
            return null;

        var macro = this.Id >= SharedMacroOffset
            ? new MacroRef(MacroSet.Shared, (int)(this.Id - SharedMacroOffset))
            : new MacroRef(MacroSet.Individual, (int)this.Id);
        return macro.IsValid ? macro : null;
    }

    public override string ToString() => this.AsMacro() is { } m ? m.ToString() : $"{this.Type} #{this.Id}";
}

/// <summary>Serialized contents of a slot. A null slot in <see cref="BarConfig.Slots"/> means empty.</summary>
[Serializable]
public sealed class SlotConfig
{
    /// <summary><see cref="RaptureHotbarModule.HotbarSlotType"/> stored as a number.</summary>
    public int Type;
    public uint Id;

    public SlotConfig()
    {
    }

    public SlotConfig(SlotContent content)
    {
        Type = (int)content.Type;
        Id = content.Id;
    }

    public SlotContent ToContent() => new((RaptureHotbarModule.HotbarSlotType)Type, Id);
}

[Serializable]
public sealed class BarConfig
{
    public int Id;
    public string Name = "Bar";

    public bool Visible = true;
    public bool LockPosition;
    public bool LockButtons;

    public int Rows = 1;
    public int Columns = 10;
    public float ButtonSize = 40f;
    public float Padding = 4f;

    public float IconOpacity = 1f;
    public float BackgroundOpacity = 0.35f;
    public bool ShowNames;
    public bool ShowCooldownText = true;

    public bool HasPosition;
    public float PosX;
    public float PosY;

    public List<SlotConfig?> Slots = new();

    public int SlotCount => Math.Max(1, Rows) * Math.Max(1, Columns);

    public SlotContent? GetContent(int index)
    {
        if (index < 0 || index >= Slots.Count || Slots[index] is not { } slot)
            return null;

        var content = slot.ToContent();
        return content.IsEmpty ? null : content;
    }

    /// <summary>Grows or shrinks <see cref="Slots"/> to Rows x Columns, keeping existing slots in order.</summary>
    public void NormalizeSlots()
    {
        Rows = Math.Clamp(Rows, 1, 12);
        Columns = Math.Clamp(Columns, 1, 24);
        var count = SlotCount;
        while (Slots.Count < count)
            Slots.Add(null);
        if (Slots.Count > count)
            Slots.RemoveRange(count, Slots.Count - count);
    }
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;

    public int NextBarId = 1;
    public List<BarConfig> Bars = new();

    /// <summary>Accept things dragged from the game UI (Actions &amp; Traits, Macro window, hotbars, ...).</summary>
    public bool EnableGameDrag = true;

    /// <summary>
    /// When something is dragged from a game hotbar onto a bar, the game removes it from the hotbar
    /// (it was dropped "outside"). If true, the plugin puts it back so the drag acts as a copy.
    /// </summary>
    public bool KeepGameHotbarSlot = true;

    public BarConfig AddBar()
    {
        var bar = new BarConfig
        {
            Id = NextBarId++,
        };
        bar.Name = $"Bar {bar.Id}";
        bar.NormalizeSlots();
        Bars.Add(bar);
        return bar;
    }

    /// <summary>Upgrades configs written by older versions of the plugin.</summary>
    public void Migrate()
    {
        if (Version < 2)
        {
            // v1 slots stored macro set/index in a different shape; they cannot be read as hotbar slots.
            foreach (var bar in Bars)
                bar.Slots.Clear();
        }

        Version = CurrentVersion;
    }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
