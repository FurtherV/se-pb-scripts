const string Version = "1.3.1";

// IMCTorpedo
// launch auto safe  Wait for hostile focus or a positive hostile grid threat (also launch auto).
// launch auto unsafe  Launch on current heading and acquire in flight.
// launch <entityId>  Wait for the specified hostile grid and launch.
// abort  Cancel pending actions and release flight overrides.

bool initialized;
const string Section = "IMCTorpedo";
bool blindLaunch;
Vector3D heading;
string queued, state = "Idle", error = "", timer, tag, loss;
long id;
double before, after, elapsed, range;
bool lost;
double deadmanDelta, armSpeed;
Vector3D lastVelocity;
bool sampled, deadmanSpent;
IMyShipController controller;
Func<long,int,MyDetectedEntityInfo> focus;
Action<IMyTerminalBlock, IDictionary<MyDetectedEntityInfo,float>> threats;
Dictionary<MyDetectedEntityInfo,float> contacts = new Dictionary<MyDetectedEntityInfo,float>();
List<IMyTerminalBlock> blocks = new List<IMyTerminalBlock>();
List<IMyGyro> gyros = new List<IMyGyro>();
List<IMyThrust> engines = new List<IMyThrust>();
List<IMyFunctionalBlock> payload = new List<IMyFunctionalBlock>();
class Event
{
    public double Distance;
    public string Command;
}
List<Event> events = new List<Event>();
int next, cursor, firing;
int boomCount = -1;
public Program()
{
    Runtime.UpdateFrequency = UpdateFrequency.Once;
}

public void Main(string argument, UpdateType source)
{
    Echo(Section + " " + Version);
    Echo(Runtime.LastRunTimeMs.ToString("F3") + " ms");
    Echo(Runtime.CurrentInstructionCount + " / " + Runtime.MaxInstructionCount);
    elapsed += Runtime.TimeSinceLastRun.TotalSeconds;
    if ((source & ~(UpdateType.Once | UpdateType.Update1 | UpdateType.Update10 | UpdateType.Update100)) != 0)
    {
        if (queued != "abort") queued = argument.Trim();
        Runtime.UpdateFrequency |= UpdateFrequency.Once;
        return;
    }
    if (!initialized)
    {
        initialized = true;
        EnsureDefaults();
        var settings = new MyIni();
        if (settings.TryParse(Me.CustomData))
        {
            tag = settings.Get(Section, "PayloadTag").ToString("[IMCTorpedo]").Trim();
            if (tag.Length > 0)
            {
                GridTerminalSystem.GetBlocksOfType<IMyFunctionalBlock>(payload, b => Local(b) && IsPayload(b));
                boomCount = payload.Count;
            }
            else error = "Empty tag";
        }
    }
    string input = queued;
    queued = null;
    try
    {
        if (input == "abort") Stop("Aborted");
        else if (state == "Idle" && input != null) Start(input);
        else if (state == "Scanning") Scan();
        else if (state != "Idle") Tick();
    }
    catch (Exception ex) { Stop(ex.Message); }
    Runtime.UpdateFrequency = state == "Idle" ? UpdateFrequency.None :
        (lost && !Monitoring()) || state == "Acquire" ? UpdateFrequency.Update10 : UpdateFrequency.Update1;
    if (queued != null) Runtime.UpdateFrequency |= UpdateFrequency.Once;
    Echo(state + " " + id + " " + range.ToString("F1") + " m");
    if (lost) Echo("Waiting for target contact");
    else if (state == "Before" || state == "After")
    {
        double remaining = (state == "Before" ? before : after) - elapsed;
        if (remaining > 0) Echo((state == "Before" ? "Launch in " : "Guidance in ") + Math.Ceiling(remaining) + " s");
    }
    if (boomCount >= 0) Echo("Tagged boom blocks: " + boomCount);
    if (error.Length > 0) Echo(error);
}

bool Local(IMyTerminalBlock b)
{
    return b != null && !b.Closed && b.CubeGrid == Me.CubeGrid;
}

void Release()
{
    foreach (var g in gyros)
        if (Local(g)) g.GyroOverride = false;
    foreach (var t in engines)
        if (Local(t)) t.ThrustOverridePercentage = 0;
}

void Stop(string reason)
{
    Release();
    state = "Idle";
    error = reason;
    lost = false;
    id = 0;
    firing = 0;
}

double Number(MyIni ini, string section, string key, double fallback)
{
    double value = ini.Get(section,key).ToDouble(fallback);
    if (!(value >= 0 && value <= double.MaxValue)) throw new Exception(key);
    return value;
}

