const string Version = "2.0.2";

// IMCCombatAI
// guard  Defend current position and forward heading.
// stop    Cancel the current order and enable dampeners.
// IGC     Send the string "stop" on the configured tag to stop remotely.
// reload  Refresh settings and blocks, reset gyros and resume saved guard orders.
// status  Report the current task.
// weapons on|off  Enable or disable all local weapons (also via IGC).

const string Section = "IMCCombatAI";
const string Callback = "igc";
const string AutoFirePrefix = "IMCCombatAI.AutoFire.";
const string CallbackSection = "IMCCombatAI.Callbacks";
const int MessageBudget = 32;
enum Mode { Idle, Transit, Braking, Holding, Combat, Fault, Guard, Return }

readonly MyIni settings = new MyIni();
readonly List<IMyRemoteControl> remotes = new List<IMyRemoteControl>();
readonly List<IMyFlightMovementBlock> flights = new List<IMyFlightMovementBlock>();
readonly List<IMyOffensiveCombatBlock> combats = new List<IMyOffensiveCombatBlock>();
readonly List<IMyBeacon> beacons = new List<IMyBeacon>();
readonly List<IMyGyro> gyros = new List<IMyGyro>();
readonly List<IMyThrust> thrusters = new List<IMyThrust>();
readonly List<IMyThrust>[] axes = new List<IMyThrust>[6];
readonly double[] capacity = new double[6];

IMyRemoteControl remote;
IMyFlightMovementBlock flight;
IMyOffensiveCombatBlock combat;
IMyBeacon beacon;
IMyBroadcastListener listener;
Mode mode;
bool modeEntered, initialized;
readonly string[] callbackNames = { "Idle", "Transit", "Braking", "Holding", "Combat", "Fault", "Guard", "Return", "CommandChanged" };
readonly Dictionary<string, IMyTimerBlock> callbackTimers = new Dictionary<string, IMyTimerBlock>();
string callbackStatus = "";
bool direct, collision, beaconStatus, engage, hasOrder, configured, discardOrders;
float speed;
long allowedSender;
string tag, fault = "", lastHud = "", beaconPrefix = "";
Vector3D target, approachOffset, waypointTarget;
double radius, hudAge, waypointRadius;
bool waypointSet, waypointEngage;
readonly List<AutoFireGroup> autoFireGroups = new List<AutoFireGroup>();
readonly List<string> iniSections = new List<string>();
readonly HashSet<long> configuredWeapons = new HashSet<long>();
Func<long, int, MyDetectedEntityInfo> wcFocus;
Func<IMyTerminalBlock, int, MyDetectedEntityInfo> wcTarget;
Func<IMyTerminalBlock, int, bool, bool, bool> wcReady;
Func<IMyTerminalBlock, int, float> wcRange;
Func<IMyTerminalBlock, int, int> wcAmmo;
Action<IMyTerminalBlock, bool, int> wcFire;
Action<IMyTerminalBlock, bool, bool, int> wcToggle;
long fireFocusId, fireEnemyId;
double combatClock;
bool firing, autoFireRetry;
string autoFireStatus = "";
readonly List<IMyFunctionalBlock> weapons = new List<IMyFunctionalBlock>();
bool? weaponsEnabled;
bool weaponRetry;
string weaponStatus = "";

class AutoFireWeapon
{
    public IMyTerminalBlock Block;
    public readonly List<int> Parts = new List<int>();
    public readonly List<int> AmmoAfterBurst = new List<int>();
    public bool Pending;
}

class AutoFireGroup
{
    public string Name;
    public bool FireWhileAimAuto;
    public double Period, MinRange, MaxRange, NextDue, Deadline;
    public long TargetId;
    public readonly List<AutoFireWeapon> Weapons = new List<AutoFireWeapon>();
}

public Program()
{
    Runtime.UpdateFrequency = UpdateFrequency.Once;
}

public void Save() {}

