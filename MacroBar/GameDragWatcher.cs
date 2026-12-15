using System;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace MacroBar;

/// <summary>
/// Watches the game's own drag-and-drop state (AtkStage -> AtkDragDropManager) so anything dragged
/// in the game UI - a skill from Actions &amp; Traits, an emote, a macro, a game hotbar slot, an
/// inventory item, a mount... - can be dropped onto an ImGui bar slot.
///
/// Decoding is driven by the window the drag started in (found by walking the drag component's
/// node tree up to its addon), not by the <see cref="DragDropType"/> label alone: the labels of the
/// hotbar-style drag types in FFXIVClientStructs are not reliable, and guessing from them put
/// unrelated items on slots. Payload layout per FFXIVClientStructs: Int1 = index / InventoryType,
/// Int2 = ActionId / EmoteId / ItemId / InventorySlotIndex / MacroIndex.
///
/// Rules:
///  * Game hotbar source: read the hotbar slot itself (type comes from the slot, not the drag).
///  * Inventory windows: item from InventoryManager (container Int1, slot Int2). Items are accepted
///    ONLY from inventory windows; an id is never guessed to be an item.
///  * Actions &amp; Traits, Emote, Macro, Mount/Minion guides, Gear Set list: slot type from the window,
///    id = Int2, validated by asking the game for its icon.
///  * Unknown window: plain (non hotbar-style, non item) drag types only, validated by icon. Otherwise rejected.
/// </summary>
public sealed unsafe class GameDragWatcher
{
    private const int SlotsPerHotbar = 16;

    private readonly SlotRuntimeStore store;

    private (DragDropType Type, int Int1, int Int2, short Ref) decodedKey;
    private DecodeResult decoded;

    public GameDragWatcher(SlotRuntimeStore store)
    {
        this.store = store;
    }

    /// <summary>What is being dragged in the game UI right now, if it can go on a bar.</summary>
    public SlotContent? ActiveContent { get; private set; }

    /// <summary>Set when a game drag ended; consumed by the draw loop.</summary>
    public DropInfo? PendingDrop { get; set; }

    // Raw values of the last observed drag, kept for the debug readout.
    public bool IsDragging { get; private set; }
    public bool ReclickToDrop { get; private set; }
    public bool LastSeenAny { get; private set; }
    public DragDropType LastType { get; private set; }
    public int LastInt1 { get; private set; }
    public int LastInt2 { get; private set; }
    public short LastReferenceIndex { get; private set; }
    public string LastSource { get; private set; } = string.Empty;
    public string LastDecodeNote { get; private set; } = string.Empty;
    public SlotContent? LastDecoded { get; private set; }

    /// <summary>One copy-pasteable line describing the last game drag.</summary>
    public string DebugLine =>
        $"MacroBar {typeof(GameDragWatcher).Assembly.GetName().Version} drag: source={(this.LastSource.Length > 0 ? this.LastSource : "?")} " +
        $"type={(int)this.LastType} (as general: {NormalizeDragType(this.LastType)}) " +
        $"int1={this.LastInt1} int2={this.LastInt2} ref={this.LastReferenceIndex} " +
        $"decoded={(this.LastDecoded is { } d ? $"{d.Type}:{d.Id}" : "none")} note=\"{this.LastDecodeNote}\"";

    public readonly record struct DropInfo(SlotContent Content, int SourceHotbarId, int SourceSlotId)
    {
        public bool FromGameHotbar => this.SourceHotbarId >= 0;
    }

    private readonly record struct DecodeResult(SlotContent? Content, int HotbarId, int SlotId, string Note);

