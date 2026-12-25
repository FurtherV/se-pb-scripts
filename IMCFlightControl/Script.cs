const string Version = "1.2.0";

// IMCFlightControl commands
// cruise [forward|backward|up|down|left|right]  Cruise in cockpit-relative direction (default forward).
// disarm       End cruise and turn dampeners on.
// coast        Fly forward while maintaining minimum terrain clearance.
// tunnel       Hold attitude and advance at 5 m/s.
// ascend       Climb away from gravity at the configured override.
// stop         Clear overrides, enable thrusters, and turn dampeners on.
// reload       Apply CustomData changes and rediscover blocks while idle.

const string StateSection = "IMCFlightControl.State";
const string StateBegin = "[IMCFlightControl.State]";
const string StateEnd = "[/IMCFlightControl.State]";
const string Settings = "IMCFlightControl";
const double GravityLimit = 0.0001;
readonly List<IMyGyro> gyros = new List<IMyGyro>();
MatrixD tunnelAttitude;
Vector3D tunnelIntegral;
bool tunnelLocked;
bool tunnelGyros;
readonly List<IMyThrust> thrusters = new List<IMyThrust>();
readonly List<IMyThrust> ascentDisabled = new List<IMyThrust>();
readonly List<IMyShipController> controllers = new List<IMyShipController>();
readonly MyIni customData = new MyIni();
readonly double[] capacity = new double[6];
readonly double[] coastProjection = new double[6];
readonly double[] coastOverride = new double[6];
double coastElevation;
readonly double[] electricCapacity = new double[6];
readonly Dictionary<string, string> fuelBySubtype = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
float cruiseOverride = .15f;
float ascentOverride = .30f;
bool electricAscent;
bool cruiseHydrogen;
string cruiseDirection = "forward";
double cruiseSampleAge;
double cacheAge;
IMyShipController cockpit;
string mode = "Idle";
string status = "Ready";
Vector3D lastPosition;
Vector3D checkpoint;
bool hasCheckpoint;
bool acquiredPlanet;
bool needsBrake;
bool restartBrake;
bool initialized;
int activeAxis = -1;
double clearance = 10000;
double displacement = 6000;
double checkpointAge;
double zeroGravity;
int brakeIndex = -1;
bool enableThrustersDuringBrake;

public Program()
{
    Runtime.UpdateFrequency = UpdateFrequency.Once;
}

public void Main(string argument, UpdateType source)
{
    Echo("IMCFlightControl v" + Version);
    if (!initialized)
    {
        ReadState();
        restartBrake = needsBrake;
        Reload();
        lastPosition = hasCheckpoint ? checkpoint : Me.GetPosition();
        initialized = true;
    }
    double elapsed = Runtime.TimeSinceLastRun.TotalSeconds;
    Vector3D position = Me.GetPosition();
    bool jumped = Vector3D.DistanceSquared(position, lastPosition) >= displacement * displacement;
    lastPosition = position;
    checkpointAge += elapsed;
    if (jumped)
    {
        BeginBrake("Displacement detected", true);
        restartBrake = false;
        Checkpoint(position);
    }
    else if (restartBrake && brakeIndex < 0)
    {
        restartBrake = false;
        BeginBrake("Restart brake", true);
    }
    else if (!hasCheckpoint || Vector3D.DistanceSquared(position, checkpoint) >= 1000000 ||
             (checkpointAge >= 30 && position != checkpoint))
    {
        Checkpoint(position);
    }

    if (brakeIndex >= 0)
    {
        for (int count = 0; count < 64 && brakeIndex < thrusters.Count; count++, brakeIndex++)
        {
            IMyThrust thrust = thrusters[brakeIndex];
            if (!Local(thrust)) continue;
            if (thrust.ThrustOverridePercentage != 0) thrust.ThrustOverridePercentage = 0;
            if (enableThrustersDuringBrake && !thrust.Enabled) thrust.Enabled = true;
        }
        if (brakeIndex == thrusters.Count)
        {
            brakeIndex = -1;
            needsBrake = false;
            WriteState();
        }
    }

    if (brakeIndex < 0)
    {
        if (!jumped) Command(argument.Trim().ToLowerInvariant());
        if (brakeIndex < 0) MonitorFlight(elapsed);
    }
    Runtime.UpdateFrequency = mode != "Idle" || brakeIndex >= 0
        ? UpdateFrequency.Update10 : UpdateFrequency.Update100;
    Echo(mode + " | " + status);
    Echo("Previous run " + Runtime.LastRunTimeMs.ToString("0.000") + " ms");
    Echo(Runtime.CurrentInstructionCount + " / " + Runtime.MaxInstructionCount + " instructions");
}