void EnsureDefaults()
{
    string data = Me.CustomData;
    var ini = new MyIni();
    if (!string.IsNullOrWhiteSpace(data) && !ini.TryParse(data))
    {
        error = "Invalid INI";
        return;
    }
    if (ini.ContainsSection(Section)) return;
    const string defaults = @"[IMCTorpedo]
; launch auto safe waits for a target before starting the delay.
; launch auto unsafe starts the delay even without a target.
; Seconds to wait before triggering the launch timer.
BeforeLaunchSeconds=0

; Exact timer name without quotes. Leave blank to skip Trigger Now.
LaunchTimer=

; Seconds after the timer step before steering and thrust begin.
AfterLaunchSeconds=0

; Include this tag in each warhead or Prototech Microwave Emitter name.
; Detonate fires tagged warheads and discharges tagged emitters on this grid.
PayloadTag=[IMCTorpedo]

; Zero disables the deadman switch. Set e.g. 30 for a 30 m/s vector change
; in one flight tick, including a stop or bounce. Uses the tagged payload.
DeadmanDeltaMps=0
; Minimum speed before the change, in m/s.
DeadmanArmMps=50

; Blank or wait releases controls until the same target returns.
; Optional command once per loss, e.g. trigger ""Lost Timer"" or run ""Flight PB"" stop.
OnTargetLost=wait

; Remove the leading semicolons from all three lines of each desired action.
; Use up to 32 numbered sections. Each fires once per launch at or below
; the distance in meters from this PB to the target center, largest range first.
; Quote block names containing spaces. Text after the PB name is passed as arguments.
; [Action 1]
; DistanceMeters=500
; Action=trigger ""Cluster Timer""

; [Action 2]
; DistanceMeters=100
; Action=detonate

; [Action 3]
; DistanceMeters=800
; Action=run ""Shield PB"" shields on
";
    int marker = data.StartsWith("---") ? 0 : data.IndexOf("\n---");
    if (marker > 0) marker++;
    if (marker < 0) marker = data.Length;
    Me.CustomData = data.Insert(marker, marker == 0 ? defaults : "\n" + defaults);
}

void Start(string input)
{
    id = 0;
    blindLaunch = input == "launch auto unsafe";
    if (!blindLaunch && input != "launch auto safe" && input != "launch auto" && (!input.StartsWith("launch ") ||
        !long.TryParse(input.Substring(7), out id) || id == 0))
        throw new Exception("Use launch auto [safe|unsafe] or launch <id>");
    var ini = new MyIni();
    if (!ini.TryParse(Me.CustomData)) throw new Exception("Invalid INI");
    sampled = deadmanSpent = false;
    deadmanDelta = Number(ini,Section,"DeadmanDeltaMps",0);
    armSpeed = Number(ini,Section,"DeadmanArmMps",50);
    before = Number(ini,Section,"BeforeLaunchSeconds",0);
    after = Number(ini,Section,"AfterLaunchSeconds",0);
    timer = ini.Get(Section,"LaunchTimer").ToString("").Trim();
    tag = ini.Get(Section,"PayloadTag").ToString("[IMCTorpedo]").Trim();
    if (tag.Length == 0) throw new Exception("Empty tag");
    loss = ini.Get(Section,"OnTargetLost").ToString("").Trim();
    if (loss == "wait") loss = "";
    events.Clear();
    var names = new List<string>();
    ini.GetSections(names);
    foreach (string name in names)
    {
        int index;
        if (!name.StartsWith("Action ")) continue;
        if (!int.TryParse(name.Substring(7),out index) || index < 0 || index > 9999 || events.Count >= 32)
            throw new Exception("Invalid action index or too many events");
        var item = new Event { Distance = Number(ini,name,"DistanceMeters",-1),
            Command = ini.Get(name,"Action").ToString("").Trim() };
        if (item.Command.Length == 0) throw new Exception(name);
        int pos = 0;
        while (pos < events.Count && events[pos].Distance >= item.Distance) pos++;
        events.Insert(pos,item);
    }
    var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
    var api = property == null ? null : property.GetValue(Me);
    if (api == null) throw new Exception("WeaponCore unavailable");
    threats = (Action<IMyTerminalBlock, IDictionary<MyDetectedEntityInfo,float>>)api["GetSortedThreats"];
    focus = (Func<long,int,MyDetectedEntityInfo>)api["GetAiFocus"];
    gyros.Clear();
    engines.Clear();
    payload.Clear();
    boomCount = -1;
    controller = null;
    sawController = sawGyro = sawWorkingGyro = false;
    error = "";
    next = cursor = 0;
    GridTerminalSystem.GetBlocksOfType<IMyTerminalBlock>(blocks,b => Local(b));
    state = "Scanning";
}