    /// <summary>Framework thread.</summary>
    public void Poll(bool enabled)
    {
        var stage = AtkStage.Instance();
        if (stage == null)
        {
            this.ActiveContent = null;
            this.IsDragging = false;
            return;
        }

        var manager = &stage->DragDropManager;
        var wasActive = this.ActiveContent;
        var wasDecoded = this.decoded;

        this.IsDragging = manager->IsDragging;
        this.ReclickToDrop = manager->ReclickToDrop;

        if (!this.IsDragging || manager->DragDrop1 == null)
        {
            this.ActiveContent = null;
            if (enabled && wasActive is { } content)
                this.PendingDrop = new DropInfo(content, wasDecoded.HotbarId, wasDecoded.SlotId);
            this.decodedKey = default;
            return;
        }

        var dragInterface = manager->DragDrop1;
        var key = (dragInterface->DragDropType, manager->PayloadContainer.Int1, manager->PayloadContainer.Int2, dragInterface->DragDropReferenceIndex);

        if (!enabled)
        {
            this.ActiveContent = null;
            return;
        }

        // Decode once per distinct drag; hotbar contents are captured now, before the game can
        // remove the slot from its hotbar on drop.
        if (key != this.decodedKey)
        {
            this.decodedKey = key;
            var (source, hotbarDragging, how) = FindSource(stage, dragInterface);

            this.LastSeenAny = true;
            this.LastType = key.Item1;
            this.LastInt1 = key.Item2;
            this.LastInt2 = key.Item3;
            this.LastReferenceIndex = key.Item4;
            this.LastSource = source != null ? $"{source} ({how})" : string.Empty;

            this.decoded = this.Decode(source, hotbarDragging, key.Item1, key.Item2, key.Item3, key.Item4);
            this.LastDecoded = this.decoded.Content;
            this.LastDecodeNote = this.decoded.Note;
        }

        this.ActiveContent = this.decoded.Content;
    }

    /// <summary>Framework thread. Ends the game's drag (the icon flies back).</summary>
    public void CancelGameDrag()
    {
        var stage = AtkStage.Instance();
        if (stage == null)
            return;

        var manager = &stage->DragDropManager;
        if (manager->IsDragging)
            manager->CancelDragDrop(true, false);

        this.ActiveContent = null;
        this.decodedKey = default;
    }

    /// <summary>
    /// The hotbar-style drag types (FFXIVClientStructs' "ActionBar_*" group, 46..81) are the general
    /// drag type + 41. Most of the ActionBar_* labels in FFXIVClientStructs do not follow this:
    /// confirmed in game, an Emote-window drag of "Play Dead" (Emote row 143) arrives as 49
    /// (labelled ActionBar_Item) = Emote (8) + 41, and PR #1962 notes Action uses 48 = Action (7) + 41.
    /// Int1 for these drags is a list index, not a kind.
    /// </summary>
    private const int HotbarStyleTypeOffset = 41;

    /// <summary>Maps a hotbar-style drag type back to the general drag type it stands for.</summary>
    private static DragDropType NormalizeDragType(DragDropType type)
        => (int)type is >= (int)DragDropType.ActionBar_Macro and <= 81
            ? (DragDropType)((int)type - HotbarStyleTypeOffset)
            : type;

