const string Version = "1.0.0";

private const string DefaultConfig = @"; Block selection and timing.
[RefineryOrganizer]
; Refinery name tag.
RefineryTag=[Refinery]
; Ore cargo name tag.
OreContainerTag=[Ore]
; Ingot cargo name tag.
IngotContainerTag=[Ingot]
; Optional exact LCD name.
LCDName=
; World refinery speed multiplier.
RefinerySpeedMultiplier=1
; Seconds between cycles.
IdleRuns=5
; Failures before stopping.
MaxConsecutiveFailures=3

; Ores: 0=off; positive=on.
[Ores]
Stone=0
Scrap=0
Iron=0
Gold=0
Magnesium=0
Silicon=0
Nickel=0
Silver=0
Cobalt=0
Platinum=0
Uranium=0

; Priority stock kg; 0=unranked.
[IngotTargets]
Iron=0
Gold=0
Magnesium=0
Silicon=0
Nickel=0
Silver=0
Cobalt=0
Platinum=0
Uranium=0

; Ore-to-ingot subtype names.
[OreIngotMap]
; Ore/Iron -> Ingot/Iron.
Iron=Iron
";
private const long IdleIntervalTicks = 60L * (TimeSpan.TicksPerSecond / 60);
private readonly List<IMyRefinery> refs = new List<IMyRefinery>();
private readonly List<IMyCargoContainer> cargo = new List<IMyCargoContainer>();
private readonly List<IMyCargoContainer> ingotCargo = new List<IMyCargoContainer>();
private readonly List<MyInventoryItem> items = new List<MyInventoryItem>();
private readonly List<MyItemType> ores = new List<MyItemType>();
private readonly List<bool> enabledOres = new List<bool>();
private readonly List<decimal> allocations = new List<decimal>();
private readonly List<int> order = new List<int>();
private readonly List<MyItemType> ingots = new List<MyItemType>();
private readonly List<double> scores = new List<double>();
private readonly Dictionary<MyItemType, decimal> targets = new Dictionary<MyItemType, decimal>();
private readonly Dictionary<MyItemType, decimal> stocks = new Dictionary<MyItemType, decimal>();
private readonly Dictionary<string, string> mappings = new Dictionary<string, string>();
private readonly List<MyItemType> accepted = new List<MyItemType>();
private readonly List<List<MyItemType>> accepts = new List<List<MyItemType>>();
private readonly List<IMyTerminalBlock> catalogBlocks = new List<IMyTerminalBlock>();
private readonly HashSet<string> catalogOres = new HashSet<string>();
private readonly HashSet<string> catalogIngots = new HashSet<string>();
private string catalogData = "";
private VRage.Game.ModAPI.Ingame.Utilities.MyIni ini;
private string phase = "init", message = "";
private int i, j, k, ore, idle, failures, idleRuns = 5, maxFailures = 3, check;
private decimal supply, capacity, probeLow, probeHigh, remaining;
private int eligible, firstEligible;
private bool probing, capacityLimited, cleanupOnly;
private long elapsedTicks;
private IMyTextPanel lcd;
private string lcdName = "", lcdWarning = "", reportNext;
private double worldSpeed = 1, reportTotal;
private bool refillActive, reportIncomplete, refineriesPaused;
private int reportIndex;
private readonly List<double> refinerySpeeds = new List<double>();
private readonly Dictionary<MyItemType, decimal> reportOre = new Dictionary<MyItemType, decimal>();
private readonly Dictionary<MyItemType, double> reportSpeed = new Dictionary<MyItemType, double>();
private readonly System.Text.StringBuilder reportText = new System.Text.StringBuilder();

public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update10; }

private bool ApplyDefaultConfig()
{
    var config = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    if (!config.TryParse(Me.CustomData)) return false;
    var defaults = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    defaults.TryParse(DefaultConfig);
    var keys = new List<VRage.Game.ModAPI.Ingame.Utilities.MyIniKey>();
    config.GetKeys("Ores", keys);
    foreach (var key in keys) config.Delete(key);
    string preserved = config.ToString();
    config = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    config.TryParse(preserved);
    defaults.GetKeys(keys);
    foreach (var key in keys)
    {
        if ((key.Section == "OreIngotMap" || key.Section == "IngotTargets") && config.ContainsKey(key)) continue;
        config.Set(key, defaults.Get(key).ToString());
        config.SetComment(key, defaults.GetComment(key));
    }
    var sections = new List<string>();
    defaults.GetSections(sections);
    foreach (string section in sections) config.SetSectionComment(section, defaults.GetSectionComment(section));
    Me.CustomData = config.ToString();
    return true;
}

private bool Valid(IMyTerminalBlock b)
{
    return b != null && b.CubeGrid == Me.CubeGrid && GridTerminalSystem.CanAccess(b);
}

private void ResumeRefineries()
{
    if (!refineriesPaused) return;
    foreach (var refinery in refs)
        if (Valid(refinery))
        {
            refinery.UseConveyorSystem = true;
            refinery.Enabled = true;
        }
    refineriesPaused = false;
}

