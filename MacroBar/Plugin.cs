using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using MacroBar.Windows;

namespace MacroBar;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string CommandName = "/macrobar";
    private const int HotbarRestoreFrames = 30;
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("MacroBar");
    private readonly List<BarWindow> barWindows = new();
    private readonly List<(int BarId, int Index)> pendingExecutes = new();
    private readonly List<HotbarRestore> pendingRestores = new();

    /// <summary>Max mouse travel (squared px) between middle press and release that still counts as a click.</summary>
    private const float MiddleClickSlopSq = 36f;

    /// <summary>All bars hidden by middle-click. Session-only, never saved.</summary>
    private bool hiddenByMiddleClick;

    /// <summary>Where the current middle press started, or null when it should be ignored.</summary>
    private Vector2? middleDownPos;

    /// <summary>Set by bar windows while the mouse is over them; read (and reset) on the next frame.</summary>
    private bool barHovered;

    private DateTime? saveAt;
    private bool rebuildPending;
    private bool cancelGameDragPending;

    public Plugin()
    {
        this.Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        this.Configuration.Migrate();
        if (this.Configuration.Bars.Count == 0)
            this.Configuration.AddBar();
        foreach (var bar in this.Configuration.Bars)
            bar.ClampGrid();

        this.Macros = new MacroCache();
        this.Slots = new SlotRuntimeStore();
        this.GameDrag = new GameDragWatcher(this.Slots);
        this.Drag = new DragController(this);

        this.ConfigWindow = new ConfigWindow(this);
        this.windowSystem.AddWindow(this.ConfigWindow);
        this.RebuildBarWindows();

        CommandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "Open MacroBar settings. \"/macrobar lock\" toggles position lock on all bars, \"/macrobar toggle\" shows/hides all bars.",
        });

        PluginInterface.UiBuilder.Draw += this.DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi += this.ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += this.ToggleConfigUi;
        Framework.Update += this.OnFrameworkUpdate;
    }

    public Configuration Configuration { get; }

    public MacroCache Macros { get; }

    public SlotRuntimeStore Slots { get; }

    public GameDragWatcher GameDrag { get; }

    public DragController Drag { get; }

    public ConfigWindow ConfigWindow { get; }

    public void Dispose()
    {
        Framework.Update -= this.OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= this.DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi -= this.ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= this.ToggleConfigUi;
        CommandManager.RemoveHandler(CommandName);

        this.windowSystem.RemoveAllWindows();
        this.Slots.Dispose();

        if (this.saveAt != null)
            this.Configuration.Save();
    }

    /// <summary>Debounced save, so dragging sliders/windows does not hammer the disk.</summary>
    public void RequestSave() => this.saveAt = DateTime.UtcNow + SaveDelay;

    public void ToggleConfigUi() => this.ConfigWindow.Toggle();

    /// <summary>Uses a bar slot on the next framework tick, exactly like clicking a game hotbar slot.</summary>
    public void QueueExecute(BarConfig bar, int index) => this.pendingExecutes.Add((bar.Id, index));

    /// <summary>Ends the game's drag on the next framework tick (click-to-drop mode).</summary>
    public void QueueCancelGameDrag() => this.cancelGameDragPending = true;

    /// <summary>Called by a bar window each frame the mouse is over it.</summary>
    public void NoteBarHovered() => this.barHovered = true;

    public BarConfig AddBar()
    {
        var bar = this.Configuration.AddBar();
        bar.HasPosition = true;
        bar.PosX = 200f + (20f * (bar.Id % 10));
        bar.PosY = 200f + (20f * (bar.Id % 10));
        this.rebuildPending = true;
        this.RequestSave();
        return bar;
    }

    public void RemoveBar(BarConfig bar)
    {
        this.Configuration.Bars.Remove(bar);
        this.rebuildPending = true;
        this.RequestSave();
    }

    public void ResetBarPosition(BarConfig bar)
    {
        bar.HasPosition = true;
        bar.PosX = 200f;
        bar.PosY = 200f;
        foreach (var window in this.barWindows)
        {
            if (ReferenceEquals(window.Bar, bar))
                window.RequestReposition();
        }

        this.RequestSave();
    }

    /// <summary>Recreates bar windows. Never call while the WindowSystem is drawing; set <see cref="rebuildPending"/> instead.</summary>
    private void RebuildBarWindows()
    {
        foreach (var window in this.barWindows)
            this.windowSystem.RemoveWindow(window);
        this.barWindows.Clear();

        foreach (var bar in this.Configuration.Bars)
        {
            var window = new BarWindow(this, bar);
            this.barWindows.Add(window);
            this.windowSystem.AddWindow(window);
        }
    }

    private void DrawUi()
    {
        this.Macros.Update();
        this.Drag.BeginFrame();

        // A game drag ended: if it was released over a slot, place it there.
        if (this.GameDrag.PendingDrop is { } drop)
        {
            this.GameDrag.PendingDrop = null;
            if (this.Drag.HandleGameDrop(drop.Content) && drop.FromGameHotbar && this.Configuration.KeepGameHotbarSlot)
                this.pendingRestores.Add(new HotbarRestore(drop.SourceHotbarId, drop.SourceSlotId, drop.Content, HotbarRestoreFrames));
        }

        if (this.rebuildPending)
        {
            this.rebuildPending = false;
            this.RebuildBarWindows();
        }

        // Dalamud hides all plugin UI in GPose unless this is set.
        PluginInterface.UiBuilder.DisableGposeUiHide = this.Configuration.ShowInGpose;

        this.HandleMiddleClickToggle();

        var loggedIn = ClientState.IsLoggedIn;
        foreach (var window in this.barWindows)
            window.IsOpen = loggedIn && window.Bar.Visible && !this.hiddenByMiddleClick;

        this.windowSystem.Draw();
        this.Drag.EndFrame();
    }

    /// <summary>
    /// A middle click (press and release without moving) anywhere hides or shows all bars.
    /// Clicks on other ImGui windows (settings, other plugins) are ignored; middle-drags are ignored too.
    /// </summary>
    private void HandleMiddleClickToggle()
    {
        var overBar = this.barHovered;
        this.barHovered = false;

        if (!this.Configuration.MiddleClickToggle || !ClientState.IsLoggedIn)
        {
            this.hiddenByMiddleClick = false;
            this.middleDownPos = null;
            return;
        }

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Middle))
        {
            var overOtherUi = !overBar && ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow);
            this.middleDownPos = overOtherUi ? null : ImGui.GetMousePos();
        }

        if (this.middleDownPos is { } down && ImGui.IsMouseReleased(ImGuiMouseButton.Middle))
        {
            this.middleDownPos = null;
            var moved = Vector2.DistanceSquared(down, ImGui.GetMousePos()) > MiddleClickSlopSq;
            if (!moved && !this.Drag.Active && this.GameDrag.ActiveContent == null)
                this.hiddenByMiddleClick = !this.hiddenByMiddleClick;
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            this.GameDrag.Poll(this.Configuration.EnableGameDrag && ClientState.IsLoggedIn);

            if (this.cancelGameDragPending)
            {
                this.cancelGameDragPending = false;
                this.GameDrag.CancelGameDrag();
            }

            if (ClientState.IsLoggedIn)
            {
                this.Slots.Update(this.Configuration);

                foreach (var (barId, index) in this.pendingExecutes)
                    this.Slots.Execute(barId, index);
                this.pendingExecutes.Clear();

                this.ProcessHotbarRestores();
            }
            else
            {
                this.pendingExecutes.Clear();
                this.pendingRestores.Clear();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "MacroBar framework update failed");
        }

        if (this.saveAt is { } at && DateTime.UtcNow >= at)
        {
            this.saveAt = null;
            this.Configuration.Save();
        }
    }

    /// <summary>
    /// Dropping a game hotbar slot onto a bar looks like "dropped outside" to the game, which removes it
    /// from that hotbar. Put it back so dragging from a game hotbar copies instead of moves.
    /// </summary>
    private void ProcessHotbarRestores()
    {
        if (this.pendingRestores.Count == 0)
            return;

        var module = RaptureHotbarModule.Instance();
        if (module == null)
            return;

        for (var i = this.pendingRestores.Count - 1; i >= 0; i--)
        {
            var restore = this.pendingRestores[i];
            var slot = module->GetSlotById((uint)restore.HotbarId, (uint)restore.SlotId);
            if (slot != null && slot->CommandType == RaptureHotbarModule.HotbarSlotType.Empty)
            {
                module->SetAndSaveSlot((uint)restore.HotbarId, (uint)restore.SlotId, restore.Content.Type, restore.Content.Id, false, true);
                this.pendingRestores.RemoveAt(i);
                continue;
            }

            if (slot == null || restore.FramesLeft <= 1)
            {
                this.pendingRestores.RemoveAt(i);
                continue;
            }

            this.pendingRestores[i] = restore with { FramesLeft = restore.FramesLeft - 1 };
        }
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "lock":
            {
                var lockAll = this.Configuration.Bars.Any(b => !b.LockPosition);
                foreach (var bar in this.Configuration.Bars)
                    bar.LockPosition = lockAll;
                this.RequestSave();
                break;
            }

            case "toggle":
            {
                // Bars hidden by middle-click come back first.
                if (this.hiddenByMiddleClick)
                {
                    this.hiddenByMiddleClick = false;
                    break;
                }

                var showAll = this.Configuration.Bars.Any(b => !b.Visible);
                foreach (var bar in this.Configuration.Bars)
                    bar.Visible = showAll;
                this.RequestSave();
                break;
            }

            default:
                this.ToggleConfigUi();
                break;
        }
    }

    private readonly record struct HotbarRestore(int HotbarId, int SlotId, SlotContent Content, int FramesLeft);
}