    private DecodeResult Decode(string? source, bool hotbarDragging, DragDropType rawType, int int1, int int2, short refIndex)
    {
        var src = source ?? string.Empty;
        var type = NormalizeDragType(rawType);

        // A hotbar is only the source when it was identified for certain (node tree, or its own
        // DragDropInProgress flag). Otherwise decode by drag type.
        var isHotbarSource = StandardHotbarId(src) != null || IsCrossHotbarAddon(src);
        if (isHotbarSource && !hotbarDragging)
            src = string.Empty;

        // 1) Game hotbars. Confirmed in game (Play Dead on _ActionBar04): RefIndex is the slot
        //    index (3), Int1 is not (4 = the neighbouring slot, which held Sprint), and the drag's
        //    own type (-41) and Int2 already describe the content (Emote 143).
        if (StandardHotbarId(src) is { } hotbarId)
            return this.ResolveHotbarDrag(src, [hotbarId], type, int2, refIndex);

        if (IsCrossHotbarAddon(src))
            return this.ResolveHotbarDrag(src, [10, 11, 12, 13, 14, 15, 16, 17], type, int2, refIndex);

        // 2) Macro window. The payload does not carry the set; the window's open tab
        //    (AgentMacro.SelectedMacroSet) does. Int2 is the macro index.
        if (src == "Macro")
            return DecodeMacroWindowDrag(int1, int2, refIndex, "Macro");

        // 3) Inventory windows: the only place items are accepted from.
        if (IsInventoryAddon(src))
        {
            if (TryReadInventoryItem(int1, int2) is { } itemId)
            {
                var content = new SlotContent(HotbarSlotType.Item, itemId);
                if (this.store.ProbeIcon(content) > 0)
                    return new DecodeResult(content, -1, -1, $"inventory {int1} slot {int2}");
            }

            return new DecodeResult(null, -1, -1, $"inventory: no item at container {int1} slot {int2}");
        }

        // 4) Known source windows: type from the window, id = Int2.
        if (SourceWindowTypes(src, type) is { } candidates)
        {
            foreach (var slotType in candidates)
            {
                var content = new SlotContent(slotType, (uint)Math.Max(0, int2));
                if (int2 >= 0 && this.store.ProbeIcon(content) > 0)
                    return new DecodeResult(content, -1, -1, $"{src}: {slotType} {int2}");
            }

            return new DecodeResult(null, -1, -1, $"{src}: id {int2} has no icon as {string.Join("/", candidates)}");
        }

        // 5) Unknown window: only plain drag types whose label is trusted, never items, never hotbar-style types.
        if (src.Length == 0 && type == DragDropType.Macro && IsMacroWindowOpen())
            return DecodeMacroWindowDrag(int1, int2, refIndex, "macro (from drag type)");

        if (MapPlainDragType(type) is { } mapped)
        {
            var content = new SlotContent(mapped, (uint)Math.Max(0, int2));
            if (int2 >= 0 && this.store.ProbeIcon(content) > 0)
                return new DecodeResult(content, -1, -1, $"{(src.Length > 0 ? src : "unknown window")}: {mapped} {int2} (from drag type)");
        }

        return new DecodeResult(null, -1, -1, $"not accepted from {(src.Length > 0 ? src : "unknown window")}");
    }

    /// <summary>
    /// Hotbar drag: read the slot at (hotbar, RefIndex) and only accept it when it agrees with what the
    /// drag itself says (normalized type -> slot type, Int2 -> id). A mismatched slot is never placed:
    /// if the drag's own type/id is a plain action/emote/etc. with a valid icon, that is used instead
    /// (without restoring anything to the game hotbar); otherwise the drag is rejected.
    /// </summary>
    private DecodeResult ResolveHotbarDrag(string source, int[] hotbarIds, DragDropType type, int int2, short refIndex)
    {
        var expectedType = ExpectedSlotTypeForHotbarDrag(type);
        var slotId = (int)refIndex;

        foreach (var hotbarId in hotbarIds)
        {
            if (TryReadHotbarSlot(hotbarId, slotId) is not { } slot)
                continue;

            if (SlotAgreesWithDrag(slot, expectedType, int2))
                return new DecodeResult(slot, hotbarId, slotId, $"{source}: hotbar {hotbarId} slot {slotId} = {slot.Type}:{slot.Id}");
        }

        // The slot did not confirm the drag. Trust the drag's own type + id if it is a plain kind.
        if (MapPlainDragType(type) is { } plain && int2 > 0)
        {
            var content = new SlotContent(plain, (uint)int2);
            if (this.store.ProbeIcon(content) > 0)
                return new DecodeResult(content, -1, -1, $"{source}: slot {slotId} did not match, used drag {plain}:{int2}");
        }

        return new DecodeResult(null, -1, -1, $"{source}: slot {slotId} does not match drag {type}:{int2}, rejected");
    }