bool sawController, sawGyro, sawWorkingGyro;

bool IsPayload(IMyFunctionalBlock b)
{
    return b.CustomName.Contains(tag) &&
        (b is IMyWarhead || b.BlockDefinition.SubtypeName == "LargeBlockPrototechMicroEmitter" ||
        b.BlockDefinition.SubtypeName == "SmallBlockPrototechMicroEmitter");
}

void Scan()
{
    int end = Math.Min(cursor + 32,blocks.Count);
    while (cursor < end)
    {
        var b = blocks[cursor++];
        if (!Local(b)) continue;
        var seat = b as IMyShipController;
        if (seat != null) sawController = true;
        if (seat != null && seat.IsWorking && (controller == null || seat.IsMainCockpit)) controller = seat;
        var g = b as IMyGyro;
        if (g != null)
        {
            sawGyro = true;
            if (g.IsWorking) sawWorkingGyro = true;
        }
        if (g != null && g.IsWorking && !g.GyroOverride && gyros.Count < 16) gyros.Add(g);
        var f = b as IMyFunctionalBlock;
        if (f != null && IsPayload(f)) payload.Add(f);
    }
    if (cursor < blocks.Count) return;
    boomCount = payload.Count;
    if (deadmanDelta > 0 && payload.Count == 0) throw new Exception("No tagged payload");
    if (controller == null || gyros.Count == 0)
    {
        string issue = controller == null ? (sawController ? "Controller offline" : "No cockpit or remote control") : "";
        if (gyros.Count == 0)
        {
            if (issue.Length > 0) issue += "\n";
            issue += !sawGyro ? "No gyro" : !sawWorkingGyro ? "Gyros offline" : "Gyro override already on";
        }
        throw new Exception(issue);
    }
    foreach (var b in blocks)
    {
        var t = b as IMyThrust;
        if (Local(t) && t.IsWorking && t.ThrustOverride == 0 &&
            Vector3D.Dot(t.WorldMatrix.Backward,controller.WorldMatrix.Forward) > 0.99 && engines.Count < 32) engines.Add(t);
    }
    if (engines.Count == 0) throw new Exception("Need forward thrust");
    if (timer != "") Find<IMyTimerBlock>(timer);
    if (loss != "") Execute(loss,true);
    foreach (var e in events)
        if (e.Command != "detonate") Execute(e.Command,true);
        else if (payload.Count == 0) throw new Exception("No tagged payload");
    heading = controller.WorldMatrix.Forward;
    state = blindLaunch ? "Before" : "Acquire";
    elapsed = 0;
}

T Find<T>(string name) where T : class, IMyTerminalBlock
{
    T result = null;
    foreach (var b in blocks)
        if (b is T && Local(b) && b.CustomName == name && b != Me)
        {
            if (result != null) throw new Exception("Duplicate " + name);
            result = (T)b;
        }
    if (result == null || !result.IsWorking) throw new Exception("Unavailable " + name);
    return result;
}

void Execute(string command, bool check)
{
    int space = command.IndexOf(' ');
    if (space < 0) throw new Exception(command);
    string verb = command.Substring(0,space);
    string tail = command.Substring(space+1).TrimStart();
    bool quoted = tail.StartsWith("\"");
    int end = quoted ? tail.IndexOf('"',1) : tail.IndexOf(' ');
    if (quoted && end < 0) throw new Exception(command);
    if (end < 0) end = tail.Length;
    string name = quoted ? tail.Substring(1,end-1) : tail.Substring(0,end);
    string args = tail.Substring(quoted ? end+1 : end).TrimStart();
    if (verb == "trigger" && args == "")
    {
        var block = Find<IMyTimerBlock>(name);
        if (!check) block.Trigger();
    }
    else if (verb == "run")
    {
        var pb = Find<IMyProgrammableBlock>(name);
        if (!check && !pb.TryRun(args)) error = "Run failed " + name;
    }
    else throw new Exception(command);
}

