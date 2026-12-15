using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;

namespace MacroBar.Windows;

/// <summary>One free-floating bar: a grid of slots holding actions, macros, items, emotes, ...</summary>
public sealed class BarWindow : Window
{
    private const ImGuiWindowFlags BaseFlags =
        ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse
        | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.AlwaysAutoResize
        | ImGuiWindowFlags.NoFocusOnAppearing
        | ImGuiWindowFlags.NoNav
        | ImGuiWindowFlags.NoDocking
        | ImGuiWindowFlags.NoSavedSettings;

    private static readonly Vector4 HighlightColor = new(1f, 0.85f, 0.2f, 1f);

    /// <summary>How long the click flash takes to fade out, in seconds.</summary>
    private const double FlashDuration = 0.25;

    /// <summary>Peak opacity of the white click flash.</summary>
    private const float FlashMaxAlpha = 0.45f;

    private readonly Plugin plugin;

    /// <summary>Slot index -> ImGui time the slot was last used. Drives the fade-out flash.</summary>
    private readonly Dictionary<int, double> flashStart = new();
    private bool positionApplied;
    private int pushedStyleVars;

    public BarWindow(Plugin plugin, BarConfig bar)
        : base($"MacroBar##MacroBar_{bar.Id}", BaseFlags)
    {
        this.plugin = plugin;
        this.Bar = bar;

        this.RespectCloseHotkey = false;
        this.DisableWindowSounds = true;
        this.AllowPinning = false;
        this.AllowClickthrough = false;
        this.ShowCloseButton = false;
    }

    public BarConfig Bar { get; }

    /// <summary>Re-applies the saved position on the next frame.</summary>
    public void RequestReposition() => this.positionApplied = false;