    /// <summary>
    /// Macro window drag. Int2 is the macro's hotbar id (Individual = index, Shared = 256 + index) and
    /// RefIndex is the plain index, e.g. Shared #23 arrives as int2=279 ref=23 (seen in game). Int1 is
    /// something else (not the macro) and is never used. Fallback when Int2 doesn't fit: RefIndex in the
    /// set the Macro window has open. Only a macro that exists (non-empty) is accepted.
    /// </summary>
    private static DecodeResult DecodeMacroWindowDrag(int int1, int int2, short refIndex, string how)
    {
        var macroModule = RaptureMacroModule.Instance();
        if (macroModule == null)
            return new DecodeResult(null, -1, -1, $"{how}: macro module not ready");

        MacroRef? candidate = int2 switch
        {
            >= 0 and < MacroCache.MacrosPerSet => new MacroRef(MacroSet.Individual, int2),
            >= 256 and < 256 + MacroCache.MacrosPerSet => new MacroRef(MacroSet.Shared, int2 - 256),
            _ => null,
        };
        var note = "from int2";

        if (candidate is null && refIndex is >= 0 and < MacroCache.MacrosPerSet)
        {
            var agent = AgentMacro.Instance();
            if (agent != null && agent->SelectedMacroSet <= 1)
            {
                candidate = new MacroRef((MacroSet)agent->SelectedMacroSet, refIndex);
                note = "from ref + open tab";
            }
        }

        if (candidate is not { } macroRef)
            return new DecodeResult(null, -1, -1, $"{how}: unrecognised payload int1={int1} int2={int2} ref={refIndex}");

        var macro = macroModule->GetMacro((uint)macroRef.Set, (uint)macroRef.Index);
        if (macro == null || !macro->IsNotEmpty())
            return new DecodeResult(null, -1, -1, $"{how}: {macroRef} is empty ({note})");

        return new DecodeResult(SlotContent.FromMacro(macroRef), -1, -1, $"{how}: {macroRef} ({note})");
    }

    private static bool IsMacroWindowOpen()
    {
        var agent = AgentMacro.Instance();
        return agent != null && agent->IsAddonShown();
    }

    /// <summary>The hotbar slot type a (normalized) hotbar drag type stands for, if known.</summary>
    private static HotbarSlotType? ExpectedSlotTypeForHotbarDrag(DragDropType type) => type switch
    {
        DragDropType.Macro => HotbarSlotType.Macro,
        DragDropType.Item => HotbarSlotType.Item,
        DragDropType.Crystal => HotbarSlotType.Crystal,
        _ => MapPlainDragType(type),
    };

    private static bool SlotAgreesWithDrag(SlotContent slot, HotbarSlotType? expectedType, int int2)
    {
        if (expectedType is not { } want)
        {
            // Unknown kind: require at least the id to match.
            return int2 > 0 && slot.Id == (uint)int2;
        }

        if (!TypesCompatible(want, slot.Type))
            return false;

        // Macros and items use their own id encodings on hotbars (Shared macro +256, HQ item +1,000,000),
        // so only check the id for kinds where Int2 is the plain row id.
        return want switch
        {
            HotbarSlotType.Macro => true,
            HotbarSlotType.Item or HotbarSlotType.Crystal => int2 <= 0 || slot.Id % 1_000_000 == (uint)int2,
            _ => slot.Id == (uint)int2,
        };
    }

    private static bool TypesCompatible(HotbarSlotType expected, HotbarSlotType actual)
        => expected == actual
           || (expected == HotbarSlotType.Item && actual is HotbarSlotType.InventoryItem or HotbarSlotType.KeyItem)
           || (expected == HotbarSlotType.Action && actual is HotbarSlotType.PvPCombo or HotbarSlotType.PhantomAction);