private void Fail(string reason, bool hard)
{
    ResumeRefineries();
    message = reason;
    failures++;
    idle = 0;
    k = 0;
    elapsedTicks = 0;
    phase = hard || failures >= maxFailures ? "stopped" : "idle";
    if (refillActive) BeginReport();
    if (phase == "stopped") Me.Enabled = false;
}

public void Main(string argument, UpdateType updateSource)
{
    Echo("RefineryOrganizer v" + Version);
    if (phase == "idle") elapsedTicks += Math.Max(0L, Runtime.TimeSinceLastRun.Ticks);
    if (string.Equals(argument, "cleanup", StringComparison.OrdinalIgnoreCase))
    {
        ResumeRefineries(); refillActive = false; cleanupOnly = true;
        elapsedTicks = 0;
        catalogBlocks.Clear(); catalogOres.Clear(); catalogIngots.Clear(); catalogData = "";
        phase = "cleanupInit"; k = 0; failures = 0; message = "Cleanup scheduled";
        Echo(message); ShowMetrics(); return;
    }
    if (string.Equals(argument, "discover", StringComparison.OrdinalIgnoreCase))
    {
        var config = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
        if (!config.TryParse(Me.CustomData))
        {
            Echo("Cannot discover: invalid INI. CustomData unchanged."); ShowMetrics(); return;
        }
        ResumeRefineries(); refillActive = false; cleanupOnly = false;
        ini = config; catalogData = Me.CustomData;
        catalogBlocks.Clear(); catalogOres.Clear(); catalogIngots.Clear();
        i = 0; j = 0; k = 0; failures = 0; elapsedTicks = 0;
        phase = "catalogBlocks";
        Echo("Ore/ingot discovery scheduled; replaces configuration lists."); ShowMetrics(); return;
    }
    bool configure = string.Equals(argument, "config", StringComparison.OrdinalIgnoreCase);
    if (configure || string.Equals(argument, "reset", StringComparison.OrdinalIgnoreCase))
    {
        if (configure && !ApplyDefaultConfig())
        {
            Echo("Cannot apply defaults: invalid INI. CustomData unchanged."); ShowMetrics(); return;
        }
        ResumeRefineries(); refillActive = false; cleanupOnly = false;
        elapsedTicks = 0;
        catalogBlocks.Clear(); catalogOres.Clear(); catalogIngots.Clear(); catalogData = "";
        phase = "init"; k = 0; failures = 0; message = "Reset scheduled";
        Echo(configure ? "Defaults applied; enable ores, then run reset." : "Reset scheduled; initializes next run."); ShowMetrics(); return;
    }
    if ((updateSource & UpdateType.Update10) == 0 && phase != "init") return;
    if (phase == "catalogBlocks" || phase == "catalogItems" || phase == "catalogWrite" || phase == "configured")
    {
        CatalogStep(); ShowStatus(); ShowMetrics(); return;
    }
    if (phase == "report") { ReportStep(); ShowStatus(); ShowMetrics(); return; }
    if (phase != "idle" || elapsedTicks >= IdleIntervalTicks)
    {
        elapsedTicks = phase == "idle" ? elapsedTicks % IdleIntervalTicks : 0;
        if (phase != "init" && phase != "cleanupInit" && phase != "discover" && phase != "stopped")
        {
            int count = refs.Count + cargo.Count + ingotCargo.Count;
            if (count > 0)
            {
                check %= count;
                IMyTerminalBlock b = check < refs.Count ? (IMyTerminalBlock)refs[check] : check < refs.Count + cargo.Count ? (IMyTerminalBlock)cargo[check - refs.Count] : ingotCargo[check - refs.Count - cargo.Count];
                check++;
                if (!Valid(b)) { Fail("Cached block disappeared or became inaccessible", true); ShowStatus(); ShowMetrics(); return; }
            }
        }
        Step();
    }
    ShowStatus();
    ShowMetrics();
}

private void ShowMetrics()
{
    Echo("Last run: " + Runtime.LastRunTimeMs.ToString("0.000") + " ms");
    Echo("Instructions: " + Runtime.CurrentInstructionCount + "/" + Runtime.MaxInstructionCount);
}