bool Local(IMyTerminalBlock block)
{
    return block != null && !block.Closed && block.CubeGrid == Me.CubeGrid;
}

void Reload()
{
    if (ParseCustomData())
    {
        clearance = Positive(customData.Get(Settings, "ClearanceMeters").ToDouble(), 10000);
        displacement = Positive(customData.Get(Settings, "DisplacementMeters").ToDouble(), 6000);
        cruiseOverride = ReadOverride("CruiseOverridePercent", 15, 30);
        ascentOverride = ReadOverride("AscentOverridePercent", 30, 100);
        if (!customData.ContainsKey(Settings, "ClearanceMeters"))
            customData.Set(Settings, "ClearanceMeters", 10000);
        if (!customData.ContainsKey(Settings, "DisplacementMeters"))
            customData.Set(Settings, "DisplacementMeters", 6000);
        SaveCustomData();
    }
    else
    {
        status = "CustomData is invalid INI";
    }
    RefreshFlightBlocks();
}

float ReadOverride(string key, int defaultPercent, int maxPercent)
{
    if (!customData.ContainsKey(Settings, key)) customData.Set(Settings, key, defaultPercent);
    double percent = Positive(customData.Get(Settings, key).ToDouble(), defaultPercent);
    return (float)(Math.Min(maxPercent, percent) / 100);
}

