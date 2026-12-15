# MacroBar

A Dalamud plugin that adds free-floating, Bartender-style action bars to FFXIV. Drag skills, macros, items, emotes and anything else that fits on a game hotbar straight out of the game UI onto little square slots.

- Add as many bars as you like. Each bar has its own rows, columns, button size, padding, icon opacity, background opacity, position lock, button lock and visibility.
- Every slot is backed by the game's own hotbar slot struct (`RaptureHotbarModule.HotbarSlot`), so the game itself provides:
  - the icon, including combo and upgraded actions (the "apparent" action),
  - the name, the cooldown sweep, charges, the grey-out when an action can't be used, and the red tint when the target is out of range,
  - execution on click (`RaptureHotbarModule.ExecuteSlot`), which works exactly like clicking a game hotbar slot for actions, macros, items, emotes, gear sets, mounts and the rest.
- Macro slots point at the macro set and index, so edits you make to a macro in game show up on the bar.
- The layout is saved in the plugin config (`%APPDATA%\XIVLauncher\pluginConfigs\MacroBar.json`).

## Putting things on a bar

| From | How |
| --- | --- |
| **Actions & Traits** window | Drag a skill onto a slot. |
| **Macro** window (User / Shared) | Drag a macro onto a slot. |
| A **game hotbar** | Drag a slot onto a bar. By default the game hotbar keeps its copy (see below). |
| Inventory, Emotes, Mounts, Minions, Gear Sets, General Actions, ... | Drag onto a slot. |
| The plugin's macro picker | `/macrobar` → **Macros** tab → drag an icon onto a slot. |
| A menu | Right-click a slot → **Assign Individual / Shared macro**. |

On a bar, drag one slot onto another to swap them, or drag a slot off the bar into empty space to clear it. Right-click a slot to **Use**, **Clear** or lock it.
**Lock buttons** stops slots from being dragged around or off the bar by accident. Toggle it with the little **padlock** beside each bar (gold and closed = locked). Hold **Shift** to drag anyway. You can hide the padlock in the bar's settings.
When a bar's position is unlocked, it shows a small header you can grab to move it. Ctrl + mouse wheel over the bar changes the button size.

In the game's "click to pick up / click to drop" drag mode, click the slot to drop.

### How the game-UI drag works

ImGui can't see game UI drags by itself, so the plugin watches the game's drag-and-drop manager (`AtkStage → AtkDragDropManager`) every framework tick:

1. While `IsDragging` is set, it reads the drag type (`AtkDragDropInterface.DragDropType`) and the payload (`PayloadContainer.Int1/Int2`, where Int2 is the action, emote or item id). It also finds the **game window the drag started in**, by walking the drag component's nodes up to the owning addon. The decision is based on that window, not on the drag-type label, because the labels for the hotbar-style drag types in FFXIVClientStructs aren't reliable:
   - **Game hotbars** (`_ActionBar`, `_ActionBar01`–`09`, cross hotbars): it reads the source hotbar slot (`GetSlotById`) and copies what's in it.
   - **Macro window**: set and index, stored the way hotbars encode macros (Shared = 256 + index).
   - **Inventory windows** (Inventory, Armoury Chest, retainer grids): it reads the item in that container slot (HQ = item id + 1,000,000). Items are accepted **only** from these windows. An id is never treated as an item by guesswork.
   - **Actions & Traits, Emote, Mount/Minion guides, Gear Set list, ...**: the slot type comes from the window, and the id is Int2. It's kept only if the game returns an icon for it.
   - **Unknown window**: only plain drag types such as Action, Emote or Mount are accepted, again only if the game returns an icon. Items and hotbar-style types are rejected.
2. While you drag over a bar, the slot under the cursor is highlighted.
3. When the game's drag ends with the cursor over a slot, the slot gets the decoded content. The game sees a drop on empty space.

Dropping a game hotbar slot on empty space normally removes it from that hotbar. With **Keep the original when dragging from a game hotbar** on (the default), MacroBar puts it straight back into the game hotbar, so the drag copies instead of moving it.

`/macrobar` → **Game drag** shows the source window, raw type, Int1, Int2 and the decode result for the last game drag, plus a **Copy debug line** button. If something is rejected or lands as the wrong thing, paste that line. It tells you what to fix in `GameDragWatcher.Decode`.

## Commands

| Command | Effect |
| --- | --- |
| `/macrobar` | Open or close the settings window |
| `/macrobar lock` | Lock or unlock the position of every bar |
| `/macrobar toggle` | Show or hide every bar (brings back bars hidden with middle-click first) |

## Hiding and Group Pose

- **Middle-click** anywhere (a click, not a drag) hides all bars; the next middle-click shows them again. Clicks on other plugin windows are ignored. This is session-only and can be turned off in settings ("Middle-click to hide / show all bars").
- Bars stay visible in **Group Pose** by default. Turn off "Show bars in Group Pose" in settings to let Dalamud hide them there.

## Building

Requirements:
- The .NET 10 SDK (`dotnet --list-sdks` should list a `10.0.x` SDK).
- XIVLauncher with Dalamud installed and launched at least once. The build references Dalamud from `%APPDATA%\XIVLauncher\addon\Hooks\dev\`.

The project uses `Dalamud.NET.Sdk/15.0.0`, which matches Dalamud 15.0.4.3 / .NET 10.

Run these from PowerShell, one at a time:

```powershell
cd <path to your clone>\MacroBar
```

```powershell
dotnet build -c Debug
```

The output is `MacroBar\bin\Debug\MacroBar.dll` (inside your clone), with `MacroBar.json` next to it.
A Release build (`dotnet build -c Release`) also writes a packaged zip to `bin\Release\MacroBar\latest.zip`.

## Adding it to Dalamud as a dev plugin

1. In game, open the Dalamud settings: `/xlsettings` → **Experimental**.
2. Under **Dev Plugin Locations**, add the full path to the DLL:
   `<path to your clone>\MacroBar\bin\Debug\MacroBar.dll`
   Click **+**, then **Save and Close**.
3. Open `/xlplugins` → **Dev Tools** → **Installed Dev Plugins** and enable **MacroBar**.
4. After rebuilding, use the **reload** button on the plugin's entry in the dev plugin list to pick up the new DLL. You don't need to restart the game.

## Project layout

```
MacroBar/
  MacroBar.csproj           Dalamud.NET.Sdk project
  MacroBar.json             Plugin manifest
  Plugin.cs                 Entry point, services, commands, draw/framework loops, hotbar restore, saving
  Configuration.cs          Bars, slots (hotbar slot type + id), settings
  SlotRuntimeStore.cs       One private game HotbarSlot per bar slot: icon, cooldown, usability, execute
  GameDragWatcher.cs        Watches AtkDragDropManager and decodes game-UI drags into slot contents
  DragController.cs         Plugin-side drag & drop (swap, assign, clear) and drop placement
  MacroCache.cs             Macro names/icons/lines for the picker and macro tooltips
  Windows/BarWindow.cs      One bar: slot grid, cooldown overlay, tooltip, right-click menu
  Windows/ConfigWindow.cs   Settings, macro picker, game-drag debug readout
```
