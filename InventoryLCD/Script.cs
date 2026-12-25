const string Version = "2.1.0";

private const string Defaults = "[InventoryLCD]\nLCDTag=[Inventory]\nInventoryTags=[Inventory]\nRefreshSeconds=2\nScrollSeconds=2\n";
private const string LcdDefaults = "[InventoryLCD]\nNextLCD=\nSortByAmount=true\n\n[Items]\nOre/Iron\nIngot/Iron\nComponent/SteelPlate=1000\n";
private class ItemRow
{
    public MyItemType Type;
    public string Label;
    public decimal Quota;
    public decimal SortValue;
    public string Wildcard;
}
private class Screen
{
    public IMyTextPanel Block;
    public string Name, Next = "", Error = "", ItemError = "", LastText;
    public Screen Link;
    public int Incoming, Offset, Rows;
    public int FitIndex, FitLabel, FitAmount, FitQuota, FitVersion = -1;
    public int FitColumns { get { return FitLabel + FitAmount + 2 + (FitQuota > 0 ? FitQuota + 2 : 0); } }
    public bool Invalid, Active;
    public bool SortByAmount = true;
    public double LastScroll;
    public List<ItemRow> Items = new List<ItemRow>();
    public readonly List<ItemRow> ConfigItems = new List<ItemRow>();
    public readonly List<Screen> Chain = new List<Screen>();
}
private List<IMyTerminalBlock> blocks;
private List<Screen> discovered;
private List<MyInventoryItem> items;
private Dictionary<string, Screen> names;
private HashSet<string> duplicates;
private HashSet<Screen> visited;
private HashSet<Screen> path;
private Dictionary<long, Screen> rootMap;
private Dictionary<long, Screen> nextRootMap;
private List<Screen> roots;
private List<Screen> newRoots;
private Dictionary<MyItemType, decimal> totals;
private Dictionary<MyItemType, decimal> counting;
private StringBuilder output;
private StringBuilder sample;
private StringBuilder pair;
private Dictionary<MyItemType, decimal>.Enumerator wildcardScan;
private List<ItemRow> expanded;
private HashSet<MyItemType> expandedTypes;
private int expandRoot, expandRow, wildcardStart;
private bool wildcardActive;
private string phase, message, tag, section;
private string[] lines, inventoryTags;
private Screen parsing, walking, building;
private int cursor, lineIndex, linkIndex, rootIndex, inventoryIndex, itemIndex, lcdIndex, chainIndex, rowIndex, startRow, capacity, measured;
private double now, nextWork, nextCycle, refresh, scroll;
private bool fast, initializing, cycleDrawn, anyActive;
private int totalsVersion, powerRoot, powerMember;
private Screen drawing;
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update10; }
private void Initialize()
{
    blocks = new List<IMyTerminalBlock>();
    discovered = new List<Screen>();
    items = new List<MyInventoryItem>();
    names = new Dictionary<string, Screen>();
    duplicates = new HashSet<string>();
    visited = new HashSet<Screen>();
    path = new HashSet<Screen>();
    rootMap = new Dictionary<long, Screen>();
    nextRootMap = new Dictionary<long, Screen>();
    roots = new List<Screen>();
    newRoots = new List<Screen>();
    totals = new Dictionary<MyItemType, decimal>();
    counting = new Dictionary<MyItemType, decimal>();
    expandedTypes = new HashSet<MyItemType>();
    output = new StringBuilder();
    sample = new StringBuilder("M");
    pair = new StringBuilder("MM");
    phase = "init";
    message = "";
    tag = "[Inventory]";
    section = "";
    refresh = scroll = 2;
    initializing = true;
}
private bool Enough() { return Runtime.CurrentInstructionCount < Runtime.MaxInstructionCount / 3; }
private bool Valid(IMyTerminalBlock b) { return b != null && b.CubeGrid == Me.CubeGrid && GridTerminalSystem.CanAccess(b); }
private bool InventorySelected(IMyTerminalBlock b)
{
    if (b.InventoryCount == 0) return false;
    string name = b.CustomName;
    foreach (string inventoryTag in inventoryTags)
        if (name.Contains(inventoryTag)) return true;
    return false;
}
private bool Selected(Screen p) { return Valid(p.Block) && p.Block.CustomName == p.Name && p.Name.Contains(tag); }
private bool Positive(string s, out double n)
{
    return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out n) && n > 0 && !double.IsInfinity(n) && !double.IsNaN(n);
}
public void Main(string argument, UpdateType updateSource)
{
    Echo("InventoryLCD v" + Version);
    if (phase == null) Initialize();
    now += Math.Max(0, Runtime.TimeSinceLastRun.TotalSeconds);
    bool config = string.Equals(argument, "config", StringComparison.OrdinalIgnoreCase);
    if (config || string.Equals(argument, "reset", StringComparison.OrdinalIgnoreCase) || string.Equals(argument, "fast", StringComparison.OrdinalIgnoreCase))
    {
        if (config)
        {
            var ini = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
            if (!ini.TryParse(Me.CustomData)) { Status("Invalid PB INI; CustomData unchanged"); return; }
            ini.Set("InventoryLCD", "LCDTag", "[Inventory]");
            ini.Set("InventoryLCD", "InventoryTags", "[Inventory]");
            ini.Set("InventoryLCD", "RefreshSeconds", 2);
            ini.Set("InventoryLCD", "ScrollSeconds", 2);
            Me.CustomData = ini.ToString();
        }
        fast = string.Equals(argument, "fast", StringComparison.OrdinalIgnoreCase);
        Runtime.UpdateFrequency = UpdateFrequency.Update10;
        phase = "init"; initializing = true; drawing = null; roots.Clear(); rootMap.Clear(); nextRootMap.Clear(); measured = 0;
        Status("Initialization scheduled" + (fast ? " (FAST)" : "")); return;
    }
    if (phase == "off")
    {
        if (now >= nextCycle) Begin();
        Status("No active LCD chains; waiting for rediscovery"); return;
    }
    if ((phase == "count" || phase == "aggregate" || phase == "expand" || phase == "idle") && !CheckPower()) return;
    if (phase == "init") Begin();
    else if (phase == "parse") ParseScreens();
    else if (phase == "link") LinkScreens();
    else if (phase == "chains") BuildChains();
    else if (phase == "audit") PublishScreens();
    else if (phase == "aggregate") Aggregate();
    else if (phase == "expand") ExpandRows();
    else if (phase == "count" && (fast || now >= nextWork)) { nextWork = now + 1; ReadInventory(); }
    else if (phase == "idle" && cycleDrawn && now >= nextCycle) Begin();
    if (Enough() && (phase == "count" || phase == "aggregate" || phase == "idle")) Draw();
    Status(phase + (fast ? " FAST" : "") + " | blocks " + cursor + "/" + blocks.Count + " | displays " + roots.Count + (message.Length == 0 ? "" : "\n" + message));
}
private void Status(string s)
{
    Echo("InventoryLCD: " + s);
    Echo("Last run: " + Runtime.LastRunTimeMs.ToString("0.000") + " ms");
    Echo("Instructions: " + Runtime.CurrentInstructionCount + "/" + Runtime.MaxInstructionCount);
}
private bool CheckPower()
{
    int steps = 0;
    while (powerRoot < roots.Count && Enough() && steps++ < 64)
    {
        var root = roots[powerRoot];
        if (powerMember == 0) root.Active = !root.Invalid && root.Chain.Count > 0;
        if (root.Active && powerMember < root.Chain.Count)
        {
            var p = root.Chain[powerMember++];
            root.Active = Selected(p) && p.Block.Enabled && p.Block.IsWorking;
            if (root.Active && powerMember < root.Chain.Count) continue;
        }
        anyActive |= root.Active; powerRoot++; powerMember = 0;
    }
    if (powerRoot < roots.Count) { Status("Checking LCD chain power"); return false; }
    powerRoot = powerMember = 0;
    bool active = anyActive; anyActive = false;
    if (active) { Runtime.UpdateFrequency = UpdateFrequency.Update10; return true; }
    Runtime.UpdateFrequency = UpdateFrequency.Update100;
    drawing = null; phase = "off"; nextCycle = now + refresh;
    Status("No active LCD chains; waiting for rediscovery"); return false;
}
private void Begin()
{
    if (string.IsNullOrWhiteSpace(Me.CustomData)) Me.CustomData = Defaults;
    var ini = new VRage.Game.ModAPI.Ingame.Utilities.MyIni();
    message = "";
    if (!ini.TryParse(Me.CustomData)) { Stop("Invalid PB INI"); return; }
    string nextTag = ini.Get("InventoryLCD", "LCDTag").ToString("[Inventory]");
    if (string.IsNullOrWhiteSpace(nextTag) || !Positive(ini.Get("InventoryLCD", "RefreshSeconds").ToString("2"), out refresh) || !Positive(ini.Get("InventoryLCD", "ScrollSeconds").ToString("2"), out scroll))
    { Stop("Invalid PB settings"); return; }
    string[] nextInventoryTags = ini.Get("InventoryLCD", "InventoryTags").ToString("[Inventory]").Split(',');
    for (int i = 0; i < nextInventoryTags.Length; i++)
    {
        nextInventoryTags[i] = nextInventoryTags[i].Trim();
        if (nextInventoryTags[i].Length == 0) { Stop("InventoryTags must contain nonempty comma-separated tags"); return; }
    }
    tag = nextTag;
    inventoryTags = nextInventoryTags;
    if (!ini.ContainsKey("InventoryLCD", "InventoryTags"))
    {
        ini.Set("InventoryLCD", "InventoryTags", "[Inventory]");
        Me.CustomData = ini.ToString();
    }
    GridTerminalSystem.GetBlocksOfType<IMyTerminalBlock>(blocks, b => b.CubeGrid == Me.CubeGrid &&
        ((b is IMyTextPanel && b.CustomName.Contains(tag)) || InventorySelected(b)));
    discovered.Clear(); names.Clear(); duplicates.Clear(); newRoots.Clear(); nextRootMap.Clear(); counting.Clear(); items.Clear();
    cursor = linkIndex = rootIndex = inventoryIndex = itemIndex = powerRoot = powerMember = 0; anyActive = false;
    parsing = walking = building = null; lines = null;
    phase = "parse";
}
private void Stop(string reason) { phase = "error"; message = reason; fast = false; }
private void ParseScreens()
{
    int steps = 0;
    while (Enough() && steps++ < 64)
    {
        if (parsing == null)
        {
            if (cursor == blocks.Count) { phase = "link"; return; }
            var b = blocks[cursor++] as IMyTextPanel;
            if (b == null || !Valid(b) || !b.CustomName.Contains(tag)) continue;
            parsing = new Screen(); parsing.Block = b; parsing.Name = b.CustomName;
            discovered.Add(parsing);
            if (names.ContainsKey(parsing.Name)) duplicates.Add(parsing.Name); else names.Add(parsing.Name, parsing);
            if (string.IsNullOrWhiteSpace(b.CustomData)) b.CustomData = LcdDefaults;
            lines = b.CustomData.Split('\n'); lineIndex = 0; section = "";
        }
        if (lineIndex == lines.Length) { parsing = null; lines = null; continue; }
        string line = lines[lineIndex++].Trim();
        if (line.Length == 0 || line.StartsWith(";")) continue;
        if (line.StartsWith("[")) { section = line; continue; }
        if (section == "[InventoryLCD]")
        {
            int equals = line.IndexOf('=');
            if (equals >= 0)
            {
                string key = line.Substring(0, equals).Trim();
                string value = line.Substring(equals + 1).Trim();
                if (key == "NextLCD") parsing.Next = value;
                else if (key == "SortByAmount" && !bool.TryParse(value, out parsing.SortByAmount))
                    parsing.ItemError = "SortByAmount must be true or false";
            }
        }
        if (section != "[Items]") continue;
        int eq = line.IndexOf('='); string id = (eq < 0 ? line : line.Substring(0, eq)).Trim();
        decimal quota = 0;
        if (eq >= 0 && (!decimal.TryParse(line.Substring(eq + 1).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out quota) || quota <= 0))
    { parsing.ItemError = "Invalid quota"; continue; }
        int slash = id.IndexOf('/');
        if (slash <= 0 || slash == id.Length - 1 || id.IndexOf('/', slash + 1) >= 0) { parsing.ItemError = "Invalid item identifier"; continue; }
        try
        {
            var row = new ItemRow(); row.Label = id.Substring(slash + 1); row.Quota = quota;
            if (id.Substring(slash + 1) == "*")
            {
                row.Wildcard = "MyObjectBuilder_" + id.Substring(0, slash);
                row.Type = MyItemType.Parse(row.Wildcard + "/_");
            }
            else
            {
                if (id.IndexOf('*') >= 0) { parsing.ItemError = "Use Category/* for wildcards"; continue; }
                row.Type = MyItemType.Parse("MyObjectBuilder_" + id);
            }
            parsing.ConfigItems.Add(row);
        }
        catch { parsing.ItemError = "Invalid item identifier: " + id; }
    }
}
private void LinkScreens()
{
    while (linkIndex < discovered.Count && Enough())
    {
        var p = discovered[linkIndex++];
        if (duplicates.Contains(p.Name)) p.Error = "Duplicate LCD name";
        if (p.Next.Length == 0) continue;
        Screen target;
        if (duplicates.Contains(p.Next) || !names.TryGetValue(p.Next, out target)) { p.Error = "Missing/ambiguous NextLCD"; continue; }
        p.Link = target; target.Incoming++;
    }
    if (linkIndex == discovered.Count) { phase = "chains"; visited.Clear(); }
}
private void BuildChains()
{
    int steps = 0;
    while (Enough() && steps++ < 64)
    {
        if (building == null)
        {
            if (rootIndex == discovered.Count)
            {
                phase = "audit"; cursor = 0; return;
            }
            var candidate = discovered[rootIndex++];
            if (candidate.Incoming != 0) continue;
            building = candidate; walking = candidate; newRoots.Add(candidate); building.LastScroll = now;
            path.Clear();
            Screen old;
            if (rootMap.TryGetValue(candidate.Block.EntityId, out old)) { candidate.Offset = old.Offset; candidate.LastScroll = old.LastScroll; candidate.Items = old.Items; }
            nextRootMap[candidate.Block.EntityId] = candidate;
            if (candidate.ItemError.Length > 0) { candidate.Invalid = true; candidate.Error = candidate.ItemError; }
        }
        if (walking == null)
        {
            if (building.Invalid) message = "Invalid LCD chain: " + building.Name + " (" + building.Error + ")";
            building = null; continue;
        }
        if (!path.Add(walking)) { building.Invalid = true; building.Error = "Loop"; walking = null; continue; }
        building.Chain.Add(walking); visited.Add(walking);
        if (walking.Error.Length > 0 || walking.Incoming > 1)
        { building.Invalid = true; building.Error = walking.Incoming > 1 ? "Shared follower" : walking.Error; }
        walking = walking.Link;
    }
}
private void PublishScreens()
{
    int steps = 0;
    while (cursor < discovered.Count && Enough() && steps++ < 64)
        if (!visited.Contains(discovered[cursor++])) message = "LCD cycle/shared follower detected";
    if (cursor != discovered.Count) return;
    var previous = roots; roots = newRoots; newRoots = previous; newRoots.Clear();
    var previousMap = rootMap; rootMap = nextRootMap; nextRootMap = previousMap;
    drawing = null; lcdIndex = chainIndex = measured = 0;
    cursor = inventoryIndex = 0; nextWork = initializing ? now : now + 1; initializing = false; phase = "count";
}
private void ReadInventory()
{
    int steps = 0;
    while (cursor < blocks.Count && Enough() && steps++ < 128)
    {
        var b = blocks[cursor];
        if (!Valid(b) || !InventorySelected(b) || inventoryIndex >= b.InventoryCount) { cursor++; inventoryIndex = 0; continue; }
        var inv = b.GetInventory(inventoryIndex++);
        if (inv == null || inv.ItemCount == 0) continue;
        items.Clear(); inv.GetItems(items); itemIndex = 0; phase = "aggregate"; return;
    }
    if (cursor != blocks.Count) return;
    var old = totals; totals = counting; counting = old; counting.Clear();
    totalsVersion++;
    phase = "expand"; expandRoot = expandRow = 0; expanded = null; wildcardActive = false; cycleDrawn = false;
    drawing = null; lcdIndex = chainIndex = measured = 0;
}
private void ExpandRows()
{
    int steps = 0;
    while (expandRoot < roots.Count && Enough() && steps++ < 64)
    {
        var root = roots[expandRoot];
        if (!root.Active) { expandRoot++; expandRow = 0; expanded = null; wildcardActive = false; continue; }
        if (expanded == null)
        {
            expanded = new List<ItemRow>();
            expandedTypes.Clear();
        }
        if (expandRow == root.ConfigItems.Count)
        {
            root.Items = expanded; expanded = null; root.FitVersion = -1;
            drawing = null; lcdIndex = chainIndex = measured = 0;
            expandRoot++; expandRow = 0; continue;
        }
        var config = root.ConfigItems[expandRow];
        if (config.Wildcard == null)
        {
            decimal amount;
            totals.TryGetValue(config.Type, out amount);
            InsertRow(root, config, amount); expandRow++; continue;
        }
        if (!wildcardActive)
        {
            wildcardScan = totals.GetEnumerator(); wildcardActive = true; wildcardStart = expanded.Count;
        }
        if (!wildcardScan.MoveNext())
        {
            wildcardScan.Dispose(); wildcardActive = false; expandRow++; continue;
        }
        var item = wildcardScan.Current;
        if (item.Key.TypeId != config.Wildcard) continue;
        var row = new ItemRow(); row.Type = item.Key; row.Label = item.Key.SubtypeId; row.Quota = config.Quota;
        InsertRow(root, row, item.Value);
    }
    if (expandRoot == roots.Count) phase = "idle";
}
private void InsertRow(Screen root, ItemRow row, decimal amount)
{
    if (!expandedTypes.Add(row.Type)) return;
    if (!root.SortByAmount && !wildcardActive)
    {
        expanded.Add(row);
        return;
    }
    row.SortValue = root.SortByAmount ? (row.Quota > 0 ? row.Quota : amount) : 0;
    int lo = root.SortByAmount ? 0 : wildcardStart, hi = expanded.Count;
    while (lo < hi)
    {
        int mid = lo + (hi - lo) / 2;
        var other = expanded[mid];
        if (other.SortValue > row.SortValue ||
            (other.SortValue == row.SortValue && string.CompareOrdinal(other.Label, row.Label) <= 0))
            lo = mid + 1;
        else
            hi = mid;
    }
    expanded.Insert(lo, row);
}
private void Aggregate()
{
    int steps = 0;
    while (itemIndex < items.Count && Enough() && steps++ < 128)
    {
        var item = items[itemIndex++]; decimal amount;
        counting.TryGetValue(item.Type, out amount); counting[item.Type] = amount + (decimal)item.Amount;
    }
    if (itemIndex == items.Count) { items.Clear(); phase = "count"; }
}
private string Amount(decimal n)
{
    if (n >= 1000000) return decimal.Floor(n / 1000000).ToString("0") + "M";
    if (n >= 1000) return decimal.Floor(n / 1000).ToString("0") + "k";
    return decimal.Floor(n).ToString("0");
}
private void AppendDisplayRow(Screen root, string label, string amount, string quota)
{
    output.Append(label).Append(' ', root.FitLabel - label.Length + 2)
        .Append(' ', root.FitAmount - amount.Length).Append(amount);
    if (root.FitQuota > 0)
        output.Append("  ").Append(' ', root.FitQuota - quota.Length).Append(quota);
    output.Append('\n');
}
private void Draw()
{
    if (roots.Count == 0) { CompleteDisplay(); return; }
    if (drawing != null && !roots[lcdIndex].Active)
    {
        drawing = null; chainIndex = measured = 0; lcdIndex++; return;
    }
    if (drawing == null)
    {
        if (lcdIndex >= roots.Count) { lcdIndex = 0; CompleteDisplay(); }
        var root = roots[lcdIndex];
        if (!root.Active) { lcdIndex++; chainIndex = measured = 0; return; }
        if (chainIndex == 0)
        {
            if (root.FitVersion != totalsVersion)
            {
                root.FitVersion = totalsVersion; root.FitIndex = 0;
                root.FitLabel = "Item".Length; root.FitAmount = "Amount".Length; root.FitQuota = 0;
            }
            int fitted = 0;
            while (root.FitIndex < root.Items.Count && Enough() && fitted++ < 64)
            {
                var row = root.Items[root.FitIndex++]; decimal amount; totals.TryGetValue(row.Type, out amount);
                root.FitLabel = Math.Max(root.FitLabel, row.Label.Length);
                root.FitAmount = Math.Max(root.FitAmount, Amount(amount).Length);
                if (row.Quota > 0) root.FitQuota = Math.Max(Math.Max(root.FitQuota, "Quota".Length), Amount(row.Quota).Length);
            }
            if (root.FitIndex < root.Items.Count) return;
            if (measured == 0) capacity = 0;
            int steps = 0;
            while (measured < root.Chain.Count && Enough() && steps++ < 8)
            {
                var p = root.Chain[measured++];
                if (!Selected(p)) { root.Invalid = true; message = "LCD changed; rediscovering next cycle"; measured = 0; return; }
                if (p.Block.Font != "Monospace") p.Block.Font = "Monospace";
                var cell = p.Block.MeasureStringInPixels(sample, "Monospace", 1);
                cell.X = p.Block.MeasureStringInPixels(pair, "Monospace", 1).X - cell.X;
                cell *= Math.Min(p.Block.TextureSize.X, p.Block.TextureSize.Y) / 512f;
                float usable = Math.Max(0, 1 - p.Block.TextPadding * 0.02f);
                float width = Math.Max(1, p.Block.SurfaceSize.X * usable - 2);
                float height = Math.Max(1, p.Block.SurfaceSize.Y * usable - 2);
                float size = Math.Min(1f, Math.Min(width / (Math.Max(1, cell.X) * root.FitColumns), height / (3 * Math.Max(1, cell.Y))));
                size = Math.Max(0.001f, (float)Math.Floor(size * 1000) / 1000);
                if (p.Block.FontSize != size) p.Block.FontSize = size;
                cell *= p.Block.FontSize;
                p.Rows = Math.Max(1, (int)(height / Math.Max(0.001f, cell.Y)) - 2);
                capacity += p.Rows;
            }
            if (measured < root.Chain.Count) return;
            measured = 0;
            int maximum = Math.Max(0, root.Items.Count - capacity);
            root.Offset = Math.Min(root.Offset, maximum);
            if (now - root.LastScroll >= scroll) { root.LastScroll = now; root.Offset = root.Offset >= maximum ? 0 : root.Offset + 1; }
            startRow = root.Offset;
        }
        drawing = root.Chain[chainIndex]; rowIndex = 0; output.Clear();
        AppendDisplayRow(root, "Item", "Amount", "Quota");
        output.Append('-', root.FitColumns).Append('\n');
    }
    var owner = roots[lcdIndex]; int rows = 0;
    while (rowIndex < drawing.Rows && startRow + rowIndex < owner.Items.Count && Enough() && rows++ < 32)
    {
        var row = owner.Items[startRow + rowIndex++]; decimal amount; totals.TryGetValue(row.Type, out amount);
        AppendDisplayRow(owner, row.Label, Amount(amount), row.Quota > 0 ? Amount(row.Quota) : "");
    }
    if (rowIndex < drawing.Rows && startRow + rowIndex < owner.Items.Count) return;
    if (Selected(drawing))
    {
        if (drawing.Block.Font != "Monospace") drawing.Block.Font = "Monospace";
        if (drawing.Block.ContentType != VRage.Game.GUI.TextPanel.ContentType.TEXT_AND_IMAGE)
            drawing.Block.ContentType = VRage.Game.GUI.TextPanel.ContentType.TEXT_AND_IMAGE;
        if (drawing.Block.Alignment != VRage.Game.GUI.TextPanel.TextAlignment.LEFT)
            drawing.Block.Alignment = VRage.Game.GUI.TextPanel.TextAlignment.LEFT;
        string value = output.ToString();
        if (drawing.LastText != value)
        {
            drawing.Block.WriteText(value);
            drawing.LastText = value;
        }
    }
    startRow += drawing.Rows; drawing = null; chainIndex++;
    if (chainIndex == owner.Chain.Count) { chainIndex = 0; lcdIndex++; }
}
private void CompleteDisplay()
{
    if (phase != "idle" || cycleDrawn) return;
    cycleDrawn = true; nextCycle = now + refresh; fast = false;
}