void RefreshFlightBlocks()
{
    FindCockpit();
    GridTerminalSystem.GetBlocksOfType(thrusters, Local);
    fuelBySubtype.Clear();
    foreach (var thrust in thrusters)
    {
        string subtype = thrust.BlockDefinition.SubtypeName;
        if (fuelBySubtype.ContainsKey(subtype)) continue;
        string fuel = customData.Get("IMCFlightControl.ThrusterFuel", subtype).ToString().Trim().ToLowerInvariant();
        if (fuel != "ion" && fuel != "hydrogen" && fuel != "atmospheric")
        {
            fuel = (subtype.IndexOf("Hydrogen", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    subtype.IndexOf("_Hydro_", StringComparison.OrdinalIgnoreCase) >= 0) ? "hydrogen"
                : subtype.IndexOf("Atmospheric", StringComparison.OrdinalIgnoreCase) >= 0 ? "atmospheric"
                : subtype.IndexOf("Ion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  subtype.IndexOf("BlockSmallThrust", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  subtype.IndexOf("BlockLargeThrust", StringComparison.OrdinalIgnoreCase) >= 0 ? "ion" : "";
        }
        fuelBySubtype[subtype] = fuel;
    }
    cacheAge = 0;
}

string Fuel(IMyThrust thrust)
{
    return fuelBySubtype[thrust.BlockDefinition.SubtypeName];
}

bool Usable(IMyThrust thrust)
{
    return Local(thrust) && thrust.IsWorking && thrust.MaxEffectiveThrust > 0;
}

bool PushesCruiseDirection(IMyThrust thrust)
{
    Vector3D direction;
    switch (cruiseDirection)
    {
        case "backward": direction = cockpit.WorldMatrix.Backward; break;
        case "up": direction = cockpit.WorldMatrix.Up; break;
        case "down": direction = cockpit.WorldMatrix.Down; break;
        case "left": direction = cockpit.WorldMatrix.Left; break;
        case "right": direction = cockpit.WorldMatrix.Right; break;
        default: direction = cockpit.WorldMatrix.Forward; break;
    }
    return Vector3D.Dot(thrust.WorldMatrix.Backward, direction) > .99;
}

double Positive(double value, double fallback)
{
    return value > 0 && !double.IsInfinity(value) ? value : fallback;
}

void FindCockpit()
{
    GridTerminalSystem.GetBlocksOfType(controllers, b => Local(b) && b.IsMainCockpit);
    cockpit = controllers.Count == 1 ? controllers[0] : null;
}

void Command(string command)
{
    if (command.Length == 0) return;
    if (command == "stop")
    {
        BeginBrake("Stop commanded", true);
        return;
    }
    if (command == "disarm" && mode == "Cruise")
    {
        BeginBrake("Cruise disarmed", true, false);
        return;
    }
    if (command == "reload" && mode == "Idle")
    {
        status = "Settings reloaded";
        Reload();
        return;
    }
    string direction = "forward";
    if (command.StartsWith("cruise ", StringComparison.Ordinal))
    {
        direction = command.Substring("cruise ".Length).Trim();
        if (direction != "forward" && direction.EndsWith("ward", StringComparison.Ordinal))
            direction = direction.Substring(0, direction.Length - "ward".Length);
        if (direction == "back") direction = "backward";
        if (direction != "forward" && direction != "backward" &&
            direction != "up" && direction != "down" && direction != "left" && direction != "right")
        {
            status = "Cruise direction: forward, backward, up, down, left, right";
            return;
        }
        command = "cruise";
    }
    if ((command != "cruise" && command != "ascend" && command != "tunnel" && command != "coast") || mode != "Idle")
    {
        status = "Command unavailable";
        return;
    }
    RefreshFlightBlocks();
    if (!Local(cockpit) || !cockpit.IsWorking || !cockpit.IsUnderControl ||
        (command == "ascend" && cockpit.GetNaturalGravity().LengthSquared() <= GravityLimit * GravityLimit))
    {
        status = "Need occupied main cockpit and gravity for ascent";
        return;
    }
    foreach (var thrust in thrusters)
    {
        if (thrust.ThrustOverridePercentage == 0) continue;
        status = "Clear existing overrides before starting assist";
        return;
    }
    double elevation;
    bool nearPlanet = cockpit.TryGetPlanetElevation(MyPlanetElevation.Surface, out elevation);
    if (command == "cruise")
    {
        if (nearPlanet && elevation <= clearance)
        {
            status = "Already inside approach clearance";
            return;
        }
        cruiseDirection = direction;
        cruiseHydrogen = false;
        cruiseSampleAge = 0;
    }
    if (command == "coast")
    {
        if (!nearPlanet || cockpit.GetNaturalGravity().LengthSquared() <= GravityLimit * GravityLimit)
        {
            status = "Coast requires surface elevation and natural gravity";
            return;
        }
        coastElevation = elevation;
    }
    if (command == "tunnel")
    {
        GridTerminalSystem.GetBlocksOfType(gyros, Local);
        bool working = false;
        foreach (var gyro in gyros)
        {
            if (gyro.GyroOverride)
            {
                status = "Clear existing gyro overrides before starting tunnel";
                return;
            }
            working |= gyro.IsWorking;
        }
        if (!working)
        {
            status = "Need working gyros";
            return;
        }
        tunnelAttitude = cockpit.WorldMatrix;
        tunnelIntegral = Vector3D.Zero;
        tunnelLocked = false;
        tunnelGyros = true;
    }
    mode = command == "coast" ? "Coast" : command == "tunnel" ? "Tunnel" : command == "cruise" ? "Cruise" : "Ascent";
    needsBrake = true;
    acquiredPlanet = nearPlanet;
    zeroGravity = 0;
    WriteState();
    status = "Armed";
}

void BeginBrake(string reason, bool dampen, bool enableThrusters = true)
{
    RestoreAscentThrusters();
    if (tunnelGyros)
    {
        if (mode != "Tunnel") GridTerminalSystem.GetBlocksOfType(gyros, Local);
        foreach (var gyro in gyros)
            if (Local(gyro) && gyro.GyroOverride) gyro.GyroOverride = false;
        tunnelGyros = false;
    }
    mode = "Idle";
    acquiredPlanet = false;
    activeAxis = -1;
    needsBrake = true;
    WriteState();
    FindCockpit();
    if (dampen && Local(cockpit)) cockpit.DampenersOverride = true;
    GridTerminalSystem.GetBlocksOfType(thrusters, Local);
    enableThrustersDuringBrake = dampen && enableThrusters;
    brakeIndex = 0;
    status = dampen && !Local(cockpit) ? reason + " | Main cockpit unavailable" : reason;
}

void MonitorFlight(double elapsed)
{
    cacheAge += elapsed;
    if (mode == "Idle" && cacheAge >= 5) RefreshFlightBlocks();
    if (mode == "Idle") return;
    if (!Local(cockpit) || !cockpit.IsWorking)
    {
        BeginBrake("Main cockpit lost", true);
        return;
    }
    if (!cockpit.IsUnderControl)
    {
        BeginBrake("Pilot lost", true);
        return;
    }
    if (mode == "Coast")
    {
        FlyCoast(elapsed);
        return;
    }
    if (mode == "Tunnel")
    {
        FlyTunnel(elapsed);
        return;
    }
    if (mode == "Ascent")
    {
        FlyAscent(elapsed);
        return;
    }
    double elevation;
    if (cockpit.TryGetPlanetElevation(MyPlanetElevation.Surface, out elevation))
    {
        acquiredPlanet = true;
        if (elevation <= clearance)
        {
            BeginBrake("Approach clearance reached", true);
            return;
        }
    }
    else if (acquiredPlanet)
    {
        BeginBrake("Surface elevation lost", true);
        return;
    }
    if (mode == "Cruise") FlyCruise(elapsed);
}

void FlyCoast(double elapsed)
{
    double elevation;
    Vector3D gravity = cockpit.GetNaturalGravity();
    double magnitude = gravity.Length();
    if (magnitude <= GravityLimit || !cockpit.TryGetPlanetElevation(MyPlanetElevation.Surface, out elevation))
    {
        BeginBrake("Coast terrain unavailable", true);
        return;
    }

    Vector3D outward = -gravity / magnitude;
    double mass = cockpit.CalculateShipMass().PhysicalMass;
    Vector3D velocity = cockpit.GetShipVelocities().LinearVelocity;
    double radialSpeed = Vector3D.Dot(velocity, outward);
    // Include rising terrain in the estimated closing speed.
    double surfaceSpeed = elapsed > 0 && elapsed <= 0.5
        ? (elevation - coastElevation) / elapsed : radialSpeed;
    coastElevation = elevation;
    double closingSpeed = Math.Max(0, -Math.Min(radialSpeed, surfaceSpeed));

    Array.Clear(capacity, 0, capacity.Length);
    foreach (var thrust in thrusters)
    {
        if (Usable(thrust))
            capacity[(int)thrust.Orientation.Forward] += thrust.MaxEffectiveThrust;
    }

    MatrixD gridWorld = Me.CubeGrid.WorldMatrix;
    double outwardCapacity = 0;
    for (int axis = 0; axis < capacity.Length; axis++)
    {
        Vector3D direction = Vector3D.TransformNormal(
            Base6Directions.GetVector(Base6Directions.GetOppositeDirection((Base6Directions.Direction)axis)), gridWorld);
        coastProjection[axis] = Vector3D.Dot(direction, outward);
        outwardCapacity += capacity[axis] * Math.Max(0, coastProjection[axis]);
        coastOverride[axis] = 0;
    }

    int forwardAxis = (int)Base6Directions.GetOppositeDirection(cockpit.Orientation.Forward);
    double liftAcceleration = mass > 0 ? outwardCapacity / mass - magnitude : 0;
    if (liftAcceleration <= 0 || capacity[forwardAxis] <= 0)
    {
        BeginBrake("Coast insufficient lift or forward thrust", true);
        return;
    }

    // Reserve room to arrest downward motion before the minimum elevation.
    double margin = 100 + velocity.Length() * 2;
    double stoppingDistance = closingSpeed * closingSpeed / (2 * liftAcceleration);
    bool recovering = elevation - displacement <= margin + stoppingDistance;
    double targetSpeed = recovering
        ? Math.Min(20, Math.Max(0, (displacement + margin - elevation) * 0.2))
        : -Math.Sqrt(2 * liftAcceleration * Math.Max(0, elevation - displacement - margin)) * 0.5;
    double radialAcceleration = Math.Max(0, Math.Min(liftAcceleration,
        (targetSpeed - Math.Min(radialSpeed, surfaceSpeed)) * 0.8));
    double requiredLift = mass * (magnitude + radialAcceleration);

    // Prioritize lift over propulsion. In recovery, suspend forward thrust
    // unless it contributes to climbing away from the surface.
    double forwardFraction = recovering && coastProjection[forwardAxis] <= 0 ? 0 : cruiseOverride;
    if (coastProjection[forwardAxis] < 0)
    {
        double inwardForce = -coastProjection[forwardAxis] * capacity[forwardAxis];
        forwardFraction = Math.Min(forwardFraction, Math.Max(0, outwardCapacity - requiredLift) / inwardForce);
    }
    coastOverride[forwardAxis] = forwardFraction;
    double forwardLift = capacity[forwardAxis] * coastProjection[forwardAxis] * forwardFraction;
    double remainingCapacity = outwardCapacity - Math.Max(0, forwardLift);
    double liftFraction = remainingCapacity > 0
        ? Math.Min(1, Math.Max(0, requiredLift - forwardLift) / remainingCapacity) : 0;
    for (int axis = 0; axis < capacity.Length; axis++)
    {
        if (coastProjection[axis] > 0)
            coastOverride[axis] += (1 - coastOverride[axis]) * liftFraction;
    }

    if (cockpit.DampenersOverride) cockpit.DampenersOverride = false;
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust)) continue;
        float desired = Usable(thrust) ? (float)coastOverride[(int)thrust.Orientation.Forward] : 0;
        if (Math.Abs(thrust.ThrustOverridePercentage - desired) > 0.0001)
            thrust.ThrustOverridePercentage = desired;
    }
    status = (recovering ? "Recovering clearance" : "Coasting") + " | " +
        elevation.ToString("0") + " m / " + displacement.ToString("0") + " m minimum";
}