    /// <summary>Slot types a known source window can produce, most likely first. Null if the window is not known.</summary>
    private static HotbarSlotType[]? SourceWindowTypes(string source, DragDropType type)
    {
        if (source.StartsWith("ActionMenu", StringComparison.Ordinal))
        {
            // Actions & Traits: job/role actions, general actions, pet actions...
            return type switch
            {
                DragDropType.GeneralAction => [HotbarSlotType.GeneralAction, HotbarSlotType.Action],
                DragDropType.PetAction => [HotbarSlotType.PetAction, HotbarSlotType.Action],
                DragDropType.BuddyAction => [HotbarSlotType.BuddyAction, HotbarSlotType.Action],
                DragDropType.CraftingAction => [HotbarSlotType.CraftAction, HotbarSlotType.Action],
                DragDropType.MainCommand => [HotbarSlotType.MainCommand],
                DragDropType.ExtraCommand => [HotbarSlotType.ExtraCommand],
                _ => [HotbarSlotType.Action],
            };
        }

        return source switch
        {
            "Emote" => [HotbarSlotType.Emote],
            "MountNoteBook" => [HotbarSlotType.Mount],
            "MinionNoteBook" => [HotbarSlotType.Companion],
            "GearSetList" => [HotbarSlotType.GearSet],
            "OrnamentNoteBook" => [HotbarSlotType.Ornament],
            "AOZNotebook" => [HotbarSlotType.Action],
            "McGuffin" => [HotbarSlotType.McGuffin],
            "PerformanceMode" or "PerformanceModeWide" => [HotbarSlotType.PerformanceInstrument],
            "_MainCommand" => [HotbarSlotType.MainCommand],
            _ => null,
        };
    }

    /// <summary>Drag types from the plain (non hotbar-style) block, whose labels match what is dragged. Items excluded on purpose.</summary>
    private static HotbarSlotType? MapPlainDragType(DragDropType type) => type switch
    {
        DragDropType.Action => HotbarSlotType.Action,
        DragDropType.Emote => HotbarSlotType.Emote,
        DragDropType.GeneralAction => HotbarSlotType.GeneralAction,
        DragDropType.MainCommand => HotbarSlotType.MainCommand,
        DragDropType.GearSet => HotbarSlotType.GearSet,
        DragDropType.Companion => HotbarSlotType.Companion,
        DragDropType.Mount => HotbarSlotType.Mount,
        DragDropType.PetAction => HotbarSlotType.PetAction,
        DragDropType.BuddyAction => HotbarSlotType.BuddyAction,
        DragDropType.CraftingAction => HotbarSlotType.CraftAction,
        DragDropType.FieldMarker => HotbarSlotType.FieldMarker,
        DragDropType.Marker => HotbarSlotType.Marker,
        DragDropType.ExtraCommand => HotbarSlotType.ExtraCommand,
        DragDropType.Ornament => HotbarSlotType.Ornament,
        DragDropType.McGuffin => HotbarSlotType.McGuffin,
        DragDropType.Glasses => HotbarSlotType.Glasses,
        _ => null,
    };

    /// <summary>"_ActionBar" = hotbar 0, "_ActionBar01".."_ActionBar09" = hotbars 1..9.</summary>
    private static int? StandardHotbarId(string source)
    {
        if (source == "_ActionBar")
            return 0;
        if (source.Length == "_ActionBar01".Length && source.StartsWith("_ActionBar", StringComparison.Ordinal)
            && int.TryParse(source.AsSpan("_ActionBar".Length), out var n) && n is >= 1 and <= 9)
            return n;
        return null;
    }

    private static bool IsCrossHotbarAddon(string source)
        => source.StartsWith("_ActionCross", StringComparison.Ordinal)
           || source.StartsWith("_ActionDoubleCross", StringComparison.Ordinal);

    private static bool IsInventoryAddon(string source)
        => source.StartsWith("Inventory", StringComparison.Ordinal)
           || source.StartsWith("ArmouryBoard", StringComparison.Ordinal)
           || source.StartsWith("RetainerGrid", StringComparison.Ordinal)
           || source.StartsWith("RetainerCrystalGrid", StringComparison.Ordinal);