public void Main(string argument, UpdateType source)
{
    Echo("IMCCombatAI v" + Version);
    bool firstRun = !initialized;
    if (firstRun)
    {
        for (int i = 0; i < axes.Length; i++) axes[i] = new List<IMyThrust>();
        IGC.UnicastListener.SetMessageCallback(Callback);
        Reload();
        initialized = true;
    }

    hudAge += Runtime.TimeSinceLastRun.TotalSeconds;
    combatClock += Runtime.TimeSinceLastRun.TotalSeconds;
    Mode previous = mode;
    bool previousEngage = engage;
    bool localCommand = false;
    if ((source & (UpdateType.Terminal | UpdateType.Trigger | UpdateType.Script)) != 0)
    {
        switch (argument.Trim().ToLowerInvariant())
        {
            case "guard":
                localCommand = true;
                if (!configured || !Ready(remote)) { Echo("Need working remote"); break; }
                Release();
                target = remote.GetPosition();
                radius = 1;
                approachOffset = Vector3D.Zero;
                engage = false;
                hasOrder = true;
                aimHome = remote.WorldMatrix.Forward;
                SaveGuard(true);
                EnterMode(Mode.Guard);
                TriggerCallback("CommandChanged");
                break;
            case "aim off":
                if (!guarding) break;
                goto case "stop";
            case "stop":
                localCommand = true;
                Stop();
                break;
            case "weapons on":
            case "weapons off":
                localCommand = true;
                SetWeapons(argument.Trim().Equals("weapons on", StringComparison.OrdinalIgnoreCase));
                break;
            case "reload":
                localCommand = true;
                bool cancelledOrder = hasOrder;
                discardOrders = true;
                if (!firstRun) Reload();
                if (cancelledOrder) TriggerCallback("CommandChanged");
                break;
        }
    }

    bool received = false, nextGuard = false;
    Vector3D nextTarget = target;
    Vector3D nextApproach = approachOffset;
    double nextRadius = radius;
    bool nextEngage = engage;
    bool? nextWeapons = null;
    int count = 0;
    while (count < MessageBudget && (IGC.UnicastListener.HasPendingMessage ||
           (listener != null && listener.HasPendingMessage)))
    {
        var message = IGC.UnicastListener.HasPendingMessage
            ? IGC.UnicastListener.AcceptMessage() : listener.AcceptMessage();
        count++;
        if (message.Tag != tag || (allowedSender != 0 && message.Source != allowedSender)) continue;
        string command = message.Data as string;
        if (command != null && (command.Equals("weapons on", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("weapons off", StringComparison.OrdinalIgnoreCase)))
        {
            nextWeapons = command.Equals("weapons on", StringComparison.OrdinalIgnoreCase);
            localCommand = true;
            continue;
        }
        if (message.Data is string && ((string)message.Data).Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            Stop();
            received = false;
            localCommand = true;
            continue;
        }
        if (discardOrders) continue;
        Vector3D orderTarget, orderApproach = Vector3D.Zero;
        double orderRadius;
        bool orderEngage;
        bool guardOrder = message.Data is MyTuple<Vector3D, double>;
        if (guardOrder)
        {
            var guard = (MyTuple<Vector3D, double>)message.Data;
            orderTarget = guard.Item1;
            orderRadius = guard.Item2;
            orderEngage = false;
        }
        else if (message.Data is MyTuple<Vector3D, double, bool, Vector3D>)
        {
            var order = (MyTuple<Vector3D, double, bool, Vector3D>)message.Data;
            orderTarget = order.Item1;
            orderRadius = order.Item2;
            orderEngage = order.Item3;
            orderApproach = order.Item4;
            if (!orderEngage || !Finite(orderApproach.LengthSquared()) ||
                orderApproach.Length() >= orderRadius) continue;
        }
        else if (message.Data is MyTuple<Vector3D, double, bool>)
        {
            var order = (MyTuple<Vector3D, double, bool>)message.Data;
            orderTarget = order.Item1;
            orderRadius = order.Item2;
            orderEngage = order.Item3;
        }
        else continue;
        if (!Finite(orderTarget.X) || !Finite(orderTarget.Y) || !Finite(orderTarget.Z) ||
            !Finite(orderRadius) || orderRadius <= 0) continue;
        nextGuard = guardOrder;
        nextTarget = orderTarget;
        nextRadius = orderRadius;
        nextEngage = orderEngage;
        nextApproach = orderApproach;
        received = true;
        if (orderEngage && configured) nextWeapons = true;
    }

    if (nextWeapons.HasValue) SetWeapons(nextWeapons.Value);

    if (received)
    {
        bool changed = guarding != nextGuard || !hasOrder || target != nextTarget || radius != nextRadius ||
            engage != nextEngage || approachOffset != nextApproach;
        target = nextTarget;
        approachOffset = nextApproach;
        radius = nextRadius;
        engage = nextEngage;
        hasOrder = true;
        if (guarding || nextGuard)
        {
            Release();
            aimHome = Vector3D.Zero;
            SaveGuard(nextGuard);
        }
        AcceptOrder();
        if (changed && hasOrder) TriggerCallback("CommandChanged");
    }
    if (mode == Mode.Transit || mode == Mode.Braking) Navigate();
    if (mode == Mode.Combat && (!Ready(remote) || !Ready(flight) || !Ready(combat)))
        Fail("Combat blocks unavailable");
    if (autoFireRetry && (source & UpdateType.Update100) != 0) LoadAutoFire();
    if (weaponRetry && (source & UpdateType.Update100) != 0) LoadWeapons();
    if (mode == Mode.Combat && weaponsEnabled != false) UpdateAutoFire(new MyDetectedEntityInfo());

    if (mode == Mode.Guard || mode == Mode.Return) Guard((source & UpdateType.Update10) != 0);
    Runtime.UpdateFrequency = mode == Mode.Guard
        ? UpdateFrequency.Update10 | (aimId != 0 || returningHome ? UpdateFrequency.Update1 : UpdateFrequency.None)
        : mode == Mode.Return ? UpdateFrequency.Update1 : mode == Mode.Transit || mode == Mode.Braking
        ? UpdateFrequency.Update10 : mode == Mode.Combat
            ? (firing ? UpdateFrequency.Update10 : UpdateFrequency.Update100) : UpdateFrequency.None;
    if (autoFireRetry || weaponRetry) Runtime.UpdateFrequency |= UpdateFrequency.Update100;
    if (IGC.UnicastListener.HasPendingMessage || (listener != null && listener.HasPendingMessage))
        Runtime.UpdateFrequency |= UpdateFrequency.Once;
    else discardOrders = false;
    Report(firstRun || localCommand || previous != mode || previousEngage != engage);
}

bool guarding;
double returnDistance;

string EncodeVector(Vector3D v)
{
    return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:R} {1:R} {2:R}", v.X, v.Y, v.Z);
}

void SaveGuard(bool enabled)
{
    guarding = enabled;
    var ini = new MyIni();
    MyIniParseResult result;
    if (!ini.TryParse(Me.CustomData, out result))
    {
        Echo("Invalid CustomData: guard state unsaved");
        return;
    }
    ini.Set(Section, "GuardActive", enabled);
    ini.Set(Section, "GuardPosition", enabled ? EncodeVector(target) : "");
    ini.Set(Section, "GuardRadius", enabled ? radius : 1);
    ini.Set(Section, "GuardForward", enabled && aimHome != Vector3D.Zero ? EncodeVector(aimHome) : "");
    Me.CustomData = ini.ToString();
}

void Guard(bool scan)
{
    if (!Ready(remote) || remote.IsAutoPilotEnabled) { Fail("Guard needs remote with autopilot off"); return; }
    Vector3D delta = target - remote.GetPosition();
    double distance = delta.Length();
    double limit = Math.Max(radius, returnDistance);
    if (mode == Mode.Guard)
    {
        if (distance <= limit) { UpdateAim(scan); return; }
        Release();
        EnterMode(Mode.Return);
    }
    if (distance <= limit * .5)
    {
        foreach (var thrust in thrusters)
            if (Local(thrust) && thrust.ThrustOverridePercentage > 0) thrust.ThrustOverridePercentage = 0;
        remote.DampenersOverride = true;
        if (remote.GetShipSpeed() <= .5) EnterMode(Mode.Guard);
        return;
    }
    double mass = remote.CalculateShipMass().PhysicalMass;
    if (!Finite(mass) || mass <= 0) { Fail("Invalid guard mass"); return; }
    MatrixD inverse = MatrixD.Transpose(remote.WorldMatrix);
    Vector3D gravity = remote.GetNaturalGravity();
    double brake = double.MaxValue;
    for (int i = 0; i < axes.Length; i++)
    {
        capacity[i] = 0;
        foreach (var thrust in axes[i])
            if (Ready(thrust)) capacity[i] += thrust.MaxEffectiveThrust;
        brake = Math.Min(brake, capacity[i] / mass - gravity.Length());
    }
    if (brake <= 0) { Fail("Guard needs six-way thrust"); return; }
    double desired = Math.Min(speed, Math.Sqrt(brake * (distance - limit * .45)));
    Vector3D acceleration = (delta * (desired / distance) - remote.GetShipVelocities().LinearVelocity) * 1.5 - gravity;
    Vector3D force = Vector3D.TransformNormal(acceleration * mass, inverse);
    remote.DampenersOverride = false;
    ApplyAxis(0, force.X);
    ApplyAxis(2, force.Y);
    ApplyAxis(4, force.Z);
}

void Stop()
{
    if (guarding) SaveGuard(false);
    // Discard queued navigation orders so they cannot immediately restart flight.
    bool changed = hasOrder;
    discardOrders = true;
    hasOrder = false;
    Release();
    fault = "";
    EnterMode(Mode.Idle);
    if (changed) TriggerCallback("CommandChanged");
}

bool Finite(double value)
{
    return !double.IsNaN(value) && !double.IsInfinity(value);
}

bool Local(IMyTerminalBlock block)
{
    return block != null && !block.Closed && block.CubeGrid == Me.CubeGrid;
}