    public override void PreDraw()
    {
        this.Flags = BaseFlags | (this.Bar.LockPosition ? ImGuiWindowFlags.NoMove : ImGuiWindowFlags.None);
        this.BgAlpha = Math.Clamp(this.Bar.BackgroundOpacity, 0f, 1f);

        if (!this.positionApplied && this.Bar.HasPosition)
        {
            this.Position = new Vector2(this.Bar.PosX, this.Bar.PosY);
            this.PositionCondition = ImGuiCond.Always;
        }
        else
        {
            this.Position = null;
        }

        var padding = Math.Max(0f, this.Bar.Padding);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(padding));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(padding));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(8f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, this.Bar.LockPosition ? 0f : 1f);
        this.pushedStyleVars = 4;
    }

    public override void PostDraw()
    {
        if (this.pushedStyleVars > 0)
            ImGui.PopStyleVar(this.pushedStyleVars);
        this.pushedStyleVars = 0;
    }

    public override void Draw()
    {
        this.positionApplied = true;
        this.Bar.ClampGrid();
        this.TrackPosition();
        this.HandleWheelResize();

        if (!this.Bar.LockPosition)
        {
            // Plain text is not an item that captures the mouse, so the window can be grabbed here.
            ImGui.TextDisabled($"{this.Bar.Name}  (drag to move, Ctrl+wheel to resize)");
        }

        for (var row = 0; row < this.Bar.Rows; row++)
        {
            for (var col = 0; col < this.Bar.Columns; col++)
            {
                if (col > 0)
                    ImGui.SameLine();
                this.DrawSlot((row * this.Bar.Columns) + col);
            }

            if (row == 0 && this.Bar.ShowLockButton)
            {
                ImGui.SameLine();
                this.DrawLockButton();
            }
        }

        var windowPos = ImGui.GetWindowPos();
        this.plugin.Drag.RegisterWindow(windowPos, windowPos + ImGui.GetWindowSize());

        // Lets the middle-click toggle tell "over a bar" apart from "over some other plugin window".
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            this.plugin.NoteBarHovered();
    }

    private void TrackPosition()
    {
        var pos = ImGui.GetWindowPos();
        if (!this.Bar.HasPosition || Math.Abs(pos.X - this.Bar.PosX) > 0.5f || Math.Abs(pos.Y - this.Bar.PosY) > 0.5f)
        {
            this.Bar.HasPosition = true;
            this.Bar.PosX = pos.X;
            this.Bar.PosY = pos.Y;
            this.plugin.RequestSave();
        }
    }

    private void HandleWheelResize()
    {
        if (this.Bar.LockPosition)
            return;

        var io = ImGui.GetIO();
        if (!io.KeyCtrl || io.MouseWheel == 0f)
            return;

        if (!ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            return;

        this.Bar.ButtonSize = Math.Clamp(this.Bar.ButtonSize + (io.MouseWheel * 2f), 16f, 128f);
        this.plugin.RequestSave();
    }

    /// <summary>
    /// Small padlock beside the first row: toggles "Lock buttons" so slots can't be dragged off or
    /// around by accident (Shift+drag still works). Closed gold lock = locked, open grey lock = unlocked.
    /// </summary>
    private void DrawLockButton()
    {
        var height = Math.Clamp(this.Bar.ButtonSize, 16f, 128f);
        var size = new Vector2(Math.Max(14f, height * 0.45f), height);
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;

        var clicked = ImGui.InvisibleButton("##lockbuttons", size);
        var hovered = ImGui.IsItemHovered();
        if (clicked && !this.plugin.Drag.Active)
        {
            this.Bar.LockButtons = !this.Bar.LockButtons;
            this.plugin.RequestSave();
        }

        var locked = this.Bar.LockButtons;
        var alpha = Math.Clamp(this.Bar.IconOpacity, 0.05f, 1f);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, (hovered ? 0.5f : 0.3f) * alpha)), 4f);

        var color = locked
            ? new Vector4(1f, 0.8f, 0.25f, alpha)
            : new Vector4(0.7f, 0.7f, 0.7f, (hovered ? 0.9f : 0.55f) * alpha);
        var icon = (locked ? FontAwesomeIcon.Lock : FontAwesomeIcon.LockOpen).ToIconString();

        using (Plugin.PluginInterface.UiBuilder.IconFontHandle.Push())
        {
            var iconSize = ImGui.CalcTextSize(icon);
            drawList.AddText(min + ((size - iconSize) / 2f), ImGui.GetColorU32(color), icon);
        }

        if (hovered)
        {
            ImGui.SetTooltip(locked
                ? "Buttons locked: slots can't be dragged off or moved.\nHold Shift to drag anyway. Click to unlock."
                : "Buttons unlocked. Click to lock so slots can't be dragged off by accident.");
        }
    }

    private void DrawSlot(int index)
    {
        var size = new Vector2(Math.Clamp(this.Bar.ButtonSize, 16f, 128f));
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;

        var pressed = ImGui.InvisibleButton($"##slot{index}", size);
        var hovered = ImGui.IsItemHovered();
        var windowHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        this.plugin.Drag.RegisterSlot(this.Bar, index, min, max, windowHovered);

        var content = this.Bar.GetContent(index);
        var state = content != null ? this.plugin.Slots.Get(this.Bar.Id, index) : null;
        if (state != null && state.Content != content)
            state = null; // runtime not caught up yet (changed this frame)

        this.DrawSlotVisual(min, max, content, state);
        this.DrawFlash(index, min, max);

        var drag = this.plugin.Drag;
        var gameContent = this.plugin.GameDrag.ActiveContent;
        var anyDrag = drag.Active || gameContent != null;

        // Drop highlight. Raw rect test: during a game drag ImGui does not report hover.
        if (anyDrag && ImGui.IsMouseHoveringRect(min, max, false))
            ImGui.GetWindowDrawList().AddRect(min, max, ImGui.GetColorU32(HighlightColor), 4f, ImDrawFlags.None, 2f);

        // Game "click to drop" mode: the click over the bar reaches ImGui, not the game.
        if (gameContent is { } dropped && ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            drag.Assign(this.Bar, index, dropped);
            this.plugin.QueueCancelGameDrag();
            drag.SuppressClickUntilRelease();
            return;
        }

        var canRearrange = !this.Bar.LockButtons || ImGui.GetIO().KeyShift;
        if (!drag.Active && content is { } source && canRearrange
            && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4f))
        {
            drag.StartFromSlot(this.Bar, index, source, state?.IconId ?? 0);
            return;
        }

        if (pressed && !drag.Active && !drag.ClickSuppressed && gameContent == null && content != null)
            this.UseSlot(index);

        if (hovered && !anyDrag)
            this.DrawTooltip(content, state);

        this.DrawContextMenu(index, content);
    }

    /// <summary>Runs the slot on the next framework tick and starts its click flash.</summary>
    private void UseSlot(int index)
    {
        this.plugin.QueueExecute(this.Bar, index);
        this.flashStart[index] = ImGui.GetTime();
    }

    /// <summary>White overlay that fades out over <see cref="FlashDuration"/> after a slot is used. Purely per-frame, no timers.</summary>
    private void DrawFlash(int index, Vector2 min, Vector2 max)
    {
        if (!this.flashStart.TryGetValue(index, out var start))
            return;

        var elapsed = ImGui.GetTime() - start;
        if (elapsed < 0 || elapsed >= FlashDuration)
        {
            this.flashStart.Remove(index);
            return;
        }

        var fade = 1f - (float)(elapsed / FlashDuration);
        var alpha = FlashMaxAlpha * fade * fade; // ease out
        ImGui.GetWindowDrawList().AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)), 4f);
    }

    private void DrawSlotVisual(Vector2 min, Vector2 max, SlotContent? content, SlotState? state)
    {
        var drawList = ImGui.GetWindowDrawList();
        var alpha = Math.Clamp(this.Bar.IconOpacity, 0.05f, 1f);
        var slotSize = max - min;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.35f * alpha)), 4f);

        if (content != null && state is { IconId: > 0 })
        {
            // Greyed out when unusable, red-tinted when out of range - like the game hotbar.
            var tint = !state.Usable
                ? new Vector4(0.45f, 0.45f, 0.45f, alpha)
                : !state.InRange
                    ? new Vector4(1f, 0.45f, 0.45f, alpha)
                    : new Vector4(1f, 1f, 1f, alpha);

            var wrap = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(state.IconId)).GetWrapOrEmpty();
            drawList.AddImage(wrap.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.GetColorU32(tint));

            this.DrawCooldown(drawList, min, max, state, alpha);

            if (state.UsesCharges && state.Charges > 0)
            {
                var charges = state.Charges.ToString();
                var chargeSize = ImGui.CalcTextSize(charges);
                var chargePos = new Vector2(max.X - chargeSize.X - 2f, max.Y - chargeSize.Y - 1f);
                DrawOutlinedText(drawList, chargePos, charges, new Vector4(1f, 1f, 1f, alpha));
            }
        }
        else if (content != null)
        {
            // Content set but nothing to show (not loaded yet, or e.g. a deleted macro).
            const string q = "?";
            var textSize = ImGui.CalcTextSize(q);
            drawList.AddText(min + ((slotSize - textSize) / 2f), ImGui.GetColorU32(new Vector4(1f, 0.4f, 0.4f, alpha)), q);
        }

        drawList.AddRect(min, max, ImGui.GetColorU32(new Vector4(0.6f, 0.6f, 0.6f, 0.6f * alpha)), 4f);

        if (this.Bar.ShowNames && state is { Name.Length: > 0 })
        {
            var name = FitText(state.Name, slotSize.X - 2f);
            var textSize = ImGui.CalcTextSize(name);
            var pos = new Vector2(min.X + ((slotSize.X - textSize.X) / 2f), min.Y + 1f);
            drawList.AddRectFilled(new Vector2(min.X + 1f, pos.Y), new Vector2(max.X - 1f, pos.Y + textSize.Y), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.55f)), 3f);
            drawList.AddText(pos, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)), name);
        }
    }

    private void DrawCooldown(ImDrawListPtr drawList, Vector2 min, Vector2 max, SlotState state, float alpha)
    {
        if (state.CooldownPercent <= 0 || state.CooldownPercent >= 100)
            return;

        // The game reports the elapsed sweep (0..100). Darken the part that is still cooling down,
        // draining from the top like a fill bar.
        var remaining = 1f - (state.CooldownPercent / 100f);
        var height = (max.Y - min.Y) * remaining;
        drawList.AddRectFilled(min, new Vector2(max.X, min.Y + height), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.6f * alpha)), 4f);

        if (this.Bar.ShowCooldownText && state.CooldownSecondsLeft > 0)
        {
            var text = state.CooldownSecondsLeft >= 60 ? $"{state.CooldownSecondsLeft / 60}m" : state.CooldownSecondsLeft.ToString();
            var textSize = ImGui.CalcTextSize(text);
            var pos = min + (((max - min) - textSize) / 2f);
            DrawOutlinedText(drawList, pos, text, new Vector4(1f, 1f, 1f, alpha));
        }
    }

    private static void DrawOutlinedText(ImDrawListPtr drawList, Vector2 pos, string text, Vector4 color)
    {
        var outline = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, color.W));
        drawList.AddText(pos + new Vector2(-1f, 0f), outline, text);
        drawList.AddText(pos + new Vector2(1f, 0f), outline, text);
        drawList.AddText(pos + new Vector2(0f, -1f), outline, text);
        drawList.AddText(pos + new Vector2(0f, 1f), outline, text);
        drawList.AddText(pos, ImGui.GetColorU32(color), text);
    }

    private static string FitText(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;

        for (var len = text.Length - 1; len > 0; len--)
        {
            var candidate = text[..len] + "..";
            if (ImGui.CalcTextSize(candidate).X <= width)
                return candidate;
        }

        return string.Empty;
    }

    private void DrawTooltip(SlotContent? content, SlotState? state)
    {
        ImGui.BeginTooltip();
        if (content is not { } c)
        {
            ImGui.TextDisabled("Empty slot");
            ImGui.TextDisabled("Drag an action, macro, item, emote... here from the game UI.");
        }
        else
        {
            var name = state?.Name;
            if (c.AsMacro() is { } macro)
            {
                var info = this.plugin.Macros.Get(macro);
                name = info.IsEmpty ? null : info.Name;
            }

            ImGui.Text(string.IsNullOrEmpty(name) ? "(unknown)" : name);
            ImGui.TextDisabled(c.ToString());

            if (c.AsMacro() is { } m)
            {
                ImGui.Separator();
                var lines = MacroCache.ReadLines(m, 8);
                if (lines.Count == 0)
                    ImGui.TextDisabled("(empty macro)");
                foreach (var line in lines)
                    ImGui.Text(line);
            }
            else if (state is { CooldownSecondsLeft: > 0 })
            {
                ImGui.TextDisabled($"Cooldown: {state.CooldownSecondsLeft}s");
            }
        }

        ImGui.EndTooltip();
    }

    private void DrawContextMenu(int index, SlotContent? content)
    {
        if (!ImGui.BeginPopupContextItem($"##ctx{index}"))
            return;

        if (content != null && ImGui.MenuItem("Use"))
            this.UseSlot(index);

        if (ImGui.BeginMenu("Assign Individual macro"))
        {
            this.DrawAssignMenu(index, MacroSet.Individual);
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu("Assign Shared macro"))
        {
            this.DrawAssignMenu(index, MacroSet.Shared);
            ImGui.EndMenu();
        }

        if (ImGui.MenuItem("Clear slot", false, content != null))
            this.plugin.Drag.Assign(this.Bar, index, null);

        ImGui.Separator();

        var lockPos = this.Bar.LockPosition;
        if (ImGui.MenuItem("Lock position", ref lockPos))
        {
            this.Bar.LockPosition = lockPos;
            this.plugin.RequestSave();
        }

        var lockButtons = this.Bar.LockButtons;
        if (ImGui.MenuItem("Lock buttons (Shift overrides)", ref lockButtons))
        {
            this.Bar.LockButtons = lockButtons;
            this.plugin.RequestSave();
        }

        if (ImGui.MenuItem("Settings..."))
            this.plugin.ConfigWindow.IsOpen = true;

        ImGui.EndPopup();
    }

    private void DrawAssignMenu(int index, MacroSet set)
    {
        var any = false;
        for (var i = 0; i < MacroCache.MacrosPerSet; i++)
        {
            var macro = new MacroRef(set, i);
            var info = this.plugin.Macros.Get(macro);
            if (info.IsEmpty)
                continue;

            any = true;
            if (ImGui.MenuItem($"{i:00}  {(info.Name.Length > 0 ? info.Name : "(no name)")}##assign{(int)set}_{i}"))
                this.plugin.Drag.Assign(this.Bar, index, SlotContent.FromMacro(macro));
        }

        if (!any)
            ImGui.TextDisabled("No macros in this set.");
    }
}