private void ShowStatus()
{
    Echo("Refinery Organizer");
    if (phase == "stopped")
    {
        Echo("Stopped: " + message);
        Echo("Fix issue, enable PB, run reset.");
        return;
    }
    if (phase == "init" || phase == "cleanupInit") Echo("Initialization pending");
    else if (phase == "cleaned") { Echo(message); Echo("Enable PB, run reset to resume."); }
    else if (phase == "catalogBlocks") Echo("Finding inventory blocks");
    else if (phase == "catalogItems") Echo("Discovering item types: " + i + "/" + catalogBlocks.Count);
    else if (phase == "catalogWrite") Echo("Writing discovered configuration");
    else if (phase == "configured") { Echo(message); Echo("Enable ores/edit targets; run reset."); }
    else if (phase == "discover") Echo("Scanning blocks: " + i + "/" + (refs.Count + cargo.Count + ingotCargo.Count));
    else if (phase == "idle") Echo("Waiting: " + idle + "/" + idleRuns + " seconds");
    else if (phase == "report") Echo("Updating refinery LCD");
    else if (phase == "stocks") Echo("Counting ingot stocks");
    else if (phase == "priority") Echo("Ordering ores by ingot stocks");
    else if (phase == "count") Echo("Counting " + CurrentOreName());
    else if (phase == "capacity") Echo("Checking " + CurrentOreName() + " capacity: " + Math.Min(i + 1, refs.Count) + "/" + refs.Count);
    else if (phase == "allocate") Echo("Balancing " + CurrentOreName());
    else
    {
        string action = phase == "off" ? "Pausing" : phase == "on" ? "Starting" : phase == "clear" ? "Clearing ore from" : "Loading " + CurrentOreName() + " into";
        Echo(action + " refinery: " + Math.Min(i + 1, refs.Count) + "/" + refs.Count);
    }
    if (lcdWarning.Length > 0) Echo(lcdWarning);
    if (failures > 0) Echo("Failures: " + failures + "/" + maxFailures + " - " + message);
    else if (phase == "idle") Echo(message);
}

private string CurrentOreName()
{
    return ore < order.Count ? ores[order[ore]].SubtypeId : "ore";
}

private int ComparePriority(int a, int b)
{
    int result = scores[a].CompareTo(scores[b]);
    return result == 0 ? a.CompareTo(b) : result;
}

private void FinishCatalog(string result)
{
    catalogBlocks.Clear(); catalogOres.Clear(); catalogIngots.Clear(); catalogData = "";
    ini = null; phase = "configured"; message = result;
}

private void CatalogStep()
{
    if (phase == "configured") return;
    if (phase == "catalogBlocks")
    {
        GridTerminalSystem.GetBlocksOfType<IMyTerminalBlock>(catalogBlocks, b => b.CubeGrid == Me.CubeGrid && GridTerminalSystem.CanAccess(b) && b.HasInventory);
        if (catalogBlocks.Count == 0) { FinishCatalog("No accessible inventories. CustomData unchanged."); return; }
        phase = "catalogItems";
        return;
    }
    if (phase == "catalogItems")
    {
        while (i < catalogBlocks.Count)
        {
            var b = catalogBlocks[i];
            if (!Valid(b)) { FinishCatalog("Discovery block unavailable. CustomData unchanged."); return; }
            if (j >= b.InventoryCount) { i++; j = 0; continue; }
            var inv = b.GetInventory(j++);
            if (inv == null) { FinishCatalog("Discovery inventory unavailable. CustomData unchanged."); return; }
            accepted.Clear(); inv.GetAcceptedItems(accepted);
            foreach (var type in accepted)
            {
                if (type.TypeId == "MyObjectBuilder_Ore") catalogOres.Add(type.SubtypeId);
                else if (type.TypeId == "MyObjectBuilder_Ingot") catalogIngots.Add(type.SubtypeId);
            }
            return;
        }
        phase = "catalogWrite";
        return;
    }
    if (Me.CustomData != catalogData) { FinishCatalog("CustomData changed during discovery; not replaced."); return; }
    if (catalogOres.Count == 0 || catalogIngots.Count == 0) { FinishCatalog("No ore/ingot types found. CustomData unchanged."); return; }
    var defaults = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    defaults.TryParse(DefaultConfig);
    var keys = new List<VRage.Game.ModAPI.Ingame.Utilities.MyIniKey>();
    defaults.GetKeys("RefineryOrganizer", keys);
    foreach (var key in keys)
    {
        ini.Set(key, defaults.Get(key).ToString());
        ini.SetComment(key, defaults.GetComment(key));
    }
    ini.SetSectionComment("RefineryOrganizer", defaults.GetSectionComment("RefineryOrganizer"));
    ini.DeleteSection("Ores"); ini.DeleteSection("IngotTargets"); ini.DeleteSection("OreIngotMap");
    ini.AddSection("Ores"); ini.AddSection("IngotTargets"); ini.AddSection("OreIngotMap");
    ini.SetSectionComment("Ores", defaults.GetSectionComment("Ores"));
    ini.SetSectionComment("IngotTargets", defaults.GetSectionComment("IngotTargets"));
    var names = new List<string>(catalogOres);
    names.Sort(StringComparer.Ordinal);
    defaults.GetKeys("Ores", keys);
    foreach (var key in keys)
        if (catalogOres.Contains(key.Name)) ini.Set("Ores", key.Name, 0);
    foreach (string name in names)
        if (!ini.ContainsKey("Ores", name)) ini.Set("Ores", name, 0);
    var outputs = new List<string>(catalogIngots);
    outputs.Sort(StringComparer.Ordinal);
    foreach (string name in outputs) ini.Set("IngotTargets", name, 0);
    foreach (string name in names)
    {
        if (catalogIngots.Contains(name)) continue;
        foreach (string output in outputs)
        {
            if (output.Contains(name) || name.Contains(output))
            {
                ini.Set("OreIngotMap", name, output);
                break;
            }
        }
    }
    ini.SetSectionComment("OreIngotMap", "Name matches; review.");
    Me.CustomData = ini.ToString();
    FinishCatalog("Discovered " + names.Count + " ores, " + outputs.Count + " ingots.");
}