bool Ready(IMyTerminalBlock block)
{
    return Local(block) && block.IsWorking;
}

void Reload()
{
    Release();
    autoFireRetry = false;
    configured = false;
    hasOrder = false;
    fault = "";
    gyros.Clear();
    GridTerminalSystem.GetBlocksOfType(gyros, Local);
    // Clear stale overrides on startup and reload even if configuration fails.
    foreach (var gyro in gyros)
        if (Local(gyro) && gyro.GyroOverride) gyro.GyroOverride = false;

    MyIniParseResult result;
    if (!settings.TryParse(Me.CustomData, out result))
    {
        Fail("Invalid CustomData");
        return;
    }
    // Seed keys in display order. Preserve existing values and pilot comments.
    DefaultKey(Section, "FlightMode", "Override", "Override uses thrust and gyros in space without obstacle avoidance. Remote uses vanilla autopilot.");
    DefaultKey(Section, "SpeedLimit", "500", "Travel speed in m/s. Remote is capped by the autopilot.");
    DefaultKey(Section, "CollisionAvoidance", "true", "Remote autopilot only. Guard drift correction uses direct thrust.");
    DefaultKey(Section, "GuardReturnDistance", "100", "Return beyond this distance or the order radius, whichever is larger (meters).");
    DefaultKey(Section, "ProjectileSpeed", "0", "0 for hitscan, otherwise projectile m/s assuming inherited ship velocity.");
    DefaultKey(Section, "AllowedSender", "0", "0 accepts any sender. Otherwise enter the sender PB's IGC address.");
    DefaultKey(Section, "IGCTag", "IMCCombatAI", "Match the sender's IGC tag.");
    DefaultKey(Section, "BeaconStatus", "false", "Report the current task on a same-grid beacon.");
    DefaultKey(Section, "BeaconName", "", "Exact name. Blank selects the only same-grid beacon.");
    DefaultKey(Section, "BeaconPrefix", "", "Optional HUD prefix, e.g. Ship 1.");
    DefaultKey(Section, "Address", "0", "Read-only. Copy this PB's generated IGC address into the sender's Aliases.");
    if (string.IsNullOrEmpty(settings.GetSectionComment(CallbackSection)))
    {
        if (!settings.ContainsSection(CallbackSection)) settings.AddSection(CallbackSection);
        settings.SetSectionComment(CallbackSection, "Optional exact same-grid timer names. Blank disables. Trigger once on state entry.");
    }
    LoadCallbacks();
    DefaultKey(CallbackSection, "CommandChanged", "", "Trigger when a navigation order changes or is cancelled.");
    string flightMode = settings.Get(Section, "FlightMode").ToString("Override");
    direct = flightMode.Equals("Override", StringComparison.OrdinalIgnoreCase);
    if (!direct && !flightMode.Equals("Remote", StringComparison.OrdinalIgnoreCase))
    {
        Fail("Invalid FlightMode");
        return;
    }
    returnDistance = settings.Get(Section, "GuardReturnDistance").ToDouble(100);
    if (!Finite(returnDistance) || returnDistance <= 0) { Fail("Invalid GuardReturnDistance"); return; }
    settings.Set(Section, "GuardReturnDistance", returnDistance);
    guarding = settings.Get(Section, "GuardActive").ToBoolean(false);
    aimHome = Vector3D.Zero;
    if (guarding)
    {
        radius = settings.Get(Section, "GuardRadius").ToDouble(1);
        string heading = settings.Get(Section, "GuardForward").ToString("");
        if (!Vector3D.TryParse(settings.Get(Section, "GuardPosition").ToString(""), out target) ||
            !Finite(target.LengthSquared()) || !Finite(radius) || radius <= 0 ||
            (heading.Length > 0 && (!Vector3D.TryParse(heading, out aimHome) ||
             !Finite(aimHome.LengthSquared()) || aimHome.LengthSquared() < .01)))
        { Fail("Invalid guard anchor"); return; }
        if (heading.Length > 0) aimHome.Normalize();
        engage = false;
        approachOffset = Vector3D.Zero;
        hasOrder = true;
    }
    projectileSpeed = settings.Get(Section, "ProjectileSpeed").ToDouble(0);
    if (!Finite(projectileSpeed) || projectileSpeed < 0)
    {
        Fail("Invalid ProjectileSpeed");
        return;
    }
    settings.Set(Section, "ProjectileSpeed", projectileSpeed);
    speed = settings.Get(Section, "SpeedLimit").ToSingle(500);
    if (!Finite(speed) || speed <= 0)
    {
        Fail("Invalid SpeedLimit");
        return;
    }
    collision = settings.Get(Section, "CollisionAvoidance").ToBoolean(true);
    beaconStatus = settings.Get(Section, "BeaconStatus").ToBoolean(false);
    allowedSender = settings.Get(Section, "AllowedSender").ToInt64(0);
    tag = settings.Get(Section, "IGCTag").ToString("IMCCombatAI");
    if (string.IsNullOrWhiteSpace(tag)) tag = "IMCCombatAI";
    string beaconName = settings.Get(Section, "BeaconName").ToString("");
    beaconPrefix = settings.Get(Section, "BeaconPrefix").ToString("");
    settings.Set(Section, "FlightMode", direct ? "Override" : "Remote");
    settings.Set(Section, "SpeedLimit", speed);
    settings.Set(Section, "CollisionAvoidance", collision);
    settings.Set(Section, "BeaconStatus", beaconStatus);
    settings.Set(Section, "AllowedSender", allowedSender);
    settings.Set(Section, "IGCTag", tag);
    settings.Set(Section, "BeaconName", beaconName);
    settings.Set(Section, "BeaconPrefix", beaconPrefix);
    settings.Set(Section, "Address", IGC.Me);
    LoadAutoFire();
    LoadWeapons();
    Me.CustomData = settings.ToString();
    if (listener != null && listener.Tag != tag) IGC.DisableBroadcastListener(listener);
    listener = IGC.RegisterBroadcastListener(tag);
    listener.SetMessageCallback(Callback);

    controllers.Clear();
    GridTerminalSystem.GetBlocksOfType(controllers, Local);
    remotes.Clear(); flights.Clear(); combats.Clear(); beacons.Clear(); thrusters.Clear();
    GridTerminalSystem.GetBlocksOfType(remotes, Local);
    GridTerminalSystem.GetBlocksOfType(flights, Local);
    GridTerminalSystem.GetBlocksOfType(combats, Local);
    GridTerminalSystem.GetBlocksOfType(beacons, b => Local(b) && (beaconName == "" || b.CustomName == beaconName));
    GridTerminalSystem.GetBlocksOfType(thrusters, Local);
    remote = remotes.Count == 1 ? remotes[0] : null;
    flight = flights.Count == 1 ? flights[0] : null;
    combat = combats.Count == 1 ? combats[0] : null;
    beacon = beacons.Count == 1 ? beacons[0] : null;
    lastHud = "";
    if (beaconStatus && Local(beacon)) beacon.Enabled = true;
    if (!Local(remote) || flights.Count > 1 || combats.Count > 1)
    {
        Fail("Need one remote and at most one AI pair");
        return;
    }
    for (int i = 0; i < axes.Length; i++) axes[i].Clear();
    foreach (var thrust in thrusters)
    {
        Vector3D direction = Vector3D.TransformNormal(thrust.WorldMatrix.Backward,
            MatrixD.Transpose(remote.WorldMatrix));
        int axis = Math.Abs(direction.X) > .5 ? 0 : Math.Abs(direction.Y) > .5 ? 2 : 4;
        double sign = axis == 0 ? direction.X : axis == 2 ? direction.Y : direction.Z;
        axes[axis + (sign < 0 ? 1 : 0)].Add(thrust);
    }
    Release();
    configured = true;
    EnterMode(!guarding ? Mode.Idle : aimHome == Vector3D.Zero ? Mode.Transit : Mode.Guard);
}