void Tick()
{
    if (!Local(controller) || !controller.IsWorking) throw new Exception("Controller lost");
    if (state == "Impact")
    {
        FireBatch();
        if (firing == 0) Stop("Deadman fired");
        return;
    }
    if (Monitoring() && ImpactDetected())
    {
        state = "Impact";
        lost = false;
        firing = payload.Count;
        FireBatch();
        Release();
        return;
    }
    contacts.Clear();
    threats(Me,contacts);
    long preferred = id == 0 ? focus(Me.CubeGrid.EntityId,0).EntityId : id;
    MyDetectedEntityInfo target = default(MyDetectedEntityInfo);
    float best = 0;
    foreach (var pair in contacts)
    {
        var info = pair.Key;
        if (info.Relationship != MyRelationsBetweenPlayerAndBlock.Enemies ||
            (info.Type != MyDetectedEntityType.LargeGrid && info.Type != MyDetectedEntityType.SmallGrid)) continue;
        if (info.EntityId == preferred) { target = info; break; }
        if (id == 0 && (pair.Value > best || (blindLaunch && target.EntityId == 0))) { best = pair.Value; target = info; }
    }
    if (target.EntityId == 0 && blindLaunch && id == 0)
    {
        if (AdvanceLaunch()) Guide(heading);
        return;
    }
    if (target.EntityId == 0)
    {
        if (state == "Acquire" || lost) return;
        lost = true;
        Release();
        if (loss != "") Execute(loss,false);
        return;
    }
    id = target.EntityId;
    if (state == "Acquire") { state = "Before"; elapsed = 0; }
    if (lost) elapsed = 0;
    lost = false;
    Vector3D delta = target.Position - Me.GetPosition();
    range = delta.Length();
    if (double.IsNaN(range) || double.IsInfinity(range)) throw new Exception("Invalid range");
    if (!AdvanceLaunch()) return;
    Guide(delta);
    if (firing == 0 && next < events.Count && range <= events[next].Distance)
    {
        string action = events[next++].Command;
        if (action == "detonate") firing = payload.Count;
        else Execute(action,false);
    }
    FireBatch();
}

bool Monitoring()
{
    return state == "Flight" && deadmanDelta > 0 && !deadmanSpent;
}

bool ImpactDetected()
{
    Vector3D velocity = controller.GetShipVelocities().LinearVelocity;
    bool impact = sampled && lastVelocity.Length() >= armSpeed &&
        (velocity - lastVelocity).Length() >= deadmanDelta;
    lastVelocity = velocity;
    sampled = true;
    return impact;
}

void FireBatch()
{
    if (firing > 0) deadmanSpent = true;
    for (int i = 0; i < 4 && firing > 0; i++)
    {
        var block = payload[--firing];
        if (!Local(block) || !block.CustomName.Contains(tag) || !block.IsFunctional)
        {
            error = "Payload unavailable";
            continue;
        }
        var bomb = block as IMyWarhead;
        if (bomb != null) bomb.Detonate();
        else
        {
            IMyEmpEntityComponent emitter;
            if (block.IsWorking && block.Components.TryGet<IMyEmpEntityComponent>(out emitter))
                emitter.Discharge();
            else error = "Emitter offline or EMP component missing";
        }
    }
}

bool AdvanceLaunch()
{
    if (state == "Before")
    {
        if (elapsed < before) return false;
        if (timer != "") Find<IMyTimerBlock>(timer).Trigger();
        state = "After";
        elapsed = 0;
        return false;
    }
    if (state == "After" && elapsed < after) return false;
    if (state != "Flight" && deadmanDelta > 0)
    {
        lastVelocity = controller.GetShipVelocities().LinearVelocity;
        sampled = true;
    }
    state = "Flight";
    return true;
}


void Guide(Vector3D delta)
{
    var basis = controller.WorldMatrix;
    var local = Vector3D.TransformNormal(delta,MatrixD.Transpose(basis));
    double lateral = Math.Sqrt(local.X*local.X + local.Y*local.Y);
    double angle = Math.Atan2(lateral,-local.Z);
    double rate = Math.Min(3,angle*5);
    var command = lateral > 1e-8 ? new Vector3D(-local.Y,local.X,0)*(rate/lateral) : new Vector3D(0,rate,0);
    var world = Vector3D.TransformNormal(command,basis);
    bool steering = false;
    foreach (var g in gyros)
    {
        if (!Local(g) || !g.IsWorking) continue;
        var input = Vector3D.TransformNormal(world,MatrixD.Transpose(g.WorldMatrix));
        g.Pitch = (float)input.X;
        g.Yaw = (float)input.Y;
        g.Roll = (float)input.Z;
        g.GyroOverride = true;
        steering = true;
    }
    bool powered = false;
    foreach (var t in engines)
    {
        if (!Local(t) || !t.IsWorking) continue;
        t.ThrustOverridePercentage = steering && angle < 0.25 ? 1f : 0f;
        powered = true;
    }
    if (!powered || !steering) throw new Exception("Flight control lost");
}