void FlyTunnel(double elapsed)
{
    MatrixD world = cockpit.WorldMatrix;
    var velocities = cockpit.GetShipVelocities();
    Vector3D error = (Vector3D.Cross(world.Forward, tunnelAttitude.Forward) +
        Vector3D.Cross(world.Up, tunnelAttitude.Up) +
        Vector3D.Cross(world.Right, tunnelAttitude.Right)) * 0.5;
    Vector3D rotation = error * 3 - velocities.AngularVelocity * 0.5;
    bool working = false;
    foreach (var gyro in gyros)
    {
        if (!Local(gyro) || !gyro.IsWorking) continue;
        Vector3D local = Vector3D.TransformNormal(rotation, MatrixD.Transpose(gyro.WorldMatrix));
        gyro.Pitch = (float)-local.X;
        gyro.Yaw = (float)-local.Y;
        gyro.Roll = (float)-local.Z;
        gyro.GyroOverride = true;
        working = true;
    }
    if (!working)
    {
        BeginBrake("Tunnel gyros lost", true);
        return;
    }

    // Wait for attitude and rotation to settle before advancing.
    double alignment = Math.Min(Vector3D.Dot(world.Forward, tunnelAttitude.Forward),
        Vector3D.Dot(world.Up, tunnelAttitude.Up));
    tunnelLocked = alignment > (tunnelLocked ? 0.995 : 0.9998) &&
        velocities.AngularVelocity.LengthSquared() < (tunnelLocked ? 0.04 : 0.0025);
    if (!tunnelLocked) tunnelIntegral = Vector3D.Zero;
    Vector3D target = tunnelLocked ? tunnelAttitude.Forward * 5 : Vector3D.Zero;
    Vector3D velocityError = target - velocities.LinearVelocity;
    double dt = Math.Max(0, Math.Min(elapsed, 0.25));
    tunnelIntegral += velocityError * dt * 0.15;
    double integralLength = tunnelIntegral.Length();
    if (integralLength > 1) tunnelIntegral /= integralLength;
    Vector3D acceleration = velocityError * 0.8 + tunnelIntegral;
    double accelerationLength = acceleration.Length();
    if (accelerationLength > 1) acceleration /= accelerationLength;
    double mass = cockpit.CalculateShipMass().PhysicalMass;
    Vector3D force = (acceleration - cockpit.GetNaturalGravity()) * mass;

    Array.Clear(capacity, 0, capacity.Length);
    foreach (var thrust in thrusters)
    {
        if (!Usable(thrust)) continue;
        capacity[(int)thrust.Orientation.Forward] += thrust.MaxEffectiveThrust;
    }
    int forwardAxis = (int)Base6Directions.GetOppositeDirection(cockpit.Orientation.Forward);
    int reverseAxis = (int)Base6Directions.GetOppositeDirection((Base6Directions.Direction)forwardAxis);
    if (mass <= 0 || capacity[forwardAxis] <= 0 || capacity[reverseAxis] <= 0)
    {
        BeginBrake("Tunnel needs forward and braking thrust", true);
        return;
    }

    if (cockpit.DampenersOverride) cockpit.DampenersOverride = false;
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust)) continue;
        int axis = (int)thrust.Orientation.Forward;
        float desired = Usable(thrust) && capacity[axis] > 0
            ? (float)MathHelper.Clamp(Vector3D.Dot(force, thrust.WorldMatrix.Backward) / capacity[axis], 0, 1)
            : 0;
        if (Math.Abs(thrust.ThrustOverridePercentage - desired) > 0.0001)
            thrust.ThrustOverridePercentage = desired;
    }
    status = (tunnelLocked ? "Advancing" : "Stabilizing") + " | " +
        Vector3D.Dot(velocities.LinearVelocity, tunnelAttitude.Forward).ToString("0.0") + " / 5 m/s";
}