void DefaultKey(string section, string key, string value, string comment)
{
    if (!settings.ContainsKey(section, key)) settings.Set(section, key, value);
    if (string.IsNullOrEmpty(settings.GetComment(section, key))) settings.SetComment(section, key, comment);
}

void LoadCallbacks()
{
    callbackTimers.Clear();
    callbackStatus = "";
    var timers = new List<IMyTimerBlock>();
    GridTerminalSystem.GetBlocksOfType(timers, Local);
    foreach (string key in callbackNames)
    {
        string name = settings.Get(CallbackSection, key).ToString("").Trim();
        settings.Set(CallbackSection, key, name);
        if (name.Length == 0) continue;
        IMyTimerBlock match = null;
        int matches = 0;
        foreach (var timer in timers)
        {
            if (timer.CustomName != name) continue;
            match = timer;
            matches++;
        }
        if (matches == 1) callbackTimers.Add(key, match);
        else callbackStatus = "Callback timer missing or ambiguous: " + name;
    }
}

void EnterMode(Mode next)
{
    if (modeEntered && mode == next) return;
    if (mode == Mode.Guard || next == Mode.Guard) ResetSelection();
    mode = next;
    modeEntered = true;
    TriggerCallback(next == Mode.Guard ? "Guard" : next.ToString());
}

void TriggerCallback(string key)
{
    IMyTimerBlock timer;
    if (!callbackTimers.TryGetValue(key, out timer)) return;
    if (!Ready(timer))
    {
        callbackStatus = "Callback timer unavailable: " + key;
        return;
    }
    try { timer.Trigger(); }
    catch (Exception e) { callbackStatus = "Callback " + key + ": " + e.Message; }
}

void SetAI(bool active)
{
    if (Local(combat)) combat.ApplyAction(active ? "ActivateBehavior_On" : "ActivateBehavior_Off");
    if (Local(flight)) flight.ApplyAction(active ? "ActivateBehavior_On" : "ActivateBehavior_Off");
}

void Release()
{
    CancelAutoFire();
    SetAI(false);
    if (Local(remote))
    {
        remote.SetAutoPilotEnabled(false);
        remote.ClearWaypoints();
        remote.DampenersOverride = true;
    }
    ReleaseAim();
    if (mode == Mode.Transit && direct)
        foreach (var gyro in gyros)
            if (Local(gyro)) gyro.GyroOverride = false;
    foreach (var thrust in thrusters)
        if (Local(thrust)) thrust.ThrustOverridePercentage = 0;
    waypointSet = false;
}

void LoadWeapons()
{
    turrets.Clear();
    ResetSelection();
    weapons.Clear();
    weaponRetry = false;
    weaponStatus = "";
    try
    {
        var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
        var api = property == null ? null : property.GetValue(Me);
        weaponRetry = api == null;
        var hasWeapon = api == null ? null : (Func<IMyTerminalBlock, bool>)api["HasCoreWeapon"];
        var getMap = api == null ? null : (Func<IMyTerminalBlock, IDictionary<string, int>, bool>)api["GetBlockWeaponMap"];
        var map = new Dictionary<string, int>();
        var definitions = new HashSet<MyDefinitionId>();
        if (api != null)
        {
            BindSelection(api);
            if (api.ContainsKey("GetCoreTurrets"))
                ((Action<ICollection<MyDefinitionId>>)api["GetCoreTurrets"])(definitions);
        }
        GridTerminalSystem.GetBlocksOfType(weapons, block =>
        {
            if (!Local(block)) return false;
            if (definitions.Contains(block.BlockDefinition))
            {
                map.Clear();
                if (hasWeapon(block) && getMap(block, map) && map.Count > 0)
                    turrets.Add(new AimTurret { Block = block, Parts = map.Values.ToArray() });
                else weaponRetry = true;
                return true;
            }
            if (block is IMyUserControllableGun) return true;
            if (getMap == null) return false;
            map.Clear();
            if (!getMap(block, map) || map.Count == 0) return false;
            if (!hasWeapon(block)) weaponRetry = true;
            return true;
        });
        if (weaponsEnabled.HasValue) ApplyWeapons(weaponsEnabled.Value);
    }
    catch (Exception e)
    {
        weaponRetry = true;
        weaponStatus = "Weapon discovery: " + e.Message;
    }
}

void SetWeapons(bool enabled)
{
    weaponsEnabled = enabled;
    if (!enabled) CancelAutoFire();
    ApplyWeapons(enabled);
}

void ApplyWeapons(bool enabled)
{
    foreach (var weapon in weapons)
    {
        if (!Local(weapon)) continue;
        try
        {
            if (!enabled)
            {
                var gun = weapon as IMyUserControllableGun;
                if (gun != null && gun.Shoot) gun.Shoot = false;
            }
            if (weapon.Enabled != enabled) weapon.Enabled = enabled;
        }
        catch (Exception e) { weaponStatus = "Weapon switch: " + e.Message; }
    }
}

