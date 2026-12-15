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

/// <summary>Serialized contents of a slot (legacy v2 linear list entry).</summary>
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

/// <summary>
/// One stored slot, addressed by its grid position. Cells outside the visible Rows x Columns
/// are kept, so shrinking a bar only hides slots and growing it brings them back.
/// </summary>
[Serializable]
public sealed class SlotCell
{
    public int Row;
    public int Col;

    /// <summary><see cref="RaptureHotbarModule.HotbarSlotType"/> stored as a number.</summary>
    public int Type;
    public uint Id;

    public SlotContent ToContent() => new((RaptureHotbarModule.HotbarSlotType)Type, Id);
}

[Serializable]
public sealed class BarConfig
{
    public const int MaxRows = 12;
    public const int MaxColumns = 24;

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

    /// <summary>Show the padlock beside the bar that toggles <see cref="LockButtons"/>.</summary>
    public bool ShowLockButton = true;

    public bool HasPosition;
    public float PosX;
    public float PosY;

    /// <summary>Every stored slot, visible or hidden, by grid position.</summary>
    public List<SlotCell> Cells = new();

    /// <summary>Legacy (config v2): linear slot list laid out with the Columns of that time. Migrated into <see cref="Cells"/>.</summary>
    public List<SlotConfig?>? Slots;

    // Lookup built from Cells; private, so it is not serialized.
    private Dictionary<(int Row, int Col), SlotCell>? cellLookup;

    /// <summary>Number of visible slots (Rows x Columns). Visible slot index = row * Columns + col.</summary>
    public int SlotCount => Math.Max(1, Rows) * Math.Max(1, Columns);

    /// <summary>Stored slots that are outside the visible grid right now.</summary>
    public int HiddenSlotCount
    {
        get
        {
            var hidden = 0;
            foreach (var cell in Cells)
            {
                if (cell.Row >= Rows || cell.Col >= Columns)
                    hidden++;
            }

            return hidden;
        }
    }

    public SlotContent? GetContent(int index)
    {
        if (!TryGetPosition(index, out var pos))
            return null;

        if (!Lookup().TryGetValue(pos, out var cell))
            return null;

        var content = cell.ToContent();
        return content.IsEmpty ? null : content;
    }

    /// <summary>Sets (or clears, with null) the visible slot at <paramref name="index"/>.</summary>
    public void SetContent(int index, SlotContent? content)
    {
        if (!TryGetPosition(index, out var pos))
            return;

        var lookup = Lookup();
        if (lookup.TryGetValue(pos, out var existing))
        {
            Cells.Remove(existing);
            lookup.Remove(pos);
        }

        if (content is not { IsEmpty: false } c)
            return;

        var cell = new SlotCell { Row = pos.Row, Col = pos.Col, Type = (int)c.Type, Id = c.Id };
        Cells.Add(cell);
        lookup[pos] = cell;
    }

    /// <summary>Clears every stored slot, including hidden ones.</summary>
    public void ClearAll()
    {
        Cells.Clear();
        cellLookup = null;
    }

    /// <summary>Clamps the grid size. Never removes stored slots; slots outside the grid are only hidden.</summary>
    public void ClampGrid()
    {
        Rows = Math.Clamp(Rows, 1, MaxRows);
        Columns = Math.Clamp(Columns, 1, MaxColumns);
    }

    /// <summary>Moves a v2 linear slot list into position-addressed cells.</summary>
    public void MigrateLinearSlots()
    {
        if (Slots == null)
            return;

        var columns = Math.Clamp(Columns, 1, MaxColumns);
        for (var i = 0; i < Slots.Count; i++)
        {
            if (Slots[i] is not { } slot)
                continue;

            var content = slot.ToContent();
            if (content.IsEmpty)
                continue;

            Cells.RemoveAll(c => c.Row == i / columns && c.Col == i % columns);
            Cells.Add(new SlotCell { Row = i / columns, Col = i % columns, Type = slot.Type, Id = slot.Id });
        }

        Slots = null;
        cellLookup = null;
    }

    private bool TryGetPosition(int index, out (int Row, int Col) pos)
    {
        pos = default;
        if (index < 0 || index >= SlotCount)
            return false;

        var columns = Math.Max(1, Columns);
        pos = (index / columns, index % columns);
        return true;
    }

    private Dictionary<(int Row, int Col), SlotCell> Lookup()
    {
        if (cellLookup != null)
            return cellLookup;

        cellLookup = new Dictionary<(int Row, int Col), SlotCell>();
        foreach (var cell in Cells)
            cellLookup[(cell.Row, cell.Col)] = cell; // last one wins if the file has duplicates
        return cellLookup;
    }
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public const int CurrentVersion = 3;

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

    /// <summary>Keep bars on screen in Group Pose (Dalamud hides plugin UI there by default).</summary>
    public bool ShowInGpose = true;

    /// <summary>A middle-click anywhere (outside other plugin windows) hides or shows all bars.</summary>
    public bool MiddleClickToggle = true;

    public BarConfig AddBar()
    {
        var bar = new BarConfig
        {
            Id = NextBarId++,
        };
        bar.Name = $"Bar {bar.Id}";
        bar.ClampGrid();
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
                bar.Slots = null;
        }

        if (Version < 3)
        {
            // v2 stored a linear list that was truncated when the grid shrank; v3 stores cells by row/column.
            foreach (var bar in Bars)
                bar.MigrateLinearSlots();
        }

        foreach (var bar in Bars)
            bar.Slots = null;

        Version = CurrentVersion;
    }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
