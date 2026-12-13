using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;

namespace MacroBar;

/// <summary>
/// Plugin-side drag and drop: slot -> slot (swap), picker -> slot (assign),
/// slot -> empty space (clear). Also places drops of game-UI drags.
///
/// Slots register their screen rectangles every frame. Drops are resolved after all
/// windows have drawn, using a raw mouse-in-rectangle test, so it works across windows
/// and while the game owns the mouse.
/// </summary>
public sealed class DragController
{
    public readonly record struct SlotHit(BarConfig Bar, int Index, Vector2 Min, Vector2 Max, bool WindowHovered);

    private readonly Plugin plugin;
    private readonly List<(Vector2 Min, Vector2 Max)> windows = new();
    private List<SlotHit> current = new();
    private List<SlotHit> previous = new();

    public DragController(Plugin plugin)
    {
        this.plugin = plugin;
    }

    /// <summary>What a plugin-side drag is carrying.</summary>
    public SlotContent? Payload { get; private set; }

    /// <summary>Icon shown under the cursor while dragging.</summary>
    public uint PayloadIconId { get; private set; }

    /// <summary>Bar the drag started from; null when dragged from the macro picker.</summary>
    public BarConfig? SourceBar { get; private set; }

    public int SourceIndex { get; private set; } = -1;

    public bool Active => this.Payload != null;

    /// <summary>True from a game-drop click until the mouse button is released, so that click does not also use the slot.</summary>
    public bool ClickSuppressed { get; private set; }

    public void BeginFrame()
    {
        (this.previous, this.current) = (this.current, this.previous);
        this.current.Clear();
        this.windows.Clear();
    }

    public void RegisterSlot(BarConfig bar, int index, Vector2 min, Vector2 max, bool windowHovered)
        => this.current.Add(new SlotHit(bar, index, min, max, windowHovered));

    /// <summary>Registers a plugin window's screen rectangle; dropping a slot there does not clear it.</summary>
    public void RegisterWindow(Vector2 min, Vector2 max)
        => this.windows.Add((min, max));

    /// <summary>Slot under the mouse, using the previous frame's layout (all windows drawn).</summary>
    public SlotHit? SlotUnderMouseLastFrame() => FindUnderMouse(this.previous);

    public void StartFromSlot(BarConfig bar, int index, SlotContent content, uint iconId)
    {
        this.Payload = content;
        this.PayloadIconId = iconId;
        this.SourceBar = bar;
        this.SourceIndex = index;
    }

    public void StartFromPicker(SlotContent content, uint iconId)
    {
        this.Payload = content;
        this.PayloadIconId = iconId;
        this.SourceBar = null;
        this.SourceIndex = -1;
    }

    public void SuppressClickUntilRelease() => this.ClickSuppressed = true;

    /// <summary>Places a game-UI drop onto whatever slot was under the mouse. Returns true if it landed on a slot.</summary>
    public bool HandleGameDrop(SlotContent content)
    {
        if (this.SlotUnderMouseLastFrame() is not { } hit)
            return false;

        this.Assign(hit.Bar, hit.Index, content);
        return true;
    }

    public void Assign(BarConfig bar, int index, SlotContent? content)
    {
        if (index < 0 || index >= bar.Slots.Count)
            return;

        if (bar.GetContent(index) == content)
            return;

        bar.Slots[index] = content is { IsEmpty: false } c ? new SlotConfig(c) : null;
        this.plugin.RequestSave();
    }

    /// <summary>Call after every window has drawn this frame.</summary>
    public void EndFrame()
    {
        var mouseDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        if (!mouseDown)
            this.ClickSuppressed = false;

        if (this.Payload is not { } payload)
            return;

        if (mouseDown)
        {
            this.DrawDragPreview();
            return;
        }

        // Mouse released: resolve the drop.
        if (FindUnderMouse(this.current) is { } hit)
        {
            if (this.SourceBar != null)
            {
                if (!(ReferenceEquals(hit.Bar, this.SourceBar) && hit.Index == this.SourceIndex))
                {
                    // Swap source and target, Bartender style.
                    var targetContent = hit.Bar.GetContent(hit.Index);
                    this.Assign(hit.Bar, hit.Index, payload);
                    this.Assign(this.SourceBar, this.SourceIndex, targetContent);
                }
            }
            else
            {
                this.Assign(hit.Bar, hit.Index, payload);
            }
        }
        else if (this.SourceBar != null && !this.IsMouseOverPluginWindow())
        {
            // Dragged off a bar into empty space: clear the slot.
            this.Assign(this.SourceBar, this.SourceIndex, null);
        }

        this.Payload = null;
        this.SourceBar = null;
        this.SourceIndex = -1;
    }

    private bool IsMouseOverPluginWindow()
        => this.windows.Any(w => ImGui.IsMouseHoveringRect(w.Min, w.Max, false));

    private void DrawDragPreview()
    {
        var size = new Vector2(36f);
        var min = ImGui.GetMousePos() - (size / 2f);
        var max = min + size;
        var drawList = ImGui.GetForegroundDrawList();

        if (this.PayloadIconId != 0)
        {
            var wrap = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(this.PayloadIconId)).GetWrapOrEmpty();
            drawList.AddImage(wrap.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f)));
        }
        else
        {
            drawList.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.2f, 0.2f, 0.2f, 0.85f)), 4f);
        }

        drawList.AddRect(min, max, ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 1f)), 4f, ImDrawFlags.None, 2f);
    }

    private static SlotHit? FindUnderMouse(List<SlotHit> hits)
    {
        SlotHit? fallback = null;
        foreach (var hit in hits.Where(h => ImGui.IsMouseHoveringRect(h.Min, h.Max, false)))
        {
            if (hit.WindowHovered)
                return hit;
            fallback ??= hit;
        }

        return fallback;
    }
}
