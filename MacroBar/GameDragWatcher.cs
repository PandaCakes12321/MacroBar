using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HotbarSlotType = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureHotbarModule.HotbarSlotType;

namespace MacroBar;

/// <summary>
/// Watches the game's own drag-and-drop state (AtkStage -> AtkDragDropManager) so anything dragged
/// in the game UI - an action from Actions &amp; Traits, a macro from the Macro window, a slot from a
/// game hotbar, an item, emote, mount... - can be dropped onto an ImGui bar slot.
///
/// How it works:
///  * Every framework tick we read <c>AtkDragDropManager.IsDragging</c>, the active
///    <c>AtkDragDropInterface.DragDropType</c> and the payload (<c>PayloadContainer.Int1/Int2</c>).
///  * The payload is decoded into a game hotbar slot (<see cref="SlotContent"/>). Dragging from a game
///    hotbar is resolved by reading that hotbar slot. Everything else is mapped from the drag type to the
///    hotbar slot type, and the decoded id is validated by asking the game for its icon.
///  * Hold-and-drag: the game owns the mouse, so ImGui won't report hover. Bars test the raw mouse
///    position against slot rectangles, and when the game drag ends (IsDragging true -> false) over a
///    slot, that slot gets the content. The game itself sees a drop on "nothing".
///  * Click-to-drop mode (game option): the click over a bar goes to ImGui, so the slot assigns the
///    content and cancels the game drag.
/// </summary>
public sealed unsafe class GameDragWatcher
{
    private const int HotbarCount = 18; // 10 standard + 8 cross hotbars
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
    public string LastDecodeNote { get; private set; } = string.Empty;
    public SlotContent? LastDecoded { get; private set; }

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

        this.LastSeenAny = true;
        this.LastType = key.Item1;
        this.LastInt1 = key.Item2;
        this.LastInt2 = key.Item3;
        this.LastReferenceIndex = key.Item4;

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
            this.decoded = this.Decode(key.Item1, key.Item2, key.Item3, key.Item4);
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

    private DecodeResult Decode(DragDropType type, int int1, int int2, short refIndex)
    {
        // 1) Dragged out of a game hotbar: read the hotbar slot itself.
        if (IsHotbarDragType(type))
        {
            var expected = MapHotbarDragType(type);
            foreach (var (hotbarId, slotId) in new[] { (int1, int2), (int1, (int)refIndex), (int2, int1) })
            {
                if (this.TryReadHotbarSlot(hotbarId, slotId, expected) is { } content)
                    return new DecodeResult(content, hotbarId, slotId, $"hotbar {hotbarId} slot {slotId}");
            }

            // Some hotbar drags may carry the command directly.
            if (expected is { } direct && this.TryIds(direct, int2, int1) is { } directContent)
                return new DecodeResult(directContent, -1, -1, "hotbar drag, direct id");

            return new DecodeResult(null, -1, -1, "hotbar drag: could not resolve the source slot");
        }

        // 2) Macro window: Int1 = set (0 Individual / 1 Shared), Int2 = index.
        if (type is DragDropType.Macro or DragDropType.Macro_Text)
        {
            if (int1 is 0 or 1 && int2 is >= 0 and < MacroCache.MacrosPerSet)
                return new DecodeResult(SlotContent.FromMacro(new MacroRef((MacroSet)int1, int2)), -1, -1, "macro set/index");
            if (int2 is >= 0 and < 256 + MacroCache.MacrosPerSet)
                return new DecodeResult(new SlotContent(HotbarSlotType.Macro, (uint)int2), -1, -1, "macro hotbar id");
            return new DecodeResult(null, -1, -1, "macro: unrecognised payload");
        }

        // 3) Items / crystals from an inventory: Int1 = container, Int2 = slot.
        if (type is DragDropType.Item or DragDropType.Inventory_Item or DragDropType.Crystal or DragDropType.Inventory_Crystal)
        {
            var slotType = type is DragDropType.Crystal or DragDropType.Inventory_Crystal ? HotbarSlotType.Crystal : HotbarSlotType.Item;
            if (TryReadInventoryItem(int1, int2) is { } itemId)
            {
                var content = new SlotContent(slotType, itemId);
                if (this.store.ProbeIcon(content) > 0)
                    return new DecodeResult(content, -1, -1, $"inventory {int1} slot {int2}");
            }

            if (this.TryIds(slotType, int2, int1) is { } byId)
                return new DecodeResult(byId, -1, -1, "item id");
            return new DecodeResult(null, -1, -1, "item: unrecognised payload");
        }

        // 4) Everything else: drag type -> hotbar slot type, id from the payload, validated by icon.
        if (MapSourceDragType(type) is { } mapped)
        {
            if (this.TryIds(mapped, int2, int1, refIndex) is { } content)
                return new DecodeResult(content, -1, -1, $"{mapped} id");
            return new DecodeResult(null, -1, -1, $"{mapped}: no id in payload had an icon");
        }

        return new DecodeResult(null, -1, -1, "drag type not supported on bars");
    }

    private SlotContent? TryIds(HotbarSlotType type, params int[] candidates)
    {
        foreach (var id in candidates)
        {
            if (id < 0)
                continue;

            var content = new SlotContent(type, (uint)id);
            if (this.store.ProbeIcon(content) > 0)
                return content;
        }

        return null;
    }