void FlyCruise(double elapsed)
{
    if (!cockpit.DampenersOverride) cockpit.DampenersOverride = true;
    Array.Clear(electricCapacity, 0, electricCapacity.Length);
    bool ion = false;
    bool atmosphere = false;
    int opposingAxis = -1;
    double requested = 0;
    double actual = 0;
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust)) continue;
        bool forward = PushesCruiseDirection(thrust);
        if (forward) opposingAxis = (int)thrust.Orientation.Forward;
        if (!Usable(thrust) || !Electric(thrust)) continue;
        int axis = (int)Base6Directions.GetOppositeDirection(thrust.Orientation.Forward);
        electricCapacity[axis] += thrust.MaxEffectiveThrust * (forward ? cruiseOverride : 1f);
        if (!forward) continue;
        ion |= Fuel(thrust) == "ion";
        atmosphere |= Fuel(thrust) == "atmospheric";
        if (thrust.ThrustOverridePercentage <= 0) continue;
        requested += thrust.MaxEffectiveThrust * cruiseOverride;
        actual += thrust.CurrentThrust;
    }
    bool needHydrogen = !ion && !atmosphere;
    Vector3D gravity = cockpit.GetNaturalGravity();
    double mass = cockpit.CalculateShipMass().PhysicalMass;
    for (int axis = 0; axis < electricCapacity.Length; axis++)
    {
        Vector3D world = Vector3D.TransformNormal(
            Base6Directions.GetVector((Base6Directions.Direction)axis), Me.CubeGrid.WorldMatrix);
        double required = Math.Max(0, -Vector3D.Dot(gravity, world) * mass);
        if (axis != opposingAxis && required > electricCapacity[axis]) needHydrogen = true;
    }
    if (requested > 0 && actual < requested * .1) needHydrogen = true;
    if (needHydrogen != cruiseHydrogen)
    {
        cruiseSampleAge += elapsed;
        if (needHydrogen || cruiseSampleAge >= 2)
        {
            cruiseHydrogen = needHydrogen;
            cruiseSampleAge = 0;
        }
    }
    else cruiseSampleAge = 0;
    bool propulsion = false;
    bool hydrogenPending = false;
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust)) continue;
        string fuel = Fuel(thrust);
        bool hydrogen = fuel == "hydrogen";
        bool forward = PushesCruiseDirection(thrust);
        if (hydrogen && thrust.Enabled != cruiseHydrogen)
        {
            thrust.Enabled = cruiseHydrogen;
            hydrogenPending |= cruiseHydrogen && forward && thrust.IsFunctional;
        }
        bool selected = hydrogen ? cruiseHydrogen : fuel == "ion" || (!ion && fuel == "atmospheric");
        float desired = selected && forward && Usable(thrust) ? cruiseOverride : 0;
        if (thrust.ThrustOverridePercentage != desired) thrust.ThrustOverridePercentage = desired;
        propulsion |= desired > 0;
    }
    if (!propulsion && !hydrogenPending)
    {
        BeginBrake("No usable approach thrust", true);
        return;
    }
    status = cruiseDirection + " | " + (cruiseHydrogen ? "Hydrogen assist" : ion ? "Ion" : "Atmospheric")
        + " at " + (cruiseOverride * 100).ToString("0.#") + "%";
}

