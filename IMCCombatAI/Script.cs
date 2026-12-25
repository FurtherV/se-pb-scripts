const string Version = "1.1.0";

// IMCCombatAI
// stop    Cancel the current order and enable dampeners.
// IGC     Send the string "stop" on the configured tag to stop remotely.
// reload  Reload CustomData and rediscover blocks while idle.
// status  Report the current task.
// weapons on|off  Enable or disable all local weapons (also via IGC).

const string Section = "IMCCombatAI";
const string Callback = "igc";
const string AutoFirePrefix = "IMCCombatAI.AutoFire.";
const string CallbackSection = "IMCCombatAI.Callbacks";
const int MessageBudget = 32;
enum Mode { Idle, Transit, Braking, Holding, Combat, Fault }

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
readonly string[] callbackNames = { "Idle", "Transit", "Braking", "Holding", "Combat", "Fault", "CommandChanged" };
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
                if (firstRun) break;
                if (mode == Mode.Idle || mode == Mode.Holding || mode == Mode.Fault) Reload();
                else Echo("Stop before reloading.");
                break;
        }
    }

    bool received = false;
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
        if (message.Data is MyTuple<Vector3D, double, bool, Vector3D>)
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
        bool changed = !hasOrder || target != nextTarget || radius != nextRadius ||
            engage != nextEngage || approachOffset != nextApproach;
        target = nextTarget;
        approachOffset = nextApproach;
        radius = nextRadius;
        engage = nextEngage;
        hasOrder = true;
        AcceptOrder();
        if (changed && hasOrder) TriggerCallback("CommandChanged");
    }
    if (mode == Mode.Transit || mode == Mode.Braking) Navigate();
    if (mode == Mode.Combat && (!Ready(remote) || !Ready(flight) || !Ready(combat)))
        Fail("Combat blocks unavailable");
    if (autoFireRetry && (source & UpdateType.Update100) != 0) LoadAutoFire();
    if (weaponRetry && (source & UpdateType.Update100) != 0) LoadWeapons();
    if (mode == Mode.Combat && weaponsEnabled != false) UpdateAutoFire();

    Runtime.UpdateFrequency = mode == Mode.Transit || mode == Mode.Braking
        ? UpdateFrequency.Update10 : mode == Mode.Combat
            ? (firing ? UpdateFrequency.Update10 : UpdateFrequency.Update100) : UpdateFrequency.None;
    if (autoFireRetry || weaponRetry) Runtime.UpdateFrequency |= UpdateFrequency.Update100;
    if (IGC.UnicastListener.HasPendingMessage || (listener != null && listener.HasPendingMessage))
        Runtime.UpdateFrequency |= UpdateFrequency.Once;
    else discardOrders = false;
    Report(firstRun || localCommand || previous != mode || previousEngage != engage);
}