void LoadAutoFire()
{
    autoFireRetry = false;
    autoFireGroups.Clear();
    configuredWeapons.Clear();
    autoFireStatus = "";
    iniSections.Clear();
    settings.GetSections(iniSections);
    if (!iniSections.Exists(name => name.StartsWith(AutoFirePrefix, StringComparison.OrdinalIgnoreCase)))
    {
        string template = AutoFirePrefix + "1";
        DefaultKey(template, "WeaponGroup", "", "Optional WeaponCore terminal group. Blank disables. Copy this section with a new number for more groups.");
        DefaultKey(template, "FireWhileAimAuto", "false", "Allow guard mode to fire this group at a confirmed hostile focus.");
        DefaultKey(template, "PeriodSeconds", "15", "Minimum seconds between salvos.");
        DefaultKey(template, "MinRange", "1000", "Minimum firing distance in meters.");
        DefaultKey(template, "MaxRange", "0", "Maximum distance in meters. 0 uses the weapon's range.");
        iniSections.Add(template);
    }

    try
    {
        var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
        var api = property == null ? null : property.GetValue(Me);
        wcFocus = api == null || !api.ContainsKey("GetAiFocus") ? null
            : api["GetAiFocus"] as Func<long, int, MyDetectedEntityInfo>;
        bool waitingForWeapons = false;
        foreach (string section in iniSections)
        {
            if (!section.StartsWith(AutoFirePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string name = settings.Get(section, "WeaponGroup").ToString("").Trim();
            bool fireWhileAimAuto = settings.Get(section, "FireWhileAimAuto").ToBoolean(false);
            settings.Set(section, "FireWhileAimAuto", fireWhileAimAuto);
            if (name.Length == 0) continue;
            if (api == null)
            {
                autoFireStatus = "Waiting for WeaponCore API";
                autoFireRetry = true;
                return;
            }
            if (wcFocus == null) throw new Exception("Missing GetAiFocus");
            wcTarget = (Func<IMyTerminalBlock, int, MyDetectedEntityInfo>)api["GetWeaponTarget"];
            wcReady = (Func<IMyTerminalBlock, int, bool, bool, bool>)api["IsWeaponReadyToFire"];
            wcRange = (Func<IMyTerminalBlock, int, float>)api["GetMaxWeaponRange"];
            wcAmmo = (Func<IMyTerminalBlock, int, int>)api["GetAmmoCount"];
            wcFire = (Action<IMyTerminalBlock, bool, int>)api["FireWeaponOnce"];
            wcToggle = (Action<IMyTerminalBlock, bool, bool, int>)api["ToggleWeaponFire"];
            var hasWeapon = (Func<IMyTerminalBlock, bool>)api["HasCoreWeapon"];
            var getMap = (Func<IMyTerminalBlock, IDictionary<string, int>, bool>)api["GetBlockWeaponMap"];
            var entry = new AutoFireGroup
            {
                Name = name,
                FireWhileAimAuto = fireWhileAimAuto,
                Period = settings.Get(section, "PeriodSeconds").ToDouble(15),
                MinRange = settings.Get(section, "MinRange").ToDouble(1000),
                MaxRange = settings.Get(section, "MaxRange").ToDouble(0)
            };
            if (!Finite(entry.Period) || entry.Period <= 0 ||
                !Finite(entry.MinRange) || entry.MinRange < 0 ||
                !Finite(entry.MaxRange) || entry.MaxRange < 0 ||
                (entry.MaxRange > 0 && entry.MaxRange < entry.MinRange))
            {
                autoFireStatus = "Invalid autofire ranges or period: " + name;
                continue;
            }
            var group = GridTerminalSystem.GetBlockGroupWithName(name);
            if (group == null)
            {
                autoFireStatus = "Missing autofire group: " + name;
                continue;
            }
            var blocks = new List<IMyTerminalBlock>();
            var map = new Dictionary<string, int>();
            group.GetBlocks(blocks, Local);
            foreach (var block in blocks)
            {
                if (!hasWeapon(block) || configuredWeapons.Contains(block.EntityId)) continue;
                map.Clear();
                if (!getMap(block, map) || map.Count == 0) continue;
                var weapon = new AutoFireWeapon { Block = block };
                foreach (int id in map.Values)
                    if (!weapon.Parts.Contains(id)) weapon.Parts.Add(id);
                entry.Weapons.Add(weapon);
                configuredWeapons.Add(block.EntityId);
            }
            if (entry.Weapons.Count > 0) autoFireGroups.Add(entry);
            else
            {
                autoFireStatus = "Waiting for eligible weapons: " + name;
                waitingForWeapons = true;
            }
        }
        autoFireRetry = waitingForWeapons && autoFireGroups.Count == 0;
    }
    catch (Exception e)
    {
        autoFireGroups.Clear();
        autoFireStatus = "Autofire API: " + e.Message;
        autoFireRetry = true;
    }
}

bool ValidFireTarget(AutoFireGroup group, AutoFireWeapon weapon, MyDetectedEntityInfo focus)
{
    if (!Ready(weapon.Block)) return false;
    foreach (int part in weapon.Parts)
    {
        // Fixed guns can fire at grid focus without acquiring an independent target.
        var actual = mode == Mode.Guard ? focus : wcTarget(weapon.Block, part);
        if (mode == Mode.Combat && (actual.IsEmpty() || actual.EntityId != focus.EntityId ||
            actual.Relationship != MyRelationsBetweenPlayerAndBlock.Enemies)) return false;
        double distance = Vector3D.Distance(weapon.Block.GetPosition(), actual.Position);
        double max = wcRange(weapon.Block, part);
        if (group.MaxRange > 0) max = Math.Min(max, group.MaxRange);
        if (!Finite(distance) || !Finite(max) || distance < group.MinRange || distance > max) return false;
    }
    return true;
}

void UpdateAutoFire(MyDetectedEntityInfo focus)
{
    if (autoFireGroups.Count == 0) return;
    try
    {
        bool aiming = mode == Mode.Guard;
        long enemy = 0;
        if (!aiming)
        {
            enemy = combat.SearchEnemyComponent.FoundEnemyId ?? 0;
            focus = wcFocus(Me.CubeGrid.EntityId, 0);
        }
        long focusId = focus.IsEmpty() ? 0 : focus.EntityId;
        if (focusId == 0 || (!aiming && (enemy == 0 || enemy != fireEnemyId || focusId != fireFocusId)))
        {
            CancelAutoFire();
            fireEnemyId = enemy;
            fireFocusId = focusId;
            return;
        }

        firing = false;
        foreach (var group in autoFireGroups)
        {
            if (aiming && !group.FireWhileAimAuto) continue;
            if (group.TargetId != 0)
            {
                bool pending = false;
                bool invalid = group.TargetId != focusId || combatClock >= group.Deadline;
                foreach (var weapon in group.Weapons)
                {
                    if (!weapon.Pending) continue;
                    bool fired = true;
                    for (int i = 0; i < weapon.Parts.Count; i++)
                    {
                        int ammo = wcAmmo(weapon.Block, weapon.Parts[i]);
                        if (ammo < 0 || ammo > weapon.AmmoAfterBurst[i]) fired = false;
                    }
                    if (fired) weapon.Pending = false;
                    else
                    {
                        if (invalid || !ValidFireTarget(group, weapon, focus))
                        {
                            invalid = true;
                            break;
                        }
                        pending = true;
                    }
                }
                if (invalid) CancelGroup(group);
                else if (!pending) group.TargetId = 0;
                else firing = true;
                continue;
            }
            if (combatClock < group.NextDue) continue;
            foreach (var weapon in group.Weapons)
            {
                if (!ValidFireTarget(group, weapon, focus)) continue;
                weapon.AmmoAfterBurst.Clear();
                var burstProperty = weapon.Block.GetProperty("Burst Count") as ITerminalProperty<float>;
                int burst = burstProperty == null ? 1 : Math.Max(1, (int)burstProperty.GetValue(weapon.Block));
                bool ready = true;
                foreach (int part in weapon.Parts)
                {
                    int ammo = wcAmmo(weapon.Block, part);
                    if (ammo <= 0 || !wcReady(weapon.Block, part, false, true)) ready = false;
                    weapon.AmmoAfterBurst.Add(Math.Max(0, ammo - burst));
                }
                if (!ready) continue;
                weapon.Pending = true;
                wcFire(weapon.Block, true, weapon.Parts[0]);
                group.TargetId = focusId;
                firing = true;
            }
            if (group.TargetId != 0)
            {
                group.NextDue = combatClock + group.Period;
                group.Deadline = group.NextDue;
            }
        }
    }
    catch (Exception e)
    {
        CancelAutoFire();
        autoFireStatus = "Autofire fault: " + e.Message;
        autoFireGroups.Clear();
    }
}

void CancelGroup(AutoFireGroup group)
{
    foreach (var weapon in group.Weapons)
    {
        if (!weapon.Pending) continue;
        if (Local(weapon.Block))
        {
            // WeaponCore's Off request alone does not clear an outstanding Once request.
            // An On followed immediately by Off clears its queued shoot count.
            try
            {
                wcToggle(weapon.Block, true, true, weapon.Parts[0]);
                wcToggle(weapon.Block, false, true, weapon.Parts[0]);
            }
            catch (Exception e)
            {
                autoFireStatus = "Autofire cancel: " + e.Message;
            }
        }
        weapon.Pending = false;
    }
    group.TargetId = 0;
}

void CancelAutoFire()
{
    foreach (var group in autoFireGroups) CancelGroup(group);
    fireFocusId = 0;
    fireEnemyId = 0;
    firing = false;
}

void Fail(string reason)
{
    Release();
    fault = reason;
    hasOrder = false;
    EnterMode(Mode.Fault);
}

void AcceptOrder()
{
    if (!configured)
    {
        hasOrder = false;
        if (fault == "") fault = "Reload configuration";
        EnterMode(Mode.Fault);
        return;
    }
    if (!Ready(remote) || (!guarding && (!Local(flight) || !Local(combat))))
    {
        Fail("Control blocks unavailable");
        return;
    }
    double distance = Vector3D.Distance(remote.GetPosition(), target);
    if (distance <= radius)
    {
        if (engage)
        {
            if (mode != Mode.Combat) EnterCombat();
        }
        else if (guarding || mode != Mode.Holding || remote.GetShipSpeed() > 0.5)
            BeginBraking();
        return;
    }
    if (mode != Mode.Transit)
    {
        Release();
        fault = "";
        EnterMode(Mode.Transit);
    }
}

void EnterCombat()
{
    Release();
    flight.Enabled = true;
    combat.Enabled = true;
    flight.ApplyAction("ActivateBehavior_On");
    combat.ApplyAction("ActivateBehavior_On");
    EnterMode(Mode.Combat);
}

void BeginBraking()
{
    Release();
    EnterMode(Mode.Braking);
}

void Navigate()
{
    if (!Ready(remote) || !hasOrder)
    {
        Fail("Remote unavailable");
        return;
    }
    Vector3D displacement = target - remote.GetPosition();
    double distance = displacement.Length();
    if (mode == Mode.Braking)
    {
        if (remote.GetShipSpeed() <= 0.5)
        {
            if (distance <= radius && guarding)
            {
                aimHome = remote.WorldMatrix.Forward;
                SaveGuard(true);
                EnterMode(Mode.Guard);
            }
            else if (distance <= radius) EnterMode(Mode.Holding);
            else EnterMode(Mode.Transit);
        }
        return;
    }
    if (distance <= radius)
    {
        if (engage) EnterCombat();
        else BeginBraking();
        return;
    }
    Vector3D direction = Vector3D.Normalize(displacement + approachOffset);
    if (direct) DirectFlight(direction, distance);
    else RemoteFlight(direction);
}

void RemoteFlight(Vector3D direction)
{
    // Combat navigation ends at the radius before the remote reaches the target.
    // Positioning uses a waypoint just inside the arrival radius for braking.
    Vector3D navigationTarget = target + approachOffset;
    Vector3D desired = engage ? navigationTarget :
        target - direction * Math.Max(0, radius - Math.Min(50, radius * 0.1));
    if (!waypointSet || Vector3D.DistanceSquared(waypointTarget, navigationTarget) > 25 ||
        Math.Abs(waypointRadius - radius) > 0.1 || waypointEngage != engage)
    {
        remote.SetAutoPilotEnabled(false);
        remote.ClearWaypoints();
        remote.AddWaypoint(desired, "IMCCombatAI");
        remote.FlightMode = FlightMode.OneWay;
        remote.Direction = Base6Directions.Direction.Forward;
        var speedProperty = remote.GetProperty("SpeedLimit") as ITerminalProperty<float>;
        remote.SpeedLimit = Math.Min(speed, speedProperty == null ? 250f : speedProperty.GetMaximum(remote));
        remote.SetCollisionAvoidance(collision);
        remote.SetDockingMode(false);
        remote.SetAutoPilotEnabled(true);
        waypointTarget = navigationTarget;
        waypointRadius = radius;
        waypointEngage = engage;
        waypointSet = true;
    }
    else if (!remote.IsAutoPilotEnabled)
    {
        Fail("Autopilot stopped before arrival");
    }
}

// Standalone focus tracking. Only claim free gyros and remember each claim.
readonly List<IMyShipController> controllers = new List<IMyShipController>();
readonly HashSet<IMyGyro> aimedGyros = new HashSet<IMyGyro>();

long aimId;
Vector3D aimHome;
bool returningHome;
double projectileSpeed, lastPitch, lastYaw;

void ReleaseAim()
{
    if (firing) CancelAutoFire();
    aimId = 0;
    returningHome = false;
    lastPitch = lastYaw = 0;
    foreach (var gyro in aimedGyros)
        if (Local(gyro)) gyro.GyroOverride = false;
    aimedGyros.Clear();
}

double AimRate(double error, double previous, double dt)
{
    double rate = dt > 0 && dt < .1 ? (error - previous) / dt : 0;
    // Brake when the current closing rate would cross zero within 0.1 s.
    if (error * rate < 0 && Math.Abs(rate) * .1 >= Math.Abs(error)) return 0;
    return Math.Max(-3, Math.Min(3, 6 * error + .35 * rate));
}

// WeaponCore focus alone does not establish hostility. Validate against detailed contacts.
class AimTurret
{
    public IMyTerminalBlock Block;
    public int[] Parts;
}

readonly List<AimTurret> turrets = new List<AimTurret>();
readonly Dictionary<MyDetectedEntityInfo, float> threats = new Dictionary<MyDetectedEntityInfo, float>();
readonly HashSet<long> hostiles = new HashSet<long>();
readonly Dictionary<long, int> votes = new Dictionary<long, int>();
Action<IMyTerminalBlock, IDictionary<MyDetectedEntityInfo, float>> wcThreats;
Func<IMyTerminalBlock, long, int, bool> wcSetFocus;
long confirmedId, majorityId;
double lastConfirmed;
int turretIndex, partIndex, voters, mostVotes;
bool selecting;

void BindSelection(IReadOnlyDictionary<string, Delegate> api)
{
    wcThreats = api.ContainsKey("GetSortedThreats")
        ? api["GetSortedThreats"] as Action<IMyTerminalBlock, IDictionary<MyDetectedEntityInfo, float>> : null;
    wcSetFocus = api.ContainsKey("SetAiFocus")
        ? api["SetAiFocus"] as Func<IMyTerminalBlock, long, int, bool> : null;
    if (api.ContainsKey("GetWeaponTarget"))
        wcTarget = api["GetWeaponTarget"] as Func<IMyTerminalBlock, int, MyDetectedEntityInfo>;
}

void ResetSelection()
{
    confirmedId = 0;
    selecting = false;
    turretIndex = partIndex = voters = mostVotes = 0;
    majorityId = 0;
    votes.Clear();
}

bool HostileGrid(MyDetectedEntityInfo contact)
{
    return contact.EntityId > 0 && !contact.IsEmpty() && contact.EntityId != Me.CubeGrid.EntityId &&
        (contact.Type == MyDetectedEntityType.LargeGrid || contact.Type == MyDetectedEntityType.SmallGrid) &&
        contact.Relationship == MyRelationsBetweenPlayerAndBlock.Enemies;
}

// Resume large batteries across scans. The first valid part casts the block's only vote.
bool CountVotes()
{
    int budget = 16;
    while (turretIndex < turrets.Count && budget-- > 0)
    {
        var turret = turrets[turretIndex];
        if (Ready(turret.Block))
        {
            var target = wcTarget(turret.Block, turret.Parts[partIndex++]);
            if (HostileGrid(target) && hostiles.Contains(target.EntityId))
            {
                voters++;
                int count;
                votes.TryGetValue(target.EntityId, out count);
                votes[target.EntityId] = ++count;
                if (count > mostVotes)
                {
                    majorityId = target.EntityId;
                    mostVotes = count;
                }
            }
            else if (partIndex < turret.Parts.Length) continue;
        }
        turretIndex++;
        partIndex = 0;
    }
    return turretIndex >= turrets.Count;
}

MyDetectedEntityInfo AutoFocus(MyDetectedEntityInfo current, bool scan)
{
    var none = new MyDetectedEntityInfo();
    long id = current.IsEmpty() ? 0 : current.EntityId;
    if (!scan && !selecting)
        return id != 0 && id == confirmedId ? current : none;
    if (wcThreats == null) return none;

    threats.Clear();
    wcThreats(Me, threats);
    hostiles.Clear();
    float bestScore = 0;
    long bestId = 0;
    foreach (var pair in threats)
    {
        var contact = pair.Key;
        if (!HostileGrid(contact)) continue;
        hostiles.Add(contact.EntityId);
        if (pair.Value > bestScore && Finite(pair.Value))
        {
            bestScore = pair.Value;
            bestId = contact.EntityId;
        }
    }

    if (hostiles.Contains(id))
    {
        ResetSelection();
        confirmedId = id;
        lastConfirmed = combatClock;
        return current;
    }
    // Reserve the previous contact briefly on a sensor dropout, without firing.
    if (confirmedId != 0 && (id == 0 || id == confirmedId) &&
        combatClock - lastConfirmed < .5) return none;

    confirmedId = 0;
    if (wcSetFocus == null || hostiles.Count == 0) { ResetSelection(); return none; }
    selecting = true;
    if (wcTarget != null && !CountVotes()) return none;
    long selected = mostVotes * 2 > voters && hostiles.Contains(majorityId) ? majorityId : bestId;
    ResetSelection();
    if (selected == 0 || !wcSetFocus(Me, selected, 0)) return none;
    // Never steer or fire on a requested focus until WeaponCore confirms it.
    var acquired = wcFocus(Me.CubeGrid.EntityId, 0);
    if (acquired.IsEmpty() || acquired.EntityId != selected) return none;
    confirmedId = selected;
    lastConfirmed = combatClock;
    return acquired;
}

void UpdateAim(bool scan)
{
    if (!Ready(remote) || remote.IsAutoPilotEnabled)
    {
        Fail("Aim needs a working remote with autopilot off");
        return;
    }
    MyDetectedEntityInfo focus = new MyDetectedEntityInfo();
    try
    {
        if (wcFocus == null) LoadFocus();
        if (wcFocus != null)
        {
            focus = wcFocus(Me.CubeGrid.EntityId, 0);
            focus = AutoFocus(focus, scan);
        }
    }
    catch
    {
        wcFocus = null;
        ResetSelection();
        focus = new MyDetectedEntityInfo();
    }
    Vector3D offset = focus.Position - remote.GetPosition();
    double distance2 = offset.LengthSquared();
    bool home = focus.IsEmpty() || focus.EntityId == 0 || !Finite(distance2) || distance2 < 1e-8;
    long nextId = home ? 0 : focus.EntityId;
    if (nextId != aimId || home != returningHome) ReleaseAim();
    if (home)
    {
        if (confirmedId != 0 || aimHome == Vector3D.Zero) return;
        offset = aimHome;
    }
    else if (projectileSpeed > 0)
    {
        // Solve |offset + relativeVelocity * t| = projectileSpeed * t.
        Vector3D velocity = (Vector3D)focus.Velocity - remote.GetShipVelocities().LinearVelocity;
        double closing = -Vector3D.Dot(offset, velocity);
        double discriminant = closing * closing + distance2 *
            (projectileSpeed * projectileSpeed - velocity.LengthSquared());
        double divisor = closing + Math.Sqrt(Math.Max(0, discriminant));
        if (discriminant >= 0 && divisor > 1e-8) offset += velocity * (distance2 / divisor);
    }
    MatrixD basis = remote.WorldMatrix;
    Vector3D local = Vector3D.TransformNormal(offset, MatrixD.Transpose(basis));
    double lateral = Math.Sqrt(local.X * local.X + local.Y * local.Y);
    double angle = Math.Atan2(lateral, -local.Z);
    if (!Finite(angle) || !Finite(local.LengthSquared()) || local.LengthSquared() < 1e-8)
    {
        ReleaseAim();
        return;
    }
    // Release within 0.25 degrees. Re-engage beyond 0.5 degrees to avoid chatter.
    if (home && angle <= (returningHome ? .25 : .5) * Math.PI / 180)
    {
        if (returningHome) ReleaseAim();
        return;
    }
    double pitch = lateral > 1e-8 ? angle * local.Y / lateral : 0;
    double yaw = lateral > 1e-8 ? angle * local.X / lateral : angle;
    double dt = returningHome || aimId != 0 ? Runtime.TimeSinceLastRun.TotalSeconds : 0;
    double roll = 0;
    foreach (var seat in controllers)
        if (Local(seat) && seat.IsUnderControl)
        {
            roll = seat.RollIndicator * 3;
            if (seat.IsMainCockpit) break;
        }
    Vector3D command = new Vector3D(-AimRate(pitch, lastPitch, dt), AimRate(yaw, lastYaw, dt), roll);
    Vector3D world = Vector3D.TransformNormal(command, basis);
    if (!Finite(world.LengthSquared())) { ReleaseAim(); return; }
    lastPitch = pitch;
    lastYaw = yaw;
    aimId = nextId;
    returningHome = home;
    foreach (var gyro in gyros)
    {
        if (!Ready(gyro))
        {
            if (aimedGyros.Remove(gyro) && Local(gyro)) gyro.GyroOverride = false;
            continue;
        }
        if (gyro.GyroOverride && !aimedGyros.Contains(gyro)) continue;
        Vector3D input = Vector3D.TransformNormal(world, MatrixD.Transpose(gyro.WorldMatrix));
        gyro.Pitch = (float)input.X;
        gyro.Yaw = (float)input.Y;
        gyro.Roll = (float)input.Z;
        if (!gyro.GyroOverride) gyro.GyroOverride = true;
        aimedGyros.Add(gyro);
    }
    if (aimedGyros.Count == 0)
    {
        Fail("No free working gyro");
        return;
    }

    // Use the remote's angular error to the same lead solution used for steering.
    if (!home && nextId == confirmedId && nextId > 0 && weaponsEnabled != false && angle <= .25 * Math.PI / 180)
        UpdateAutoFire(focus);
    else if (firing) CancelAutoFire();
}

void LoadFocus()
{
    var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
    var api = property == null ? null : property.GetValue(Me);
    if (api != null) BindSelection(api);
    if (api != null && api.ContainsKey("GetAiFocus"))
        wcFocus = api["GetAiFocus"] as Func<long, int, MyDetectedEntityInfo>;
}

void DirectFlight(Vector3D direction, double distance)
{
    MatrixD world = remote.WorldMatrix;
    MatrixD inverse = MatrixD.Transpose(world);
    double mass = remote.CalculateShipMass().PhysicalMass;
    if (mass <= 0)
    {
        Fail("Invalid ship mass");
        return;
    }

    Vector3D forward = world.Forward;
    Vector3D cross = Vector3D.Cross(forward, direction);
    double dot = MathHelper.Clamp(Vector3D.Dot(forward, direction), -1, 1);
    double angle = Math.Acos(dot);
    Vector3D rotation = cross.LengthSquared() > 1e-10
        ? Vector3D.Normalize(cross) * Math.Min(angle * 2, 1.5)
        : dot < 0 ? world.Up * 1.5 : Vector3D.Zero;
    int workingGyros = 0;
    foreach (var gyro in gyros)
    {
        if (!Ready(gyro)) continue;
        Vector3D local = Vector3D.TransformNormal(rotation, MatrixD.Transpose(gyro.WorldMatrix));
        gyro.Pitch = (float)-local.X;
        gyro.Yaw = (float)-local.Y;
        gyro.Roll = (float)-local.Z;
        gyro.GyroOverride = true;
        workingGyros++;
    }
    if (workingGyros == 0)
    {
        Fail("No working gyros");
        return;
    }

    for (int i = 0; i < axes.Length; i++)
    {
        capacity[i] = 0;
        foreach (var thrust in axes[i])
            if (Ready(thrust)) capacity[i] += thrust.MaxEffectiveThrust;
    }
    double braking = capacity[4] / mass;
    if (capacity[5] <= 0 || braking <= 0)
    {
        Fail("No forward or braking thrust");
        return;
    }

    Vector3D velocity = remote.GetShipVelocities().LinearVelocity;
    double remaining = Math.Max(0, distance - radius + Math.Min(5, radius * 0.1));
    double desiredSpeed = engage ? speed : Math.Min(speed, Math.Sqrt(2 * braking * remaining) * 0.7);
    // Limit acceleration while turning so the ship does not fly sideways at full speed.
    desiredSpeed *= Math.Max(0, dot);
    Vector3D acceleration = (direction * desiredSpeed - velocity) * 1.5;
    Vector3D force = Vector3D.TransformNormal(acceleration * mass, inverse);
    remote.DampenersOverride = false;
    ApplyAxis(0, force.X);
    ApplyAxis(2, force.Y);
    ApplyAxis(4, force.Z);
}

void ApplyAxis(int axis, double force)
{
    for (int i = axis; i < axis + 2; i++)
    {
        double demand = i == axis ? force : -force;
        float fraction = capacity[i] > 0
            ? (float)MathHelper.Clamp(demand / capacity[i], 0, 1) : 0;
        foreach (var thrust in axes[i])
            if (Local(thrust) && Math.Abs(thrust.ThrustOverridePercentage - fraction) > 0.0001)
                thrust.ThrustOverridePercentage = fraction;
    }
}

void Report(bool force)
{
    string text = mode.ToString();
    if (mode == Mode.Return) text = "Returning to guard position";
    else if (mode == Mode.Guard)
        text = "Guard" + (returningHome ? " returning home" : aimId == 0 ? " waiting for focus" : " tracking " + aimId);
    else if (mode == Mode.Transit && Local(remote))
        text = (engage ? "Approaching target" : "Positioning") + " (" +
            (Vector3D.Distance(remote.GetPosition(), target) / 1000).ToString("0.0") + " km)";
    else if (mode == Mode.Holding) text = "Holding position";
    else if (mode == Mode.Combat)
        text = Local(combat) && combat.SearchEnemyComponent.FoundEnemyId.HasValue
            ? "Engaging enemy" : "Combat AI active";
    else if (mode == Mode.Fault) text = "Fault: " + fault;
    if ((force || hudAge >= 1) && beaconStatus && Local(beacon))
    {
        string hud = mode.ToString();
        if (mode == Mode.Transit) hud = engage ? "Approaching" : "Positioning";
        else if (mode == Mode.Combat && Local(combat) && combat.SearchEnemyComponent.FoundEnemyId.HasValue)
            hud = firing ? "Firing" : "Engaging";
        if (beaconPrefix.Length > 0) hud = beaconPrefix + " " + hud;
        if (hud != lastHud)
        {
            beacon.HudText = hud;
            lastHud = hud;
        }
        hudAge = 0;
    }
    Echo(text);
    Echo("Weapons: " + weapons.Count + " / " + (weaponsEnabled.HasValue ? (weaponsEnabled.Value ? "On" : "Off") : "Unchanged"));
    if (weaponStatus != "") Echo(weaponStatus);
    if (firing) Echo("Autofire salvo pending");
    if (autoFireStatus != "") Echo(autoFireStatus);
    if (callbackStatus != "") Echo(callbackStatus);
    if (beaconStatus && !Local(beacon)) Echo("Beacon unavailable");
    Echo("Previous run " + Runtime.LastRunTimeMs.ToString("0.000") + " ms");
    Echo(Runtime.CurrentInstructionCount + " / " + Runtime.MaxInstructionCount + " instructions");
}