private void Step()
{
    if (phase == "stopped" || phase == "cleaned") return;
    if (phase == "cleanupInit")
    {
        var config = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
        if (!config.TryParse(Me.CustomData)) { Fail("Invalid INI", true); return; }
        string section = "RefineryOrganizer";
        string rt = config.ContainsKey(section, "RefineryTag") ? config.Get(section, "RefineryTag").ToString().Trim() : "[Refinery]";
        string ct = config.ContainsKey(section, "OreContainerTag") ? config.Get(section, "OreContainerTag").ToString().Trim() : "[Ore]";
        if (rt.Length == 0 || ct.Length == 0) { Fail("Invalid cleanup tags", true); return; }
        idleRuns = 5; maxFailures = 3;
        if (config.ContainsKey(section, "IdleRuns") && (!int.TryParse(config.Get(section, "IdleRuns").ToString(), out idleRuns) || idleRuns < 1) || config.ContainsKey(section, "MaxConsecutiveFailures") && (!int.TryParse(config.Get(section, "MaxConsecutiveFailures").ToString(), out maxFailures) || maxFailures < 1)) { Fail("Invalid cleanup timing settings", true); return; }
        refs.Clear(); cargo.Clear(); ingotCargo.Clear();
        GridTerminalSystem.GetBlocksOfType<IMyRefinery>(refs, b => b.CubeGrid == Me.CubeGrid && b.CustomName.Contains(rt));
        GridTerminalSystem.GetBlocksOfType<IMyCargoContainer>(cargo, b => b.CubeGrid == Me.CubeGrid && b.CustomName.Contains(ct));
        if (refs.Count == 0 || cargo.Count == 0) { Fail("No tagged refineries or cargo", true); return; }
        ini = null; i = 0; j = 0; phase = "off";
        return;
    }
    if (phase == "init")
    {
        if (string.IsNullOrWhiteSpace(Me.CustomData)) Me.CustomData = DefaultConfig;
        refs.Clear(); cargo.Clear(); ingotCargo.Clear(); ores.Clear(); enabledOres.Clear(); allocations.Clear(); accepts.Clear();
        order.Clear(); ingots.Clear(); scores.Clear(); targets.Clear(); stocks.Clear(); mappings.Clear(); refinerySpeeds.Clear(); lcd = null; lcdWarning = ""; refillActive = false;
        ini = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
        if (!ini.TryParse(Me.CustomData)) { Fail("Invalid INI", true); return; }
        string section = "RefineryOrganizer";
        if (!ini.ContainsKey(section, "RefineryTag")) ini.Set(section, "RefineryTag", "[Refinery]");
        if (!ini.ContainsKey(section, "OreContainerTag")) ini.Set(section, "OreContainerTag", "[Ore]");
        if (!ini.ContainsKey(section, "IngotContainerTag")) ini.Set(section, "IngotContainerTag", "[Ingot]");
        if (!ini.ContainsKey(section, "IdleRuns")) ini.Set(section, "IdleRuns", 5);
        if (!ini.ContainsKey(section, "MaxConsecutiveFailures")) ini.Set(section, "MaxConsecutiveFailures", 3);
        string rt = ini.Get(section, "RefineryTag").ToString().Trim();
        string ct = ini.Get(section, "OreContainerTag").ToString().Trim();
        string it = ini.Get(section, "IngotContainerTag").ToString().Trim();
        if (!ini.ContainsKey(section, "LCDName")) ini.Set(section, "LCDName", "");
        if (!ini.ContainsKey(section, "RefinerySpeedMultiplier")) ini.Set(section, "RefinerySpeedMultiplier", 1);
        lcdName = ini.Get(section, "LCDName").ToString().Trim();
        if (!PositiveNumber(ini.Get(section, "RefinerySpeedMultiplier").ToString(), out worldSpeed))
        { Fail("Invalid refinery speed multiplier", true); return; }
        if (lcdName.Length > 0)
        {
            var panels = new List<IMyTextPanel>();
            GridTerminalSystem.GetBlocksOfType<IMyTextPanel>(panels, b => Valid(b) && b.CustomName == lcdName && b.BlockDefinition.SubtypeId == "LargeLCDPanel");
            if (panels.Count == 1) lcd = panels[0];
            else lcdWarning = "LCD missing or ambiguous: " + lcdName;
        }
        if (rt.Length == 0 || ct.Length == 0 || it.Length == 0 || !int.TryParse(ini.Get(section, "IdleRuns").ToString(), out idleRuns) || idleRuns < 1 || !int.TryParse(ini.Get(section, "MaxConsecutiveFailures").ToString(), out maxFailures) || maxFailures < 1) { Fail("Invalid settings", true); return; }
        var keys = new List<VRage.Game.ModAPI.Ingame.Utilities.MyIniKey>();
        ini.GetKeys("IngotTargets", keys);
        foreach (var key in keys)
        {
            decimal target;
            if (!decimal.TryParse(ini.Get(key).ToString().Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out target) || target < 0) { Fail("Invalid ingot target", true); return; }
            targets[MyItemType.MakeIngot(key.Name)] = target;
        }
        ini.GetKeys("OreIngotMap", keys);
        foreach (var key in keys)
        {
            string name = ini.Get(key).ToString().Trim();
            if (name.Length == 0 || name.IndexOf(',') >= 0) { Fail("Invalid ore ingot mapping", true); return; }
            mappings[key.Name] = name;
        }
        bool inOres = false;
        foreach (string raw in Me.CustomData.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("[")) { inOres = line == "[Ores]"; continue; }
            if (!inOres || line.Length == 0 || line.StartsWith(";")) continue;
            int eq = line.IndexOf('=');
            decimal value;
            if (eq < 1 || !decimal.TryParse(line.Substring(eq + 1).Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out value) || value < 0) { Fail("Invalid ore setting", true); return; }
            ores.Add(MyItemType.MakeOre(line.Substring(0, eq).Trim())); enabledOres.Add(value > 0);
        }
        GridTerminalSystem.GetBlocksOfType<IMyRefinery>(refs, b => b.CubeGrid == Me.CubeGrid && b.CustomName.Contains(rt));
        GridTerminalSystem.GetBlocksOfType<IMyCargoContainer>(cargo, b => b.CubeGrid == Me.CubeGrid && b.CustomName.Contains(ct));
        GridTerminalSystem.GetBlocksOfType<IMyCargoContainer>(ingotCargo, b => b.CubeGrid == Me.CubeGrid && b.CustomName.Contains(it));
        if (refs.Count == 0 || cargo.Count == 0) { Fail("No tagged refineries or cargo", true); return; }
        i = 0; phase = "discover"; return;
    }
    if (phase == "discover")
    {
        for (i = 0; i < refs.Count + cargo.Count + ingotCargo.Count; i++)
        {
            IMyTerminalBlock b = i < refs.Count ? (IMyTerminalBlock)refs[i] : i < refs.Count + cargo.Count ? (IMyTerminalBlock)cargo[i - refs.Count] : ingotCargo[i - refs.Count - cargo.Count];
            if (!Valid(b)) { Fail("Missing initialization block", true); return; }
            if (i >= refs.Count + cargo.Count) continue;
            if (i < refs.Count) { accepted.Clear(); refs[i].InputInventory.GetAcceptedItems(accepted); accepts.Add(new List<MyItemType>(accepted)); allocations.Add(0); refinerySpeeds.Add(lcd == null ? 1 : ReadSpeed(refs[i])); }
            items.Clear(); b.GetInventory(0).GetItems(items);
            foreach (var item in items)
                if (item.Type.TypeId == "MyObjectBuilder_Ore" && !ores.Contains(item.Type)) { ores.Add(item.Type); enabledOres.Add(false); ini.Set("Ores", item.Type.SubtypeId, "0"); }
        }
        for (int n = 0; n < ores.Count; n++)
        {
            string name;
            if (!mappings.TryGetValue(ores[n].SubtypeId, out name)) name = ores[n].SubtypeId;
            ingots.Add(MyItemType.MakeIngot(name)); scores.Add(0);
        }
        Me.CustomData = ini.ToString();
        ini = null; i = 0; k = 0; phase = "off"; message = "Initialized"; return;
    }
    if (phase == "idle") { if (++idle >= idleRuns) { i = 0; k = 0; phase = "off"; } return; }
    if (phase == "off" || phase == "on")
    {
        if (phase == "off") { refineriesPaused = true; capacityLimited = false; refillActive = !cleanupOnly; }
        for (i = 0; i < refs.Count; i++)
        {
            if (!Valid(refs[i])) { Fail("Missing refinery", true); return; }
            refs[i].Enabled = phase == "on"; refs[i].UseConveyorSystem = false;
        }
        if (phase == "on") refineriesPaused = false;
        i = 0; j = 0; ore = 0; phase = phase == "off" ? "clear" : "idle";
        if (phase == "idle") { failures = 0; idle = 0; message = capacityLimited ? "Cycle complete - capacity limited" : "Cycle complete"; elapsedTicks = 0; BeginReport(); }
        return;
    }
    if (phase == "clear")
    {
        while (i < refs.Count)
        {
            if (!Valid(refs[i])) { Fail("Missing refinery", true); return; }
            var inv = refs[i].InputInventory;
            items.Clear(); inv.GetItems(items, x => x.Type.TypeId == "MyObjectBuilder_Ore");
            if (items.Count == 0) { i++; j = 0; continue; }
            if (j == cargo.Count) { Fail("Cannot clear refinery ore", false); return; }
            if (!Valid(cargo[j])) { Fail("Missing cargo", true); return; }
            var before = inv.GetItemAmount(items[0].Type);
            inv.TransferItemTo(cargo[j].GetInventory(0), items[0]);
            if (inv.GetItemAmount(items[0].Type) >= before) j++;
            return;
        }
        if (cleanupOnly)
        {
            refineriesPaused = false; failures = 0; message = "Cleanup complete; refineries disabled";
            phase = "cleaned"; Me.Enabled = false;
            return;
        }
        i = 0; phase = "stocks";
        return;
    }
    if (phase == "stocks")
    {
        stocks.Clear();
        for (int n = 0; n < refs.Count + ingotCargo.Count; n++)
        {
            IMyTerminalBlock b = n < refs.Count ? (IMyTerminalBlock)refs[n] : ingotCargo[n - refs.Count];
            if (!Valid(b)) { Fail("Missing ingot stock block", true); return; }
            var inv = n < refs.Count ? refs[n].OutputInventory : ingotCargo[n - refs.Count].GetInventory(0);
            items.Clear(); inv.GetItems(items, x => x.Type.TypeId == "MyObjectBuilder_Ingot");
            foreach (var item in items)
            {
                decimal amount;
                stocks.TryGetValue(item.Type, out amount);
                stocks[item.Type] = amount + (decimal)item.Amount;
            }
        }
        phase = "priority";
        return;
    }
    if (phase == "priority")
    {
        order.Clear();
        for (int n = 0; n < ores.Count; n++)
        {
            if (!enabledOres[n]) continue;
            decimal target, stock;
            stocks.TryGetValue(ingots[n], out stock);
            scores[n] = ores[n].SubtypeId == "Stone" || ores[n].SubtypeId == "Scrap" ? double.NegativeInfinity : targets.TryGetValue(ingots[n], out target) && target > 0 ? (double)stock / (double)target : double.PositiveInfinity;
            order.Add(n);
        }
        order.Sort(ComparePriority);
        ore = 0; phase = "count";
        return;
    }
    if (phase == "count")
    {
        if (ore == order.Count) { if (k > 0 || capacityLimited) { phase = "on"; i = 0; k = 0; } else Fail("No usable ore", false); return; }
        bool allFull = true;
        for (int n = 0; n < refs.Count; n++)
        {
            if (!Valid(refs[n])) { Fail("Missing refinery", true); return; }
            if (!refs[n].InputInventory.IsFull) allFull = false;
        }
        if (allFull) { capacityLimited = true; phase = "on"; i = 0; k = 0; return; }
        int selected = order[ore];
        decimal total = 0;
        for (int n = 0; n < cargo.Count; n++)
        {
            if (!Valid(cargo[n])) { Fail("Missing cargo", true); return; }
            total += (decimal)cargo[n].GetInventory(0).GetItemAmount(ores[selected]);
        }
        eligible = 0; firstEligible = -1;
        for (int n = 0; n < refs.Count; n++)
        {
            allocations[n] = 0;
            if (!accepts[n].Contains(ores[selected])) continue;
            if (firstEligible < 0) firstEligible = n;
            eligible++;
        }
        if (eligible == 0 || total <= 0) { ore++; return; }
        supply = total;
        capacity = Math.Min(Math.Ceiling(Math.Floor(supply) / eligible), Math.Floor((decimal)long.MaxValue / 1000000));
        i = 0; probing = false; phase = "capacity"; return;
    }
    if (phase == "capacity")
    {
        int selected = order[ore];
        if (supply < 1)
        {
            if (!Valid(refs[firstEligible])) { Fail("Missing refinery", true); return; }
            capacity = refs[firstEligible].InputInventory.CanItemsBeAdded((VRage.MyFixedPoint)supply, ores[selected]) ? supply : 0;
            if (capacity == 0) { capacityLimited = true; ore++; phase = "count"; return; }
            phase = "allocate";
            return;
        }
        while (i < refs.Count && capacity > 0)
        {
            if (Runtime.CurrentInstructionCount >= Runtime.MaxInstructionCount / 2) return;
            if (!accepts[i].Contains(ores[selected])) { i++; continue; }
            if (!Valid(refs[i])) { Fail("Missing refinery", true); return; }
            var inv = refs[i].InputInventory;
            if (!probing)
            {
                if (inv.CanItemsBeAdded((VRage.MyFixedPoint)capacity, ores[selected])) { i++; continue; }
                if (!inv.CanItemsBeAdded((VRage.MyFixedPoint)1, ores[selected])) { capacity = 0; break; }
                probeLow = 1; probeHigh = capacity - 1; probing = true;
            }
            if (probeLow < probeHigh)
            {
                decimal middle = Math.Floor((probeLow + probeHigh + 1) / 2);
                if (inv.CanItemsBeAdded((VRage.MyFixedPoint)middle, ores[selected])) probeLow = middle;
                else probeHigh = middle - 1;
            }
            else { capacity = probeLow; probing = false; i++; }
        }
        if (capacity * eligible < Math.Floor(supply)) capacityLimited = true;
        if (capacity == 0) { ore++; phase = "count"; return; }
        phase = "allocate";
        return;
    }
    if (phase == "allocate")
    {
        if (supply < 1) allocations[firstEligible] = capacity;
        else
        {
            decimal total = Math.Min(Math.Floor(supply), capacity * eligible);
            decimal share = Math.Floor(total / eligible);
            decimal extra = total - share * eligible;
            for (int n = 0; n < refs.Count; n++)
            {
                if (!accepts[n].Contains(ores[order[ore]])) continue;
                allocations[n] = share;
                if (extra > 0) { allocations[n]++; extra--; }
            }
        }
        i = 0; j = 0; remaining = allocations[0]; phase = "fill";
        return;
    }
    if (phase == "fill")
    {
        int selected = order[ore];
        while (i < refs.Count)
        {
            if (remaining <= 0)
            {
                i++; j = 0;
                if (i < refs.Count) remaining = allocations[i];
                continue;
            }
            if (!Valid(refs[i]) || j < cargo.Count && !Valid(cargo[j])) { Fail("Missing transfer block", true); return; }
            var dst = refs[i].InputInventory;
            if (dst.IsFull) { capacityLimited = true; remaining = 0; continue; }
            if (j == cargo.Count)
            {
                for (int n = 0; n < cargo.Count; n++)
                {
                    if (!Valid(cargo[n])) { Fail("Missing cargo", true); return; }
                    if (cargo[n].GetInventory(0).GetItemAmount(ores[selected]) > 0)
                    {
                        Fail("Ore transfer blocked: " + ores[selected].SubtypeId, false);
                        return;
                    }
                }
                ore++; i = 0; phase = "count"; return;
            }
            var src = cargo[j].GetInventory(0);
            items.Clear(); src.GetItems(items, x => x.Type == ores[selected]);
            if (items.Count == 0) { j++; continue; }
            decimal amount = Math.Min(remaining, (decimal)items[0].Amount);
            var before = src.GetItemAmount(ores[selected]);
            src.TransferItemTo(dst, items[0], (VRage.MyFixedPoint)amount);
            decimal moved = (decimal)(before - src.GetItemAmount(ores[selected]));
            if (moved > 0)
            {
                remaining -= moved;
                k++;
                if (moved < amount) { capacityLimited = true; remaining = 0; }
            }
            else j++;
            return;
        }
        ore++; i = 0; phase = "count";
    }
}


