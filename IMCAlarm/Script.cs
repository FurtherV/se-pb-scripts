const string Version = "1.0.0";

// IMCAlarm
// reload  Reload CustomData and rediscover blocks.
// status  Report alarm state.

const string Section = "IMCAlarm";
const int ChecksPerRun = 24;
const int RefreshUpdates = 10;
const int LogLimit = 12;

readonly MyIni settings = new MyIni();
readonly List<IMyTerminalBlock> blocks = new List<IMyTerminalBlock>();
readonly HashSet<MyDefinitionId> turretDefinitions = new HashSet<MyDefinitionId>();
readonly Dictionary<string, int> weaponMap = new Dictionary<string, int>();
List<WeaponPart> parts = new List<WeaponPart>();
List<WeaponPart> refreshedParts = new List<WeaponPart>();
readonly Queue<string> events = new Queue<string>();
readonly StringBuilder display = new StringBuilder();

Func<IMyTerminalBlock, int, MyDetectedEntityInfo> getTarget;
IMyTimerBlock detectedTimer, clearedTimer;
IMyTextPanel lcd;
string detectedName, clearedName, lcdName;
string fault = "", outputFault = "";
bool initialized, configured, discovered, hostile;
int cursor, turretCount;
double clock;
int updatesSinceRefresh;

class WeaponPart
{
    public IMyTerminalBlock Block;
    public int Id;
}

public Program()
{
    Runtime.UpdateFrequency = UpdateFrequency.Update100;
}

public void Save()
{
    if (!initialized) return;
    Storage = hostile ? "detected" : "clear";
}

public void Main(string argument, UpdateType source)
{
    Echo("IMCAlarm v" + Version);
    clock += Runtime.TimeSinceLastRun.TotalSeconds;
    bool scheduled = (source & UpdateType.Update100) != 0;
    bool reload = argument.Trim().Equals("reload", StringComparison.OrdinalIgnoreCase);
    if (!initialized)
    {
        hostile = Storage == "detected";
        Reload(true);
        initialized = true;
    }
    else if (reload) Reload(true);
    else if (scheduled && ++updatesSinceRefresh >= RefreshUpdates) Reload(false);
    if (scheduled && configured && discovered) Scan();
    Report();
}

bool Local(IMyTerminalBlock block)
{
    return block != null && !block.Closed && block.CubeGrid == Me.CubeGrid;
}

void Reload(bool manual)
{
    updatesSinceRefresh = 0;
    if (!settings.TryParse(Me.CustomData))
    {
        configured = false;
        discovered = false;
        cursor = 0;
        SetFault("Invalid CustomData. Correct it or run reload.");
        return;
    }
    string nextDetected = settings.Get(Section, "EnemyDetected").ToString("").Trim();
    string nextCleared = settings.Get(Section, "EnemyNoLongerDetected").ToString("").Trim();
    string nextLcd = settings.Get(Section, "LCD").ToString("").Trim();
    bool changed = !configured || detectedName != nextDetected || clearedName != nextCleared || lcdName != nextLcd;
    detectedName = nextDetected;
    clearedName = nextCleared;
    lcdName = nextLcd;
    if (!settings.ContainsKey(Section, "EnemyDetected") || !settings.ContainsKey(Section, "EnemyNoLongerDetected") ||
        !settings.ContainsKey(Section, "LCD"))
    {
        settings.Set(Section, "EnemyDetected", detectedName);
        settings.Set(Section, "EnemyNoLongerDetected", clearedName);
        settings.Set(Section, "LCD", lcdName);
        Me.CustomData = settings.ToString();
    }
    configured = true;
    if (manual || changed) Log("Configuration loaded");
    Discover();
}
T FindBlock<T>(string name) where T : class, IMyTerminalBlock
{
    if (name.Length == 0) return null;
    T match = null;
    foreach (var block in blocks)
    {
        var candidate = block as T;
        if (candidate == null || candidate.CustomName != name) continue;
        if (match != null) return null;
        match = candidate;
    }
    return match;
}