void Stop()
{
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
    MyIniParseResult result;
    if (!settings.TryParse(Me.CustomData, out result))
    {
        Fail("Invalid CustomData");
        return;
    }
    LoadCallbacks();
    string flightMode = settings.Get(Section, "FlightMode").ToString("Remote");
    direct = flightMode.Equals("Override", StringComparison.OrdinalIgnoreCase);
    if (!direct && !flightMode.Equals("Remote", StringComparison.OrdinalIgnoreCase))
    {
        Fail("Invalid FlightMode");
        return;
    }
    speed = settings.Get(Section, "SpeedLimit").ToSingle(500);
    if (!Finite(speed) || speed <= 0)
    {
        Fail("Invalid SpeedLimit");
        return;
    }
    collision = settings.Get(Section, "CollisionAvoidance").ToBoolean(true);
    beaconStatus = settings.Get(Section, "BeaconStatus").ToBoolean(true);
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
    settings.SetComment(Section, "Address", "Read-only. Generated from this programmable block's IGC address.");
    LoadAutoFire();
    LoadWeapons();
    Me.CustomData = settings.ToString();
    if (listener != null && listener.Tag != tag) IGC.DisableBroadcastListener(listener);
    listener = IGC.RegisterBroadcastListener(tag);
    listener.SetMessageCallback(Callback);

    remotes.Clear(); flights.Clear(); combats.Clear(); beacons.Clear(); gyros.Clear(); thrusters.Clear();
    GridTerminalSystem.GetBlocksOfType(remotes, Local);
    GridTerminalSystem.GetBlocksOfType(flights, Local);
    GridTerminalSystem.GetBlocksOfType(combats, Local);
    GridTerminalSystem.GetBlocksOfType(beacons, b => Local(b) && (beaconName == "" || b.CustomName == beaconName));
    GridTerminalSystem.GetBlocksOfType(gyros, Local);
    GridTerminalSystem.GetBlocksOfType(thrusters, Local);
    remote = remotes.Count == 1 ? remotes[0] : null;
    flight = flights.Count == 1 ? flights[0] : null;
    combat = combats.Count == 1 ? combats[0] : null;
    beacon = beacons.Count == 1 ? beacons[0] : null;
    lastHud = "";
    if (beaconStatus && Local(beacon)) beacon.Enabled = true;
    if (!Local(remote) || !Local(flight) || !Local(combat))
    {
        Fail("Need one remote, flight and combat block");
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
    EnterMode(Mode.Idle);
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
    mode = next;
    modeEntered = true;
    TriggerCallback(next.ToString());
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
    foreach (var gyro in gyros)
        if (Local(gyro)) gyro.GyroOverride = false;
    foreach (var thrust in thrusters)
        if (Local(thrust)) thrust.ThrustOverridePercentage = 0;
    waypointSet = false;
}

void LoadWeapons()
{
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
        GridTerminalSystem.GetBlocksOfType(weapons, block =>
        {
            if (!Local(block)) return false;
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
        settings.Set(template, "WeaponGroup", "");
        settings.Set(template, "PeriodSeconds", 15);
        settings.Set(template, "MinRange", 1000);
        settings.Set(template, "MaxRange", 0);
        iniSections.Add(template);
    }

    try
    {
        var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
        var api = property == null ? null : property.GetValue(Me);
        bool waitingForWeapons = false;
        foreach (string section in iniSections)
        {
            if (!section.StartsWith(AutoFirePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string name = settings.Get(section, "WeaponGroup").ToString("").Trim();
            if (name.Length == 0) continue;
            if (api == null)
            {
                autoFireStatus = "Waiting for WeaponCore API";
                autoFireRetry = true;
                return;
            }
            wcFocus = (Func<long, int, MyDetectedEntityInfo>)api["GetAiFocus"];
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

bool ValidFireTarget(AutoFireGroup group, AutoFireWeapon weapon, long focusId)
{
    if (!Ready(weapon.Block)) return false;
    foreach (int part in weapon.Parts)
    {
        var actual = wcTarget(weapon.Block, part);
        if (actual.IsEmpty() || actual.EntityId != focusId ||
            actual.Relationship != MyRelationsBetweenPlayerAndBlock.Enemies) return false;
        double distance = Vector3D.Distance(weapon.Block.GetPosition(), actual.Position);
        double max = wcRange(weapon.Block, part);
        if (group.MaxRange > 0) max = Math.Min(max, group.MaxRange);
        if (distance < group.MinRange || distance > max) return false;
    }
    return true;
}

void UpdateAutoFire()
{
    if (autoFireGroups.Count == 0) return;
    try
    {
        long enemy = combat.SearchEnemyComponent.FoundEnemyId ?? 0;
        var focus = wcFocus(Me.CubeGrid.EntityId, 0);
        long focusId = focus.IsEmpty() ? 0 : focus.EntityId;
        if (enemy == 0 || focusId == 0 || enemy != fireEnemyId || focusId != fireFocusId)
        {
            CancelAutoFire();
            fireEnemyId = enemy;
            fireFocusId = focusId;
            return;
        }

        firing = false;
        foreach (var group in autoFireGroups)
        {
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
                        if (invalid || !ValidFireTarget(group, weapon, focusId))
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
                if (!ValidFireTarget(group, weapon, focusId)) continue;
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
    if (!Ready(remote) || !Local(flight) || !Local(combat))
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
        else if (mode != Mode.Holding || remote.GetShipSpeed() > 0.5)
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
            if (distance <= radius) EnterMode(Mode.Holding);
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
    if (mode == Mode.Transit && Local(remote))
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