    /// <summary>
    /// Finds the game window the drag started in, without guessing:
    ///  1. walk the drag component's node up its ParentNode chain and match an addon's root node;
    ///  2. otherwise search every loaded addon's node lists (including nested components) for the node;
    ///  3. otherwise, a game hotbar whose own DragDropInProgress flag is set.
    /// Returns null when the source is not known; the caller then falls back to the drag type.
    /// <c>hotbarDragging</c> is true only when the found addon is a game hotbar that reports a drag.
    /// </summary>
    private static (string? Name, bool HotbarDragging, string How) FindSource(AtkStage* stage, AtkDragDropInterface* dragInterface)
    {
        var unitManager = stage->RaptureAtkUnitManager;
        if (unitManager == null)
            return (null, false, "no unit manager");

        var loaded = &unitManager->AtkUnitManager.AllLoadedUnitsList;

        var target = dragInterface->ComponentNode != null
            ? (AtkResNode*)dragInterface->ComponentNode
            : dragInterface->ActiveNode;

        if (target != null)
        {
            // 1) Parent chain up to an addon root.
            var node = target;
            for (var guard = 0; guard < 256 && node->ParentNode != null; guard++)
                node = node->ParentNode;

            for (var i = 0; i < loaded->Count; i++)
            {
                var unit = loaded->Entries[i].Value;
                if (unit != null && unit->RootNode == node)
                    return (unit->NameString, IsHotbarAddon(unit), "root");
            }

            // 2) Node lists, including nested components.
            for (var i = 0; i < loaded->Count; i++)
            {
                var unit = loaded->Entries[i].Value;
                if (unit != null && unit->IsVisible && ContainsNode(&unit->UldManager, target, 0))
                    return (unit->NameString, IsHotbarAddon(unit), "nodes");
            }
        }

        // 3) A game hotbar that says it is the one dragging.
        for (var i = 0; i < loaded->Count; i++)
        {
            var unit = loaded->Entries[i].Value;
            if (unit != null && IsHotbarDragging(unit))
                return (unit->NameString, true, "hotbar flag");
        }

        return (null, false, "not found");
    }

    private static bool IsHotbarAddon(AtkUnitBase* unit)
    {
        var name = unit->NameString;
        return StandardHotbarId(name) != null || IsCrossHotbarAddon(name);
    }

    private static bool IsHotbarDragging(AtkUnitBase* unit)
    {
        if (!IsHotbarAddon(unit))
            return false;

        // Every game hotbar addon derives from AddonActionBarBase.
        return ((AddonActionBarBase*)unit)->DragDropInProgress;
    }

    private static bool ContainsNode(AtkUldManager* uld, AtkResNode* target, int depth)
    {
        if (uld->NodeList == null)
            return false;

        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null)
                continue;
            if (node == target)
                return true;

            // Component nodes have type ids >= 1000; search inside the component too.
            if (depth < 6 && (ushort)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null && ContainsNode(&component->UldManager, target, depth + 1))
                    return true;
            }
        }

        return false;
    }

    private static SlotContent? TryReadHotbarSlot(int hotbarId, int slotId)
    {
        if (hotbarId < 0 || slotId is < 0 or >= SlotsPerHotbar)
            return null;

        var module = RaptureHotbarModule.Instance();
        if (module == null)
            return null;

        var slot = module->GetSlotById((uint)hotbarId, (uint)slotId);
        if (slot == null || slot->CommandType == HotbarSlotType.Empty)
            return null;

        return new SlotContent(slot->CommandType, slot->CommandId);
    }

    private static uint? TryReadInventoryItem(int container, int slotIndex)
    {
        if (container < 0 || slotIndex < 0)
            return null;

        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return null;

        var item = inventory->GetInventorySlot((InventoryType)container, slotIndex);
        if (item == null || item->ItemId == 0)
            return null;

        return item->ItemId + (item->IsHighQuality() ? 1_000_000u : 0u);
    }
}