void Discover()
{
    discovered = false;
    try
    {
        blocks.Clear();
        GridTerminalSystem.GetBlocksOfType(blocks, Local);
        detectedTimer = FindBlock<IMyTimerBlock>(detectedName);
        clearedTimer = FindBlock<IMyTimerBlock>(clearedName);
        var nextLcd = FindBlock<IMyTextPanel>(lcdName);
        if (lcd != nextLcd) lastDisplay = "";
        lcd = nextLcd;
        outputFault = "";
        if (detectedName.Length > 0 && detectedTimer == null) outputFault += "Detected timer missing/ambiguous\n";
        if (clearedName.Length > 0 && clearedTimer == null) outputFault += "Clear timer missing/ambiguous\n";
        if (lcdName.Length > 0 && lcd == null) outputFault += "LCD missing/ambiguous\n";
        if (Local(lcd)) lcd.ContentType = VRage.Game.GUI.TextPanel.ContentType.TEXT_AND_IMAGE;

        var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
        var api = property == null ? null : property.GetValue(Me);
        if (api == null)
        {
            cursor = 0;
            SetFault("Waiting for WeaponCore API");
            return;
        }
        var getTurrets = (Action<ICollection<MyDefinitionId>>)api["GetCoreTurrets"];
        var hasWeapon = (Func<IMyTerminalBlock, bool>)api["HasCoreWeapon"];
        var getMap = (Func<IMyTerminalBlock, IDictionary<string, int>, bool>)api["GetBlockWeaponMap"];
        getTarget = (Func<IMyTerminalBlock, int, MyDetectedEntityInfo>)api["GetWeaponTarget"];
        turretDefinitions.Clear();
        getTurrets(turretDefinitions);
        refreshedParts.Clear();
        turretCount = 0;
        foreach (var block in blocks)
        {
            if (!turretDefinitions.Contains(block.BlockDefinition)) continue;
            weaponMap.Clear();
            if (!hasWeapon(block) || !getMap(block, weaponMap) || weaponMap.Count == 0)
            {
                cursor = 0;
                SetFault("Waiting for weapon map: " + block.CustomName);
                return;
            }
            turretCount++;
            foreach (int id in weaponMap.Values)
                refreshedParts.Add(new WeaponPart { Block = block, Id = id });
        }
        // Preserve an unfinished sweep if its already checked prefix still matches.
        if (cursor > refreshedParts.Count) cursor = 0;
        for (int i = 0; i < cursor; i++)
        {
            if (parts[i].Block != refreshedParts[i].Block || parts[i].Id != refreshedParts[i].Id)
            {
                cursor = 0;
                break;
            }
        }
        var previousParts = parts;
        parts = refreshedParts;
        refreshedParts = previousParts;
        discovered = true;
        if (fault.Length > 0) Log("Monitoring restored");
        fault = "";
    }
    catch (Exception e)
    {
        cursor = 0;
        SetFault("Discovery: " + e.Message);
    }
}

void Scan()
{
    try
    {
        int checks = 0;
        while (cursor < parts.Count && checks < ChecksPerRun)
        {
            var part = parts[cursor++];
            checks++;
            if (!Local(part.Block) || !part.Block.IsWorking) continue;
            var target = getTarget(part.Block, part.Id);
            if (target.IsEmpty() || target.Relationship != MyRelationsBetweenPlayerAndBlock.Enemies) continue;
            // One hostile contact proves the alarm condition immediately.
            cursor = 0;
            SetHostile(true, target.Name);
            return;
        }
        if (cursor >= parts.Count)
        {
            cursor = 0;
            SetHostile(false, "");
        }
    }
    catch (Exception e)
    {
        discovered = false;
        cursor = 0;

        SetFault("Target scan: " + e.Message);
    }
}

void SetHostile(bool value, string target)
{
    if (hostile == value) return;
    hostile = value;
    Save();
    Log(value ? "Enemy detected: " + target : "Enemy no longer detected");
    string name = value ? detectedName : clearedName;
    var timer = value ? detectedTimer : clearedTimer;
    if (name.Length == 0) return;
    if (!Local(timer) || !timer.IsWorking || timer.CustomName != name)
    {
        Log("Timer unavailable: " + name);
        return;
    }
    try
    {
        timer.Trigger();
        Log("Triggered: " + name);
    }
    catch (Exception e)
    {
        Log("Timer failed: " + e.Message);
    }
}

void SetFault(string message)
{
    if (fault != message) Log(message);
    fault = message;
}

void Log(string message)
{
    events.Enqueue(TimeSpan.FromSeconds(clock).ToString(@"hh\:mm\:ss") + " " + message);
    while (events.Count > LogLimit) events.Dequeue();
}

void Report()
{
    string state = !configured || !discovered ? "Monitoring unavailable" : hostile ? "Enemy detected" : "Clear";
    Echo("IMCAlarm | " + state);
    Echo("Turrets: " + turretCount + " | Weapons: " + parts.Count);
    if (fault.Length > 0) Echo(fault);
    if (outputFault.Length > 0) Echo(outputFault);
    if (events.Count > 0)
    {
        string latest = "";
        foreach (string entry in events) latest = entry;
        Echo(latest);
    }
    Echo("Previous runtime: " + Runtime.LastRunTimeMs.ToString("F3") + " ms");
    Echo("Instructions: " + Runtime.CurrentInstructionCount + " / " + Runtime.MaxInstructionCount);
    if (!Local(lcd) || !lcd.IsWorking) return;
    display.Clear();
    display.AppendLine("IMCAlarm | " + state);
    display.AppendLine("Turrets: " + turretCount + " | Weapons: " + parts.Count);
    if (fault.Length > 0) display.AppendLine(fault);
    if (outputFault.Length > 0) display.Append(outputFault);
    display.AppendLine();
    foreach (string entry in events) display.AppendLine(entry);
    string text = display.ToString();
    if (text == lastDisplay) return;
    try
    {
        if (lcd.WriteText(text)) lastDisplay = text;
    }
    catch (Exception e) { Echo("LCD: " + e.Message); }
}

string lastDisplay = "";