private bool PositiveNumber(string text, out double value)
{
    return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0 && !double.IsInfinity(value);
}

private double ReadSpeed(IMyRefinery refinery)
{
    var config = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    if (!config.TryParse(refinery.CustomData)) return double.NaN;
    if (!config.ContainsKey("RefineryOrganizer", "Speed")) return 1;
    double speed;
    return PositiveNumber(config.Get("RefineryOrganizer", "Speed").ToString(), out speed) ? speed / 100 : double.NaN;
}

private double RecipeSeconds(string subtype)
{
    switch (subtype)
    {
        case "Stone": return 0.01;
        case "Scrap": return 0.04;
        case "Iron": return 0.05;
        case "Gold": return 0.4;
        case "Magnesium": return 0.5;
        case "Silicon": return 0.6;
        case "Nickel": return 0.66;
        case "Silver": return 1;
        case "Cobalt": return 3;
        case "Platinum": return 3;
        case "Uranium": return 4;
        default: return double.NaN;
    }
}

private bool LcdValid()
{
    return Valid(lcd) && lcd.CustomName == lcdName && lcd.BlockDefinition.SubtypeId == "LargeLCDPanel";
}

private void BeginReport()
{
    refillActive = false;
    if (lcdName.Length == 0) return;
    if (!LcdValid()) { lcdWarning = "LCD missing or unavailable: " + lcdName; return; }
    reportNext = phase;
    phase = "report";
    reportIndex = 0;
    reportIncomplete = false;
    reportTotal = 0;
    reportOre.Clear(); reportSpeed.Clear(); reportText.Clear();
    reportText.AppendLine("REFINERY STATUS");
    reportText.AppendLine();
    reportText.AppendLine(ReportRow("Ore", "Amount", "ETA"));
    reportText.AppendLine("----------------------------------");
}