void FlyAscent(double elapsed)
{
    Vector3D gravity = cockpit.GetNaturalGravity();
    double magnitude = gravity.Length();
    if (magnitude <= GravityLimit)
    {
        SetAxis(-1);
        zeroGravity += elapsed;
        if (zeroGravity >= 1) BeginBrake("Gravity exit", true);
        return;
    }
    zeroGravity = 0;
    double weight = cockpit.CalculateShipMass().PhysicalMass * magnitude;
    Vector3D outward = -gravity / magnitude;
    if (ascentDisabled.Count > 0 && Local(ascentDisabled[0]) &&
        Vector3D.Dot(ascentDisabled[0].WorldMatrix.Backward, outward) > 0)
        RestoreAscentThrusters();
    Array.Clear(capacity, 0, capacity.Length);
    Array.Clear(electricCapacity, 0, electricCapacity.Length);
    foreach (var thrust in thrusters)
    {
        if (!Usable(thrust)) continue;
        int axis = (int)Base6Directions.GetOppositeDirection(thrust.Orientation.Forward);
        double projection = Vector3D.Dot(thrust.WorldMatrix.Backward, outward);
        if (projection <= 0) continue;
        double force = thrust.MaxEffectiveThrust * projection * ascentOverride;
        capacity[axis] += force;
        if (Electric(thrust)) electricCapacity[axis] += force;
    }
    int best = BestAxis(electricCapacity, weight);
    electricAscent = best >= 0;
    if (best < 0) best = BestAxis(capacity, weight);
    SetAxis(best);
    status = best < 0 ? "Insufficient outward lift" : "Climbing at " + (ascentOverride * 100).ToString("0.#") + "%";
}