    private SlotContent? TryReadHotbarSlot(int hotbarId, int slotId, HotbarSlotType? expected)
    {
        if (hotbarId is < 0 or >= HotbarCount || slotId is < 0 or >= SlotsPerHotbar)
            return null;

        var module = RaptureHotbarModule.Instance();
        if (module == null)
            return null;

        var slot = module->GetSlotById((uint)hotbarId, (uint)slotId);
        if (slot == null || slot->CommandType == HotbarSlotType.Empty)
            return null;

        if (expected is { } want && !TypesCompatible(want, slot->CommandType))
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

    private static bool TypesCompatible(HotbarSlotType expected, HotbarSlotType actual)
        => expected == actual
           || (expected == HotbarSlotType.Item && actual is HotbarSlotType.InventoryItem or HotbarSlotType.Crystal or HotbarSlotType.KeyItem)
           || (expected == HotbarSlotType.Action && actual is HotbarSlotType.PvPCombo or HotbarSlotType.PhantomAction);

    private static bool IsHotbarDragType(DragDropType type)
        => (int)type is >= (int)DragDropType.ActionBar_Macro and <= (int)DragDropType.Unknown80;

    private static HotbarSlotType? MapHotbarDragType(DragDropType type) => type switch
    {
        DragDropType.ActionBar_Macro => HotbarSlotType.Macro,
        DragDropType.ActionBar_Action => HotbarSlotType.Action,
        DragDropType.ActionBar_Emote => HotbarSlotType.Emote,
        DragDropType.ActionBar_Item => HotbarSlotType.Item,
        DragDropType.ActionBar_EventItem => HotbarSlotType.EventItem,
        DragDropType.ActionBar_Marker => HotbarSlotType.Marker,
        DragDropType.ActionBar_CraftingAction => HotbarSlotType.CraftAction,
        DragDropType.ActionBar_GeneralAction => HotbarSlotType.GeneralAction,
        DragDropType.ActionBar_BuddyAction => HotbarSlotType.BuddyAction,
        DragDropType.ActionBar_MainCommand => HotbarSlotType.MainCommand,
        DragDropType.ActionBar_Companion => HotbarSlotType.Companion,
        DragDropType.ActionBar_GearSet => HotbarSlotType.GearSet,
        DragDropType.ActionBar_PetAction => HotbarSlotType.PetAction,
        DragDropType.ActionBar_Mount => HotbarSlotType.Mount,
        DragDropType.ActionBar_FieldMarker => HotbarSlotType.FieldMarker,
        DragDropType.ActionBar_Recipe => HotbarSlotType.Recipe,
        DragDropType.ActionBar_ExtraCommand => HotbarSlotType.ExtraCommand,
        DragDropType.ActionBar_QuickChat => HotbarSlotType.PvPQuickChat,
        DragDropType.ActionBar_BgcArmyAction => HotbarSlotType.BgcArmyAction,
        DragDropType.ActionBar_Perform => HotbarSlotType.PerformanceInstrument,
        DragDropType.ActionBar_McGuffin => HotbarSlotType.McGuffin,
        DragDropType.ActionBar_Ornament => HotbarSlotType.Ornament,
        DragDropType.ActionBar_Glasses => HotbarSlotType.Glasses,
        DragDropType.ActionBar_QuickPanel => HotbarSlotType.QuickPanel,
        _ => null, // unknown hotbar drag: accept whatever the hotbar slot holds
    };

    private static HotbarSlotType? MapSourceDragType(DragDropType type) => type switch
    {
        DragDropType.Action => HotbarSlotType.Action,
        DragDropType.AOZNotebook_Action => HotbarSlotType.Action,
        DragDropType.Emote => HotbarSlotType.Emote,
        DragDropType.EventItem => HotbarSlotType.EventItem,
        DragDropType.Marker => HotbarSlotType.Marker,
        DragDropType.CraftingAction => HotbarSlotType.CraftAction,
        DragDropType.GeneralAction => HotbarSlotType.GeneralAction,
        DragDropType.BuddyAction => HotbarSlotType.BuddyAction,
        DragDropType.MainCommand => HotbarSlotType.MainCommand,
        DragDropType.GearSet => HotbarSlotType.GearSet,
        DragDropType.Companion => HotbarSlotType.Companion,
        DragDropType.PetAction => HotbarSlotType.PetAction,
        DragDropType.Mount => HotbarSlotType.Mount,
        DragDropType.FieldMarker => HotbarSlotType.FieldMarker,
        DragDropType.Recipe => HotbarSlotType.Recipe,
        DragDropType.ExtraCommand => HotbarSlotType.ExtraCommand,
        DragDropType.QuickChat => HotbarSlotType.PvPQuickChat,
        DragDropType.BgcArmyAction => HotbarSlotType.BgcArmyAction,
        DragDropType.Perform => HotbarSlotType.PerformanceInstrument,
        DragDropType.McGuffin => HotbarSlotType.McGuffin,
        DragDropType.Ornament => HotbarSlotType.Ornament,
        DragDropType.Glasses => HotbarSlotType.Glasses,
        DragDropType.QuickPanel => HotbarSlotType.QuickPanel,
        _ => null,
    };
}
