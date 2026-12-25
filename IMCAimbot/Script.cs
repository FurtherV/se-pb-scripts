const string Version = "1.0.0";
// aim on|off  Follow manual WeaponCore focus. reload refreshes blocks and settings.
readonly List<IMyRemoteControl> remotes = new List<IMyRemoteControl>();
readonly List<IMyGyro> gyros = new List<IMyGyro>();
IMyRemoteControl remote;
bool active, initialized;
Func<long,int,MyDetectedEntityInfo> wcFocus;
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Once; }
public void Main(string argument, UpdateType source)
{
    Echo("IMCAimbot v" + Version);
    bool first = !initialized;
    initialized = true;
    string cmd = argument.Trim().ToLowerInvariant();
    if (first || cmd == "reload")
    {
        ReleaseAim();
        active = false;
        gyros.Clear();
        remotes.Clear();
        controllers.Clear();
        GridTerminalSystem.GetBlocksOfType(gyros, Local);
        foreach (var gyro in gyros)
            if (Local(gyro) && gyro.GyroOverride) gyro.GyroOverride = false;
        GridTerminalSystem.GetBlocksOfType(remotes, Local);
        GridTerminalSystem.GetBlocksOfType(controllers, Local);
        remote = remotes.Count == 1 ? remotes[0] : null;
        wcFocus = null;
        var ini = new MyIni();
        projectileSpeed = -1;
        if (!ini.TryParse(Me.CustomData)) Fail("Invalid CustomData");
        else
        {
            projectileSpeed = ini.Get("IMCAimbot", "ProjectileSpeed").ToDouble(0);
            if (!Finite(projectileSpeed) || projectileSpeed < 0) Fail("Invalid ProjectileSpeed");
        }
    }
    if (cmd == "aim on" && projectileSpeed >= 0 && Finite(projectileSpeed)) active = true;
    if (cmd == "aim off") { active = false; ReleaseAim(); }
    if (active) UpdateAim();
    Runtime.UpdateFrequency = !active ? UpdateFrequency.None : aimId == 0 ? UpdateFrequency.Update10 : UpdateFrequency.Update1;
    Echo(!active ? "Idle" : aimId == 0 ? "Waiting for focus" : "Tracking " + aimId);
    Echo("Previous run " + Runtime.LastRunTimeMs.ToString("0.000") + " ms");
    Echo(Runtime.CurrentInstructionCount + " / " + Runtime.MaxInstructionCount + " instructions");
}

void Fail(string reason)
{
    active = false;
    ReleaseAim();
    Echo(reason);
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

// Standalone focus tracking. Only claim free gyros and remember each claim.
readonly List<IMyShipController> controllers = new List<IMyShipController>();
readonly HashSet<IMyGyro> aimedGyros = new HashSet<IMyGyro>();
long aimId;

double projectileSpeed, lastPitch, lastYaw;

void ReleaseAim()
{
    aimId = 0;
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

void UpdateAim()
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
        }
    }
    catch
    {
        wcFocus = null;
        focus = new MyDetectedEntityInfo();
    }
    Vector3D offset = focus.Position - remote.GetPosition();
    double distance2 = offset.LengthSquared();
    bool home = focus.IsEmpty() || focus.EntityId == 0 || !Finite(distance2) || distance2 < 1e-8;
    long nextId = home ? 0 : focus.EntityId;
    if (nextId != aimId) ReleaseAim();
    if (home) return;
    if (projectileSpeed > 0)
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
    double pitch = lateral > 1e-8 ? angle * local.Y / lateral : 0;
    double yaw = lateral > 1e-8 ? angle * local.X / lateral : angle;
    double dt = aimId != 0 ? Runtime.TimeSinceLastRun.TotalSeconds : 0;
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

}

void LoadFocus()
{
    var property = Me.GetProperty("WcPbAPI") as ITerminalProperty<IReadOnlyDictionary<string, Delegate>>;
    var api = property == null ? null : property.GetValue(Me);
    if (api != null && api.ContainsKey("GetAiFocus"))
        wcFocus = api["GetAiFocus"] as Func<long, int, MyDetectedEntityInfo>;
}