bool Electric(IMyThrust thrust)
{
    string fuel = Fuel(thrust);
    return fuel == "ion" || fuel == "atmospheric";
}

int BestAxis(double[] forces, double weight)
{
    int best = -1;
    double score = weight;
    for (int axis = 0; axis < forces.Length; axis++)
    {
        if (forces[axis] <= score) continue;
        best = axis;
        score = forces[axis];
    }
    if (activeAxis >= 0 && forces[activeAxis] > weight && score < forces[activeAxis] * 1.1)
        return activeAxis;
    return best;
}

void SetAxis(int next)
{
    if (next != activeAxis && activeAxis >= 0)
    {
        foreach (var thrust in thrusters)
        {
            if (Local(thrust) && (int)Base6Directions.GetOppositeDirection(thrust.Orientation.Forward) == activeAxis)
                thrust.ThrustOverridePercentage = 0;
        }
    }
    if (next != activeAxis) RestoreAscentThrusters();
    activeAxis = next;
    if (!cockpit.DampenersOverride) cockpit.DampenersOverride = true;
    if (next < 0) return;
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust) || !thrust.Enabled || (int)thrust.Orientation.Forward != next) continue;
        if (!ascentDisabled.Contains(thrust)) ascentDisabled.Add(thrust);
        thrust.Enabled = false;
    }
    foreach (var thrust in thrusters)
    {
        if (!Local(thrust) || (int)Base6Directions.GetOppositeDirection(thrust.Orientation.Forward) != next) continue;
        float desired = Usable(thrust) && (!electricAscent || Electric(thrust)) ? ascentOverride : 0;
        if (thrust.ThrustOverridePercentage != desired) thrust.ThrustOverridePercentage = desired;
    }
}