private void FinishReport()
{
    phase = reportNext;
    if (phase == "stopped") Me.Enabled = false;
}

private string Duration(double seconds)
{
    if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "Unknown";
    if (seconds == 0) return "0m";
    if (seconds < 60) return "<1m";
    if (seconds < 3600) return Math.Ceiling(seconds / 60).ToString("0") + "m";
    double minutes = Math.Ceiling(seconds / 60);
    if (minutes >= 1440) return Math.Floor(minutes / 1440).ToString("0") + "d " + Math.Floor(minutes % 1440 / 60).ToString("0") + "h";
    return Math.Floor(minutes / 60).ToString("0") + "h " + (minutes % 60).ToString("00") + "m";
}

private void ReportStep()
{
    if (!LcdValid()) { lcdWarning = "LCD missing or unavailable: " + lcdName; FinishReport(); return; }
    if (reportNext == "idle") elapsedTicks += Math.Max(0L, Runtime.TimeSinceLastRun.Ticks);
    int inventoryCount = refs.Count + cargo.Count;
    if (reportIndex < inventoryCount)
    {
        int n = reportIndex++;
        IMyTerminalBlock block = n < refs.Count ? (IMyTerminalBlock)refs[n] : cargo[n - refs.Count];
        if (!Valid(block)) { reportIncomplete = true; return; }
        var inv = n < refs.Count ? refs[n].InputInventory : cargo[n - refs.Count].GetInventory(0);
        items.Clear(); inv.GetItems(items, x => x.Type.TypeId == "MyObjectBuilder_Ore");
        foreach (var item in items)
        {
            decimal amount;
            reportOre.TryGetValue(item.Type, out amount);
            reportOre[item.Type] = amount + (decimal)item.Amount;
        }
        if (n < refs.Count && n < accepts.Count && n < refinerySpeeds.Count)
        {
            foreach (var type in accepts[n])
            {
                double speed;
                reportSpeed.TryGetValue(type, out speed);
                reportSpeed[type] = speed + refinerySpeeds[n];
            }
        }
        return;
    }
    while (reportIndex - inventoryCount < ores.Count)
    {
        if (Runtime.CurrentInstructionCount >= Runtime.MaxInstructionCount / 2) return;
        int n = reportIndex++ - inventoryCount;
        if (!enabledOres[n]) continue;
        decimal amount;
        reportOre.TryGetValue(ores[n], out amount);
        if (amount <= 0) continue;
        double speed;
        reportSpeed.TryGetValue(ores[n], out speed);
        double seconds = (double)amount * RecipeSeconds(ores[n].SubtypeId) / (speed * worldSpeed);
        string eta = speed == 0 ? "N/A" : Duration(seconds);
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) reportIncomplete = true;
        else reportTotal += seconds;
        reportText.AppendLine(ReportRow(ores[n].SubtypeId, ReportMass(amount), eta));
    }
    reportText.AppendLine("----------------------------------");
    reportText.AppendLine();
    reportText.AppendLine(ReportRow("Total ETA", "", reportIncomplete ? "Unknown" : Duration(reportTotal)));
    if (reportIncomplete && reportTotal > 0) reportText.AppendLine(ReportRow("Known ETA", "", Duration(reportTotal)));
    reportText.AppendLine();
    if (failures > 0) { reportText.AppendLine("REFILL FAILED"); AppendReportStatus(message); }
    else reportText.AppendLine(capacityLimited ? "Capacity limited" : "Refill complete");
    lcd.ContentType = VRage.Game.GUI.TextPanel.ContentType.TEXT_AND_IMAGE;
    lcd.Font = "Monospace";
    lcd.Alignment = VRage.Game.GUI.TextPanel.TextAlignment.LEFT;
    lcd.TextPadding = 2;
    var size = lcd.MeasureStringInPixels(reportText, "Monospace", 1);
    var surface = lcd.SurfaceSize;
    lcd.FontSize = Math.Max(0.1f, Math.Min(1f, Math.Min(surface.X * 0.95f / Math.Max(1f, size.X), surface.Y * 0.95f / Math.Max(1f, size.Y))));
    lcdWarning = lcd.WriteText(reportText, false) ? "" : "LCD write unavailable";
    FinishReport();
}
private string ReportRow(string name, string amount, string eta)
{
    if (name.Length > 11) name = name.Substring(0, 10) + "~";
    return name.PadRight(11) + "  " + amount.PadLeft(10) + "  " + eta.PadLeft(9);
}

private string ReportMass(decimal amount)
{
    if (amount >= 1000000000) return (amount / 1000000000).ToString("0.##") + " Mt";
    if (amount >= 10000000) return (amount / 1000000).ToString("0.##") + " kt";
    if (amount >= 1000) return (amount / 1000).ToString("0.##") + " t";
    if (amount < 0.01m) return "<0.01 kg";
    return amount.ToString("0.##") + " kg";
}

private void AppendReportStatus(string status)
{
    while (status.Length > 34)
    {
        int split = status.LastIndexOf(' ', 34);
        if (split <= 0) split = 34;
        reportText.AppendLine(status.Substring(0, split));
        status = status.Substring(split).TrimStart();
    }
    if (status.Length > 0) reportText.AppendLine(status);
}
