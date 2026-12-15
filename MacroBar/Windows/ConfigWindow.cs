using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;

namespace MacroBar.Windows;

/// <summary>Settings window: bar layout, the macro picker, and the game-drag debug readout.</summary>
public sealed class ConfigWindow : Window
{
    private const float PickerIconSize = 36f;

    private readonly Plugin plugin;

    public ConfigWindow(Plugin plugin)
        : base("MacroBar Settings###MacroBarConfig")
    {
        this.plugin = plugin;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440f, 320f),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        this.Size = new Vector2(520f, 560f);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    private Configuration Config => this.plugin.Configuration;

    public override void Draw()
    {
        var windowPos = ImGui.GetWindowPos();
        this.plugin.Drag.RegisterWindow(windowPos, windowPos + ImGui.GetWindowSize());

        if (!ImGui.BeginTabBar("##macrobar_tabs"))
            return;

        if (ImGui.BeginTabItem("Bars"))
        {
            this.DrawBarsTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Macros"))
        {
            this.DrawMacrosTab();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Game drag"))
        {
            this.DrawGameDragTab();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void DrawBarsTab()
    {
        if (ImGui.Button("Add bar"))
            this.plugin.AddBar();

        ImGui.SameLine();
        if (ImGui.Button("Lock all"))
            this.SetAll(b => b.LockPosition = true);

        ImGui.SameLine();
        if (ImGui.Button("Unlock all"))
            this.SetAll(b => b.LockPosition = false);

        ImGui.Separator();

        BarConfig? toDelete = null;
        foreach (var bar in this.Config.Bars)
        {
            ImGui.PushID($"bar{bar.Id}");
            if (ImGui.CollapsingHeader($"{bar.Name}###header"))
            {
                ImGui.Indent();
                if (this.DrawBarSettings(bar))
                    toDelete = bar;
                ImGui.Unindent();
            }

            ImGui.PopID();
        }

        if (toDelete != null)
            this.plugin.RemoveBar(toDelete);
    }

    /// <summary>Draws one bar's settings. Returns true if the user asked to delete it.</summary>
    private bool DrawBarSettings(BarConfig bar)
    {
        var changed = false;

        var name = bar.Name;
        if (ImGui.InputText("Name", ref name, 64))
        {
            bar.Name = name;
            changed = true;
        }

        changed |= ImGui.Checkbox("Visible", ref bar.Visible);
        ImGui.SameLine();
        changed |= ImGui.Checkbox("Lock position", ref bar.LockPosition);
        ImGui.SameLine();
        changed |= ImGui.Checkbox("Lock buttons", ref bar.LockButtons);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Prevents dragging macros off or around this bar. Hold Shift to override.");

        changed |= ImGui.Checkbox("Show names", ref bar.ShowNames);
        ImGui.SameLine();
        changed |= ImGui.Checkbox("Show cooldown seconds", ref bar.ShowCooldownText);
        changed |= ImGui.Checkbox("Show padlock (lock buttons) beside the bar", ref bar.ShowLockButton);

        ImGui.SetNextItemWidth(200f);
        if (ImGui.SliderInt("Rows", ref bar.Rows, 1, BarConfig.MaxRows))
        {
            bar.ClampGrid();
            changed = true;
        }

        ImGui.SetNextItemWidth(200f);
        if (ImGui.SliderInt("Columns", ref bar.Columns, 1, BarConfig.MaxColumns))
        {
            bar.ClampGrid();
            changed = true;
        }

        var hidden = bar.HiddenSlotCount;
        if (hidden > 0)
            ImGui.TextDisabled($"{hidden} slot(s) are hidden outside the grid; they come back when you add the row/column again.");

        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Button size", ref bar.ButtonSize, 16f, 128f, "%.0f px");

        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Padding", ref bar.Padding, 0f, 24f, "%.0f px");

        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Icon opacity", ref bar.IconOpacity, 0.05f, 1f, "%.2f");

        ImGui.SetNextItemWidth(200f);
        changed |= ImGui.SliderFloat("Background opacity", ref bar.BackgroundOpacity, 0f, 1f, "%.2f");

        if (ImGui.Button("Clear all slots") && ImGui.GetIO().KeyCtrl)
        {
            bar.ClearAll();
            changed = true;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hold Ctrl and click. Also clears hidden slots.");

        ImGui.SameLine();
        if (ImGui.Button("Reset position"))
        {
            this.plugin.ResetBarPosition(bar);
        }

        ImGui.SameLine();
        var delete = ImGui.Button("Delete bar") && ImGui.GetIO().KeyCtrl && ImGui.GetIO().KeyShift;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hold Ctrl+Shift and click.");

        if (changed)
            this.plugin.RequestSave();

        ImGui.Spacing();
        return delete;
    }

    private void DrawMacrosTab()
    {
        ImGui.TextWrapped("Drag a macro onto any bar slot. You can also drag macros straight out of the game's own Macro window (User Macros / Shared Macros).");
        ImGui.TextDisabled("On a bar: drag between slots to swap, drag off the bar to clear, right-click for more.");

        if (!this.plugin.Macros.Available)
        {
            ImGui.TextDisabled("Macros are not loaded yet (log in first).");
            return;
        }

        if (!ImGui.BeginTabBar("##macro_sets"))
            return;

        if (ImGui.BeginTabItem("Individual"))
        {
            this.DrawMacroGrid(MacroSet.Individual);
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Shared"))
        {
            this.DrawMacroGrid(MacroSet.Shared);
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void DrawMacroGrid(MacroSet set)
    {
        if (!ImGui.BeginChild($"##grid{(int)set}", Vector2.Zero, false))
        {
            ImGui.EndChild();
            return;
        }

        var spacing = 4f;
        var perRow = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (PickerIconSize + spacing)));
        var drawList = ImGui.GetWindowDrawList();
        var size = new Vector2(PickerIconSize);
        var shown = 0;

        for (var i = 0; i < MacroCache.MacrosPerSet; i++)
        {
            var macro = new MacroRef(set, i);
            var info = this.plugin.Macros.Get(macro);

            if (shown % perRow != 0)
                ImGui.SameLine(0f, spacing);
            shown++;

            var min = ImGui.GetCursorScreenPos();
            var max = min + size;
            ImGui.InvisibleButton($"##pick{(int)set}_{i}", size);

            drawList.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.35f)), 4f);
            if (!info.IsEmpty && info.IconId != 0)
            {
                var wrap = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(info.IconId)).GetWrapOrEmpty();
                drawList.AddImage(wrap.Handle, min, max);
            }

            drawList.AddRect(min, max, ImGui.GetColorU32(new Vector4(0.6f, 0.6f, 0.6f, info.IsEmpty ? 0.2f : 0.6f)), 4f);
            var number = i.ToString("00");
            drawList.AddText(min + new Vector2(2f, 1f), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, info.IsEmpty ? 0.3f : 0.9f)), number);

            if (info.IsEmpty)
                continue;

            if (!this.plugin.Drag.Active && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4f))
                this.plugin.Drag.StartFromPicker(SlotContent.FromMacro(macro), info.IconId);

            if (ImGui.IsItemHovered() && !this.plugin.Drag.Active)
            {
                ImGui.BeginTooltip();
                ImGui.Text(info.Name.Length > 0 ? info.Name : "(no name)");
                ImGui.TextDisabled(macro.ToString());
                ImGui.Separator();
                foreach (var line in MacroCache.ReadLines(macro, 8))
                    ImGui.Text(line);
                ImGui.EndTooltip();
            }
        }

