using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace MacroBar;

/// <summary>Snapshot of one in-game macro, refreshed from RaptureMacroModule.</summary>
public sealed class MacroInfo
{
    public string Name = string.Empty;
    public uint IconId;
    public bool IsEmpty = true;
}

/// <summary>
/// Reads macros from <see cref="RaptureMacroModule"/> a few times per second for the macro
/// picker and macro tooltips. (Bar slots themselves run through <see cref="SlotRuntimeStore"/>.)
/// </summary>
public sealed unsafe class MacroCache
{
    public const int MacrosPerSet = 100;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);

    private readonly MacroInfo[][] macros =
    [
        CreateSet(),
        CreateSet(),
    ];

    private DateTime nextRefresh = DateTime.MinValue;

    public bool Available { get; private set; }

    private static MacroInfo[] CreateSet()
    {
        var set = new MacroInfo[MacrosPerSet];
        for (var i = 0; i < set.Length; i++)
            set[i] = new MacroInfo();
        return set;
    }

    public MacroInfo Get(MacroRef macro) => this.macros[(int)macro.Set][macro.Index];

    /// <summary>Call once per frame; actually re-reads game memory only every <see cref="RefreshInterval"/>.</summary>
    public void Update(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now < this.nextRefresh)
            return;
        this.nextRefresh = now + RefreshInterval;

        var module = RaptureMacroModule.Instance();
        this.Available = module != null;
        if (module == null)
            return;

        for (var set = 0; set < 2; set++)
        {
            for (var i = 0; i < MacrosPerSet; i++)
            {
                var info = this.macros[set][i];
                var macro = module->GetMacro((uint)set, (uint)i);
                if (macro == null || !macro->IsNotEmpty())
                {
                    info.IsEmpty = true;
                    info.Name = string.Empty;
                    info.IconId = 0;
                    continue;
                }

                info.IsEmpty = false;
                info.IconId = macro->IconId;
                info.Name = macro->Name.ToString();
            }
        }
    }

    /// <summary>Reads the macro's text lines fresh from game memory (used for tooltips).</summary>
    public static List<string> ReadLines(MacroRef macro, int maxLines)
    {
        var result = new List<string>();
        var module = RaptureMacroModule.Instance();
        if (module == null || !macro.IsValid)
            return result;

        var m = module->GetMacro((uint)macro.Set, (uint)macro.Index);
        if (m == null)
            return result;

        var lines = m->Lines;
        for (var i = 0; i < lines.Length && result.Count < maxLines; i++)
        {
            var text = lines[i].ToString();
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(text);
        }

        return result;
    }
}