void RestoreAscentThrusters()
{
    foreach (var thrust in ascentDisabled)
    {
        if (Local(thrust)) thrust.Enabled = true;
    }
    ascentDisabled.Clear();
}

void Checkpoint(Vector3D position)
{
    checkpoint = position;
    hasCheckpoint = true;
    checkpointAge = 0;
    WriteState();
}

bool ParseCustomData()
{
    string data = Me.CustomData;
    int start = data.IndexOf(StateBegin, StringComparison.Ordinal);
    int end = start < 0 ? -1 : data.IndexOf(StateEnd, start + StateBegin.Length, StringComparison.Ordinal);
    if (end >= 0)
    {
        string legacy = data.Substring(start + StateBegin.Length, end - start - StateBegin.Length).Trim();
        if (legacy.StartsWith("1|", StringComparison.Ordinal))
        {
            if (!customData.TryParse(data.Substring(0, start) + data.Substring(end + StateEnd.Length)))
                return false;
            customData.Set(StateSection, "Checkpoint", legacy);
            return true;
        }
    }
    return customData.TryParse(data);
}

void SaveCustomData()
{
    string updated = customData.ToString();
    if (Me.CustomData != updated) Me.CustomData = updated;
}

void ReadState()
{
    if (!ParseCustomData()) return;
    string[] fields = customData.Get(StateSection, "Checkpoint").ToString().Split('|');
    if (fields.Length != 6 || fields[0] != "1") return;
    var culture = System.Globalization.CultureInfo.InvariantCulture;
    var style = System.Globalization.NumberStyles.Float;
    hasCheckpoint = double.TryParse(fields[1], style, culture, out checkpoint.X) &&
        double.TryParse(fields[2], style, culture, out checkpoint.Y) &&
        double.TryParse(fields[3], style, culture, out checkpoint.Z) &&
        !double.IsNaN(checkpoint.LengthSquared()) && !double.IsInfinity(checkpoint.LengthSquared());
    needsBrake = fields[4] == "1";
    tunnelGyros = needsBrake && fields[5] == "tunnel";
}

void WriteState()
{
    if (!ParseCustomData())
    {
        status = "CustomData is invalid INI | Checkpoint not saved";
        return;
    }
    var culture = System.Globalization.CultureInfo.InvariantCulture;
    string point = hasCheckpoint
        ? checkpoint.X.ToString("F1", culture) + "|" + checkpoint.Y.ToString("F1", culture) + "|" + checkpoint.Z.ToString("F1", culture)
        : "|||";
    customData.Set(StateSection, "Checkpoint", "1|" + point + "|" + (needsBrake ? "1" : "0") + "|" + (tunnelGyros ? "tunnel" : ""));
    SaveCustomData();
}