        ImGui.EndChild();
    }

    private void DrawGameDragTab()
    {
        if (ImGui.Checkbox("Accept things dragged from the game UI", ref this.Config.EnableGameDrag))
            this.plugin.RequestSave();

        if (ImGui.Checkbox("Keep the original when dragging from a game hotbar", ref this.Config.KeepGameHotbarSlot))
            this.plugin.RequestSave();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The game removes a hotbar slot that is dropped outside its hotbars. With this on, MacroBar puts it back (copy instead of move).");

        ImGui.Separator();

        if (ImGui.Checkbox("Show bars in Group Pose", ref this.Config.ShowInGpose))
            this.plugin.RequestSave();

        if (ImGui.Checkbox("Middle-click to hide / show all bars", ref this.Config.MiddleClickToggle))
            this.plugin.RequestSave();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("A middle-click anywhere on screen hides all bars; the next one brings them back.\nClicks on other plugin windows and middle-drags are ignored. /macrobar toggle also brings them back.");

        ImGui.TextWrapped(
            "Drag an action from Actions & Traits, a macro from the Macro window, a slot from a game hotbar, " +
            "an item, emote, mount, gear set... and release it over a bar slot. " +
            "If you use the game's \"click to pick up / click to drop\" drag mode, click the slot to drop.");

        ImGui.Separator();
        ImGui.Text("Debug readout (last game drag seen)");

        var watcher = this.plugin.GameDrag;
        if (!watcher.LastSeenAny)
        {
            ImGui.TextDisabled("No game drag seen yet. Drag something in the game UI.");
            return;
        }

        ImGui.Text($"Dragging now: {watcher.IsDragging}   Click-to-drop mode: {watcher.ReclickToDrop}");
        ImGui.Text($"Source window: {(watcher.LastSource.Length > 0 ? watcher.LastSource : "(not found)")}");
        ImGui.Text($"Type: {watcher.LastType} ({(int)watcher.LastType})");
        ImGui.Text($"Payload Int1: {watcher.LastInt1}   Int2: {watcher.LastInt2}   RefIndex: {watcher.LastReferenceIndex}");
        ImGui.Text($"Decoded: {(watcher.LastDecoded is { } d ? d.ToString() : "(not accepted)")}");
        ImGui.TextDisabled($"How: {watcher.LastDecodeNote}");

        ImGui.Spacing();
        ImGui.TextDisabled("If a drag is rejected or lands as the wrong thing, copy this line and paste it:");
        var line = watcher.DebugLine;
        ImGui.TextWrapped(line);
        if (ImGui.Button("Copy debug line"))
            ImGui.SetClipboardText(line);
    }

    private void SetAll(Action<BarConfig> action)
    {
        foreach (var bar in this.Config.Bars)
            action(bar);
        this.plugin.RequestSave();
    }
}
